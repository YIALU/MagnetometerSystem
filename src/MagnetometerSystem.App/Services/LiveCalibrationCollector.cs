using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.App.Services;

/// <summary>实时拟合采集开始时冻结的参数。</summary>
/// <param name="Map">所选通道索引：X、Y、Z[、X2、Y2、Z2]。</param>
/// <param name="Labels">所选通道的显示名称，与 <paramref name="Map"/> 一一对应。</param>
/// <param name="LayoutNames">开始时连接的协议通道名称。</param>
/// <param name="LayoutUnits">开始时连接的协议通道单位。</param>
/// <param name="Manual">手动模式：每点取上一次记录或换点之后最近 10 条读数的均值；否则每条读数都是一个样本。</param>
/// <param name="Generation">样本集里这一批的代号。</param>
public sealed record LiveCalibrationPlan(
    int[] Map, string[] Labels, IReadOnlyList<string> LayoutNames, IReadOnlyList<string> LayoutUnits, bool Manual, long Generation, int? RetakePoint = null);

/// <summary>记录一个手动点的结果：<see cref="Error"/> 为 null 时 <see cref="Sample"/> 已加入样本集，原始 CSV 已写入对应的行。</summary>
/// <param name="Sample">第一组三轴的均值样本。</param>
/// <param name="Count">记录后的样本数。</param>
/// <param name="Buffered">记录时缓冲的读数条数。</param>
/// <param name="Averaged">参与求均值的读数条数。</param>
/// <param name="Error">不能记录的原因。</param>
/// <param name="Point">记录到的点号（从 0 开始）。</param>
/// <param name="Index">该点的样本在样本集中的位置。</param>
/// <param name="Replaced">重录：替换了该点原有的样本。</param>
public sealed record ManualPointResult(double[] Sample, int Count, int Buffered, int Averaged, string? Error,
    int Point = -1, int Index = -1, bool Replaced = false);

/// <summary>
/// 实时拟合采集：订阅读数，按开始时冻结的通道取样本，加入样本集并在同一临界区写原始 CSV 的对应行；
/// 手动模式保留最近 10 条读数，记录点时取均值，并发布链路条上的手动采集状态。每个样本绑定到当前点号；
/// 记录、撤销、换点以及连接断开之后清空这些读数，下一点不会混入上一姿态或上一次连接的读数。
/// 断开不结束采集：已有样本保留，同样的通道布局重新连接后继续；原始 CSV 用注释行分开各次连接的数据。
/// 读数在接收线程到达：这里只入队，经注入的 postToUi 排队通知界面，从不同步等待界面线程（接收端在自己的锁内回调）。
/// 锁顺序固定为“采集器 → 样本集 / 原始 CSV”，后两者不回调采集器。采集状态与链路条状态在同一把锁内改变，
/// 停止或换了一批之后，在途的读数回调不能混入样本，也不能把链路条改回“采集中”；排队中的界面通知到达时也会丢弃。
/// </summary>
public sealed class LiveCalibrationCollector : IDisposable
{
    /// <summary>手动模式每个点取均值的读数条数。</summary>
    public const int RecentBufferSize = ManualPoseGuide.RequiredReadings;

    private readonly DataBus _dataBus;
    private readonly CalibrationSampleSet _samples;
    private readonly CalibrationRawCsvRecorder _recorder;
    private readonly Action<Action> _postToUi;
    private readonly Action<Action> _postSamplesToUi;
    private readonly object _gate = new();
    private readonly Queue<MagnetometerReading> _recentReadings = new(RecentBufferSize);
    private readonly List<double[]> _pendingUiSamples = new();
    private LiveCalibrationPlan? _plan;   // 采集中为本次采集的参数，否则为 null
    private Action<MagnetometerReading>? _readingHandler;
    private int _uiFlushPending;
    private long _lastLiveValues;        // 上次显示实时值的计时；0 表示还没有显示过
    private int? _currentPoint;          // 手动模式的当前点（从 0 开始）；全部已记录时为 null
    private int _expectedPoint;          // 按顺序记录时的下一点，不一致时在原始 CSV 注明点号
    private string _manualStatus = "";   // 链路条上的指导提示，由界面更新
    private TimeSpan _lastReadingAt;
    private IDeviceConnection? _watched; // 正在监听状态的连接：TCP 自动重连时连接对象不变，只有状态事件
    private long _readingSegment;
    private long _poseStart;            // 换姿态时已经接收的字节总数，包含排队中尚未解析的部分
    private bool _linkDown;              // 断开之后还没有收到新读数

    /// <param name="dataBus">读数来源，以及链路条上的手动采集状态。</param>
    /// <param name="samples">样本集：采集只向开始时那一批追加。</param>
    /// <param name="recorder">原始 CSV：由调用方在开始前打开、停止后关闭。</param>
    /// <param name="postToUi">把通知排到界面线程执行（不等待）；已在界面线程时可以直接执行。</param>
    /// <param name="postSamplesToUi">把新增样本的刷新排到界面线程（不等待），可以用更低的优先级，让高速读数时的刷新排在输入与渲染之后；省略时同 <paramref name="postToUi"/>。</param>
    public LiveCalibrationCollector(DataBus dataBus, CalibrationSampleSet samples, CalibrationRawCsvRecorder recorder,
        Action<Action> postToUi, Action<Action>? postSamplesToUi = null)
    {
        _dataBus = dataBus;
        _samples = samples;
        _recorder = recorder;
        _postToUi = postToUi;
        _postSamplesToUi = postSamplesToUi ?? postToUi;
    }

    /// <summary>界面线程：连续模式新增的第一组样本已经可以显示；第二个参数是此时的样本数。</summary>
    public event Action<IReadOnlyList<double[]>, int>? SamplesAdded;

    /// <summary>界面线程：连接的通道布局或读数的通道数与开始时不同，这批数据不能继续采集；参数是给用户的说明。</summary>
    public event Action<string>? LayoutChanged;

    /// <summary>界面线程：最近一条读数中所选通道的值，约每 0.2 秒一次。</summary>
    public event Action<string>? LiveValuesChanged;

    /// <summary>正在采集。</summary>
    public bool IsCollecting
    {
        get { lock (_gate) return _plan != null; }
    }

    /// <summary>手动模式缓冲的读数条数。</summary>
    public int BufferedCount
    {
        get { lock (_gate) return _recentReadings.Count; }
    }

    /// <summary>从结果页返回的单点重采期间锁定姿态，不能切换或清空其它点。</summary>
    public bool IsRetaking { get { lock (_gate) return _plan?.RetakePoint != null; } }

    /// <summary>手动模式的当前点（从 0 开始）；全部已记录或未在手动采集时为 null。</summary>
    public int? CurrentPoint
    {
        get { lock (_gate) return _plan is { Manual: true } ? _currentPoint : null; }
    }

    /// <summary>单调时钟，用于读数中断与停稳判断；测试可替换。</summary>
    internal Func<TimeSpan> Clock { get; set; } = () => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>实时值的刷新节流所用的计时；测试可替换。</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>开始采集并订阅读数。手动模式立即发布“采集中”的链路条状态。</summary>
    public void Start(LiveCalibrationPlan plan)
    {
        lock (_gate)
        {
            if (_plan != null) throw new InvalidOperationException("拟合数据采集已在进行。");
            _plan = plan;
            _recentReadings.Clear();
            _pendingUiSamples.Clear();
            _currentPoint = plan.RetakePoint ?? 0;
            _poseStart = _dataBus.ReceivePosition;
            _expectedPoint = 0;
            _manualStatus = "";
            _lastReadingAt = Clock();
            Interlocked.Exchange(ref _lastLiveValues, 0);
            _readingSegment = _dataBus.ReadingSegment;
            _linkDown = false;
            Watch(_dataBus.CurrentConnection);
            if (plan.Manual) _dataBus.ManualOrthoState.Update(true, _samples.Count, _recorder.FilePath, "等待数据缓冲...", false);
        }
        _dataBus.ConnectionChanged += OnConnectionChanged;
        // 总线可能已经复制了上一次订阅的委托。即使复用原批次的代号，也不能让在途旧读数进入重采窗口。
        _readingHandler = reading => OnReadingReceived(reading, plan);
        _dataBus.ReadingReceived += _readingHandler;
    }

    /// <summary>界面线程：停止采集，结束链路条的手动状态，并把还没显示的样本交给界面。</summary>
    public void Stop()
    {
        _dataBus.ReadingReceived -= _readingHandler;
        _readingHandler = null;
        _dataBus.ConnectionChanged -= OnConnectionChanged;
        lock (_gate)
        {
            _plan = null;
            Watch(null);
            _dataBus.ManualOrthoState.Update(false, 0, null, "", false);
        }
        FlushPendingSamples();
    }

    /// <summary>释放：停止采集并丢弃还没显示的样本，不再通知界面。</summary>
    public void Dispose()
    {
        _dataBus.ReadingReceived -= _readingHandler;
        _readingHandler = null;
        _dataBus.ConnectionChanged -= OnConnectionChanged;
        lock (_gate)
        {
            _plan = null;
            Watch(null);
            _recentReadings.Clear();
            _pendingUiSamples.Clear();
            _dataBus.ManualOrthoState.Update(false, 0, null, "", false);
        }
    }

    /// <summary>监听这个连接的状态，不再监听之前的。调用方持有锁。</summary>
    private void Watch(IDeviceConnection? connection)
    {
        if (_watched != null) _watched.ConnectionStateChanged -= OnConnectionStateChanged;
        _watched = connection;
        if (connection != null) connection.ConnectionStateChanged += OnConnectionStateChanged;
    }

    /// <summary>断开或换了连接：之前缓冲的读数都不属于新的连接。</summary>
    private void OnConnectionChanged(IDeviceConnection? connection)
    {
        lock (_gate)
        {
            if (_plan == null) return;
            MarkLinkDown();
            _readingSegment = 0;
            Watch(connection);
            if (connection == null) return;
            // 换了数据源：首条读数之前不显示上一次连接的值，首条读数立即显示。自动重连不经过这里。
            Interlocked.Exchange(ref _lastLiveValues, 0);
            var plan = _plan;
            _postToUi(() => { if (IsCurrent(plan)) LiveValuesChanged?.Invoke("—"); });
        }
    }

    private void OnConnectionStateChanged(object? sender, bool connected)
    {
        lock (_gate)
        {
            // 连续采样要先收完断开前已排队的读数。串口仍打开时的读取错误也不是段界。
            if (!connected && _plan is { Manual: true } && ReferenceEquals(sender, _watched)
                && _watched?.IsConnected != true) MarkLinkDown();
        }
    }

    /// <summary>丢弃断开之前缓冲的读数，收满新读数前不能记录；已有样本不变。调用方持有锁。</summary>
    private void MarkLinkDown()
    {
        _recentReadings.Clear();
        if (!_linkDown)
        {
            _linkDown = true;
            _recorder.AppendComment($"连接已断开：{DescribeWatched()}");
        }
        if (_plan is { Manual: true }) PublishManualState();
    }

    private string DescribeWatched() => _watched?.Config switch
    {
        null => "未知连接",
        { Type: ConnectionType.Tcp } tcp => $"TCP {tcp.IpAddress}:{tcp.Port}",
        var serial => $"串口 {serial.PortName}",
    };

    /// <summary>接收线程上的读数回调。测试直接调用它，模拟退订前已经开始、停止采集后才执行完的回调。</summary>
    internal void OnReadingReceived(MagnetometerReading reading, LiveCalibrationPlan? subscription = null)
    {
        LiveCalibrationPlan? plan;
        lock (_gate) plan = _plan;
        if (plan == null || subscription != null && !ReferenceEquals(plan, subscription)) return;

        // 连接的通道布局与开始采集时不同，或读数通道数与协议不符：不混入这批数据，在界面线程停止采集。
        string? layoutProblem = null;
        if (!SameLayout(_dataBus.AcquisitionChannelUnits, plan.LayoutUnits)
            || !SameLayout(_dataBus.AcquisitionChannelNames, plan.LayoutNames))
            layoutProblem = "连接的通道布局已改变，已停止拟合数据采集，请重新选择拟合通道后开始。";
        else if (reading.ChannelValues.Length != plan.LayoutUnits.Count || plan.Map.Length == 0)
            layoutProblem = "读数的通道数与协议不一致，已停止拟合数据采集。";
        if (layoutProblem != null)
        {
            _postToUi(() => { if (IsCurrent(plan)) LayoutChanged?.Invoke(layoutProblem); });
            return;
        }

        bool added = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_plan, plan)) return;
            if (plan.Manual && (!_dataBus.IsCurrentReadingSegment || reading.ReceiveOffset < _poseStart)) return;
            long segment = _dataBus.ReadingSegment;
            if (_readingSegment != 0 && segment != _readingSegment) MarkLinkDown();
            _readingSegment = segment;
            if (_linkDown)
            {
                if (_watched == null) return;   // 已断开，这条读数属于上一次连接
                _linkDown = false;
                _recorder.AppendComment($"已重新连接：{DescribeWatched()}，以下数据行来自这次连接");
            }
            // 任何模式都先维护“最近 10 条”队列
            if (_recentReadings.Count >= RecentBufferSize) _recentReadings.Dequeue();
            _recentReadings.Enqueue(reading);
            int buffered = _recentReadings.Count;

            if (plan.Manual)
            {
                // 手动模式：只保持队列，记录点时才加入样本；更新缓冲就绪状态
                _lastReadingAt = Clock();
                PublishManualState();
            }
            else
            {
                // 连续模式：每条读数取所选的三个（双三轴为六个）通道作为样本，样本与原始 CSV 的行在同一临界区写入
                var values = Pick(reading.ChannelValues, plan.Map);
                var first = new[] { values[0], values[1], values[2] };
                var second = plan.Map.Length == 6 ? new[] { values[3], values[4], values[5] } : null;
                if (_samples.TryAdd(plan.Generation, first, second) >= 0)
                {
                    _pendingUiSamples.Add(first);
                    _recorder.AppendPoint(reading.Timestamp, values);
                    added = true;
                }
            }
        }
        PublishLiveValues(plan, reading);

        if (added && Interlocked.Exchange(ref _uiFlushPending, 1) == 0) _postSamplesToUi(FlushPendingSamples);
    }

    /// <summary>
    /// 界面线程：把上一次记录或换点之后的最近 10 条读数对每个所选通道求均值，记到当前点并写原始 CSV；
    /// 当前点已有样本时替换它。之后转到下一个未记录的点。没有当前点（全部已记录）时不记录。
    /// 未在手动采集或这一批已经换了时返回 null；缓冲不足等不能记录的情况在 <see cref="ManualPointResult.Error"/> 中说明。
    /// </summary>
    public ManualPointResult? RecordPoint()
    {
        lock (_gate)
        {
            if (_plan is not { Manual: true } plan) return null;
            int buffered = _recentReadings.Count;
            if (_currentPoint is not { } current)
                return Rejected($"{ManualPoses.Count} 点都已记录；要重录某一点，先在格子里选中它", buffered);
            if (_linkDown || !_dataBus.IsCurrentReadingSegment)
                return Rejected($"设备已断开，已记录的点保留；重新连接并收满 {RecentBufferSize} 条新读数后再记录", buffered);
            if (buffered == 0)
                return Rejected("上一次记录或换点之后还没有收到读数：确认设备已连接并在输出数据", buffered);
            // 每个点承诺为 RecentBufferSize 条新读数的均值；不足时不记录（页面按钮、链路条按钮和快捷键一致）。
            if (buffered < RecentBufferSize)
                return Rejected($"缓冲中（{buffered}/{RecentBufferSize}），收满 {RecentBufferSize} 条新读数后再记录", buffered);

            var map = plan.Map;
            int n = map.Length, validCount = 0;
            var sums = new double[n];
            DateTime lastTs = _dataBus.Clock.Now;
            foreach (var r in _recentReadings)
            {
                if (r.ChannelValues.Length != plan.LayoutUnits.Count) continue;
                for (int i = 0; i < n; i++) sums[i] += r.ChannelValues[map[i]];
                validCount++;
                lastTs = r.Timestamp;
            }
            if (validCount < RecentBufferSize)
                return Rejected($"最近 {RecentBufferSize} 条读数中只有 {validCount} 条与协议通道数一致，不能记录", buffered);

            var avg = new double[n];
            for (int i = 0; i < n; i++) avg[i] = sums[i] / validCount;
            if (plan.RetakePoint != null && avg.Any(v => !double.IsFinite(v)))
                return Rejected("新读数含无效分量，原点已保留。请等两路读数稳定后再记录。", buffered);
            var first = new[] { avg[0], avg[1], avg[2] };
            var change = _samples.TryRecordPoint(plan.Generation, current, first, n == 6 ? new[] { avg[3], avg[4], avg[5] } : null);
            if (change == null) return null;
            // 数据行格式不变，行号只表示先后；点号与顺序不一致时用注释说明下一行是哪一点。
            if (change.Replaced) _recorder.AppendComment($"重录第 {current + 1} 点：下一行替换该点之前的样本");
            else if (current != _expectedPoint) _recorder.AppendComment($"下一行是第 {current + 1} 点");
            _recorder.AppendPoint(lastTs, avg);
            _expectedPoint = current + 1;
            MoveTo(plan.RetakePoint != null ? null : NextUnrecorded(current));
            return new ManualPointResult(first, change.Count, buffered, validCount, null, current, change.Index, change.Replaced);
        }
    }

    /// <summary>
    /// 界面线程：撤销最近一次记录并回到该点，原始 CSV 只追加一行注释；撤销的是重录时恢复原来的样本。
    /// 未在手动采集或没有可撤销的记录时返回 null。
    /// </summary>
    public ManualPointChange? UndoLastPoint()
    {
        lock (_gate)
        {
            if (_plan is not { Manual: true, RetakePoint: null } plan || _samples.TryUndoPoint(plan.Generation) is not { } change) return null;
            _recorder.AppendComment(change.Replaced
                ? $"已撤销第 {change.Point + 1} 点的重录，恢复之前的样本"
                : $"已撤销第 {change.Point + 1} 点");
            _expectedPoint = change.Point;
            MoveTo(change.Point);
            return change;
        }
    }

    /// <summary>界面线程：选中一个点作为当前点；已记录的点再次记录时替换它的样本。</summary>
    public bool SelectPoint(int point)
    {
        lock (_gate)
        {
            if (_plan is not { Manual: true, RetakePoint: null } || point is < 0 or >= ManualPoses.Count) return false;
            if (point != _currentPoint) MoveTo(point);
            return true;
        }
    }

    /// <summary>界面线程：跳过当前点，转到下一个未记录的点；跳过的点仍算未记录。没有别的未记录点时不变并返回 false。</summary>
    public bool SkipPoint()
    {
        lock (_gate)
        {
            if (_plan is not { Manual: true, RetakePoint: null } || _currentPoint is not { } current) return false;
            var next = NextUnrecorded(current);
            if (next == current) return false;
            MoveTo(next);
            return true;
        }
    }

    /// <summary>界面线程：计算指导提示所需的当前点、已记录的点和最近的新读数；未在手动采集时返回 null。</summary>
    public ManualGuideInput? GuideInput(ProbeAxes? axes)
    {
        lock (_gate)
        {
            if (_plan is not { Manual: true } plan) return null;
            var recorded = _samples.ManualPointRecords(out var last);
            var recent = _recentReadings.Where(r => r.ChannelValues.Length == plan.LayoutUnits.Count)
                .Select(r => Pick(r.ChannelValues, plan.Map)).ToArray();
            var now = Clock();
            return new ManualGuideInput(_currentPoint, recorded, last, recent, now - _lastReadingAt, now, axes);
        }
    }

    private int? NextUnrecorded(int after) =>
        ManualPoses.NextUnrecorded(_samples.ManualPointRecords(out _).Select(r => r.Point).ToHashSet(), after);

    /// <summary>换当前点：丢弃此前的读数，新的点只用之后收到的读数。调用方持有锁。</summary>
    private void MoveTo(int? point)
    {
        _currentPoint = point;
        _poseStart = _dataBus.ReceivePosition;
        _recentReadings.Clear();
        PublishManualState();
    }

    /// <summary>界面线程：清空已记录的手动点，继续采集；原始 CSV 追加注释说明之前的点已作废。返回清掉的点数；未在手动采集时返回 null。</summary>
    public int? ClearPoints()
    {
        lock (_gate)
        {
            if (_plan is not { Manual: true, RetakePoint: null } plan) return null;
            int removed = _samples.TryClear(plan.Generation);
            if (removed < 0) return null;
            _recorder.AppendComment($"已清空之前的 {removed} 点，重新记录");
            _expectedPoint = 0;
            MoveTo(0);
            return removed;
        }
    }

    /// <summary>
    /// 界面线程：更新链路条上的指导提示。只在手动采集进行中生效；检查与发布在同一把锁内，停止采集之后不会把状态改回采集中。
    /// 订阅者只有界面绑定，跨线程通知由绑定异步转到界面线程，不会在锁内等待界面。
    /// </summary>
    public void PublishManualStatus(string status)
    {
        lock (_gate)
        {
            if (_plan is not { Manual: true }) return;
            _manualStatus = status;
            PublishManualState();
        }
    }

    /// <summary>发布链路条状态：有当前点且收满新读数才能记录。只满足条数时不说“可以记录”。调用方持有锁。</summary>
    private void PublishManualState()
    {
        int buffered = _recentReadings.Count;
        bool enough = _currentPoint != null && buffered >= RecentBufferSize;
        var status = _linkDown ? "设备已断开，重新连接后继续"
            : _manualStatus.Length > 0 ? _manualStatus
            : buffered < RecentBufferSize ? $"缓冲中 ({buffered}/{RecentBufferSize})" : $"已收到 {RecentBufferSize} 条新读数";
        _dataBus.ManualOrthoState.Update(true, _samples.Count, _recorder.FilePath, status, enough);
    }

    private bool IsCurrent(LiveCalibrationPlan plan)
    {
        lock (_gate) return ReferenceEquals(_plan, plan);
    }

    private static ManualPointResult Rejected(string reason, int buffered) => new([], 0, buffered, 0, reason);

    /// <summary>界面线程：把接收线程新增的样本交给界面。</summary>
    private void FlushPendingSamples()
    {
        double[][] added;
        int count;
        lock (_gate)
        {
            added = _pendingUiSamples.ToArray();
            _pendingUiSamples.Clear();
            count = _samples.Count;
            Interlocked.Exchange(ref _uiFlushPending, 0);
        }
        if (added.Length > 0) SamplesAdded?.Invoke(added, count);
    }

    /// <summary>界面显示的实时值，限制在约 5 次/秒，避免每条读数都排一次界面更新。</summary>
    private void PublishLiveValues(LiveCalibrationPlan plan, MagnetometerReading reading)
    {
        var last = Interlocked.Read(ref _lastLiveValues);
        if (last != 0 && Time.GetElapsedTime(last).TotalMilliseconds < 200) return;
        if (Interlocked.CompareExchange(ref _lastLiveValues, Time.GetTimestamp(), last) != last) return;
        var map = plan.Map;
        var labels = plan.Labels;
        if (map.Length == 0 || reading.ChannelValues.Length <= map.Max()) return;
        // 每组三轴占一行，双三轴的第二组不会被挤出页面。
        var text = string.Join("\n", map.Select((channel, i) =>
            $"{(i < labels.Length ? labels[i] : "XYZ"[i % 3].ToString())} {reading.ChannelValues[channel]:0.0}")
            .Chunk(3).Select(group => string.Join("   ", group)));
        _postToUi(() => { if (IsCurrent(plan)) LiveValuesChanged?.Invoke(text); });
    }

    private static double[] Pick(double[] values, int[] map)
    {
        var picked = new double[map.Length];
        for (int i = 0; i < map.Length; i++) picked[i] = values[map[i]];
        return picked;
    }

    /// <summary>通道布局是否未变：同一份冻结列表，或内容相同（同一协议重新连接）。</summary>
    private static bool SameLayout(IReadOnlyList<string> current, IReadOnlyList<string> frozen) =>
        ReferenceEquals(current, frozen) || current.SequenceEqual(frozen);
}
