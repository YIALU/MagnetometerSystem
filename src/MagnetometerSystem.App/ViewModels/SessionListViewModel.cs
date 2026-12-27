using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>
/// 会话列表 ViewModel - 管理采集会话的生命周期、列表展示、搜索与操作
/// </summary>
public partial class SessionListViewModel : ObservableObject
{
    private readonly IDataStorageService _storageService;
    private readonly IDataExporter _dataExporter;
    private readonly DataBus _dataBus;
    private readonly OrthogonalityCorrector _orthogonalityCorrector;
    private readonly ICalibrationRepository _calibrationRepository;
    private readonly IDialogService _dialogs;

    // ---- 读数缓冲 ----
    private readonly List<MagnetometerReading> _readingBuffer = new(500);
    private readonly object _bufferLock = new();
    private long? _lastFlush;
    private const int FlushBatchSize = 500;
    private const int FlushIntervalMs = 200;
    private System.Threading.Timer? _flushTimer;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _editGate = new(1, 1);
    private bool _acceptingReadings;
    private DateTime? _stoppedAtUtc;
    /// <summary>由读数触发保存的节流所用的计时；测试可替换。</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;
    private int _storageFaulted;
    private long _sessionGeneration;
    private long _savedBaseline;
    private long _acceptedReadingCount;
    private int _readingCountUiPending;

    [ObservableProperty] private string _storageStatus = "就绪";
    [ObservableProperty] private string? _storageError;
    /// <summary>数据库被其他程序占用，实时保存正在等待；采集继续。</summary>
    [ObservableProperty] private bool _isDatabaseBusy;
    [ObservableProperty] private long _pendingReadingCount;
    [ObservableProperty] private long _savedReadingCount;
    [ObservableProperty] private string _firstCorrectionChannels = "";
    [ObservableProperty] private string _secondCorrectionChannels = "";
    [ObservableProperty] private DateTime? _exportStartTime;
    [ObservableProperty] private DateTime? _exportEndTime;
    [ObservableProperty] private string _exportChannelIndices = "";
    [ObservableProperty] private ExportDataSource _exportSource = ExportDataSource.Raw;
    [ObservableProperty] private bool _exportIncludeUnits = true;
    [ObservableProperty] private bool _exportIncludeHeader = true;
    [ObservableProperty] private int? _exportDecimalPlaces;
    public ObservableCollection<CorrectionVersionOption> AvailableCorrectionVersions { get; } = new();
    [ObservableProperty] private CorrectionVersionOption? _selectedCorrectionVersion;
    [ObservableProperty] private string _correctionVersionsStatus = "";
    private string? _correctionVersionSessionId;
    private long _correctionVersionsLoad;
    public sealed record CorrectionVersionOption(string Id)
    {
        public string DisplayName => OrthogonalityCorrectionSnapshot.DisplayName(Id);
    }
    public ExportDataSource[] ExportSources { get; } = Enum.GetValues<ExportDataSource>();

    // ---- 当前采集的传感器/连接配置（用于创建会话） ----
    private SensorConfig? _currentSensorConfig;

    // ---- 数据集合 ----
    public ObservableCollection<SessionInfo> Sessions { get; }
    public ICollectionView SessionsView { get; }

    /// <summary>列表为空时的说明：还没有会话，或筛选后没有匹配项。</summary>
    public string EmptyListHint => Sessions.Count == 0
        ? "还没有会话。连接设备后会自动创建并保存。"
        : "没有符合搜索或日期条件的会话。";

    // ---- 选中项 ----
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCorrectionVersionsCommand))]
    private SessionInfo? _selectedSession;

    partial void OnSelectedSessionChanged(SessionInfo? value)
    {
        // 列表刷新换成同一会话的新对象时保留已选的改正版本，只重新读取。
        if (value != null && value.Id == _correctionVersionSessionId)
        {
            _ = RefreshCorrectionVersionsAsync();
            return;
        }
        AvailableCorrectionVersions.Clear();
        SelectedCorrectionVersion = null;
        _correctionVersionSessionId = null;
        _ = RefreshCorrectionVersionsAsync();
    }

    private bool CanRefreshCorrectionVersions() => CanUseSession(SelectedSession);

    [RelayCommand(CanExecute = nameof(CanRefreshCorrectionVersions))]
    public async Task RefreshCorrectionVersionsAsync()
    {
        var request = ++_correctionVersionsLoad;
        var sessionId = SelectedSession?.Id;
        CorrectionVersionsStatus = "";
        if (sessionId == null) return;
        try
        {
            var versions = await _storageService.GetCorrectionVersionIdsAsync(sessionId);
            if (request != _correctionVersionsLoad || SelectedSession?.Id != sessionId) return;
            var previous = SelectedCorrectionVersion?.Id;
            AvailableCorrectionVersions.Clear();
            foreach (var id in versions) AvailableCorrectionVersions.Add(new(id));
            SelectedCorrectionVersion = AvailableCorrectionVersions.FirstOrDefault(v => v.Id == previous)
                ?? (AvailableCorrectionVersions.Count == 1 ? AvailableCorrectionVersions[0] : null);
            _correctionVersionSessionId = sessionId;
            CorrectionVersionsStatus = versions.Count == 0 ? "此会话尚无改正结果" : "";
        }
        catch (Exception ex)
        {
            if (request != _correctionVersionsLoad || SelectedSession?.Id != sessionId) return;
            AvailableCorrectionVersions.Clear();
            SelectedCorrectionVersion = null;
            _correctionVersionSessionId = null;
            CorrectionVersionsStatus = $"读取改正版本失败：{DatabaseErrorText.Describe(ex)}";
        }
    }

    // ---- 搜索/筛选 ----
    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private DateTime? _filterStartDate;

    [ObservableProperty]
    private DateTime? _filterEndDate;

    [ObservableProperty]
    private SensorType? _filterSensorType;

    // ---- 当前活跃会话 ----
    [ObservableProperty]
    private string? _activeSessionId;

    [ObservableProperty]
    private bool _isRecording;

    /// <summary>
    /// 当前会话已接收的读数计数（实时递增）。UI 订阅此值显示录制中的点数，
    /// 比 RealtimeChart 的 DataPointCount 可靠（不受页面可见性影响）。
    /// </summary>
    [ObservableProperty]
    private long _activeSessionReadingCount;

    // ---- 删除 ----
    /// <summary>本窗口正在删除的会话；一次只删除一个。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameSessionCommand), nameof(EditNotesCommand), nameof(ExportSessionCommand),
        nameof(PlaybackSessionCommand), nameof(ApplyBatchCorrectionCommand), nameof(RefreshCorrectionVersionsCommand))]
    private string? _deletingSessionId;

    /// <summary>删除进度说明；没有在删除时为 null。</summary>
    [ObservableProperty] private string? _deletionStatus;

    // ---- 批量校正 ----
    [ObservableProperty]
    private ObservableCollection<OrthogonalityParams> _availableProfiles = new();

    [ObservableProperty]
    private OrthogonalityParams? _selectedCorrectionProfile;

    /// <summary>可选的第二组三通道正交度配置。</summary>
    [ObservableProperty]
    private OrthogonalityParams? _selectedCorrectionProfileSecond;

    [ObservableProperty]
    private bool _isCorrecting;

    [ObservableProperty]
    private double _correctionProgress;

    // ---- 传感器类型列表（供 ComboBox 绑定） ----
    public SensorType[] SensorTypes { get; } = Enum.GetValues<SensorType>();

    /// <summary>
    /// 请求回放指定会话 (传递 session ID)
    /// </summary>
    public event Action<string>? PlaybackRequested;

    public SessionListViewModel(
        IDataStorageService storageService, IDataExporter dataExporter, DataBus dataBus,
        OrthogonalityCorrector orthogonalityCorrector, ICalibrationRepository calibrationRepository,
        IDialogService? dialogs = null)
    {
        _storageService = storageService;
        _dataExporter = dataExporter;
        _dataBus = dataBus;
        _orthogonalityCorrector = orthogonalityCorrector;
        _calibrationRepository = calibrationRepository;
        _dialogs = dialogs ?? new WpfDialogService();

        Sessions = new ObservableCollection<SessionInfo>();
        SessionsView = CollectionViewSource.GetDefaultView(Sessions);
        SessionsView.Filter = FilterSession;
        SessionsView.SortDescriptions.Add(
            new SortDescription(nameof(SessionInfo.StartedAtUtc), ListSortDirection.Descending));
        Sessions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(EmptyListHint));

        // 订阅采集事件。
        // 会话创建走 AcquisitionStarting（连接打开前 await 完成），保证第一条数据到达时
        // ActiveSessionId 已就绪，消除启动丢数据窗口。
        _dataBus.AcquisitionStarting += OnAcquisitionStartingAsync;
        _dataBus.AcquisitionStopping += OnAcquisitionStoppingAsync;
        _dataBus.AcquisitionFaulted += OnAcquisitionFaulted;
        _dataBus.RegisterAcquisitionReadingAcceptor(TryAcceptReading);
        _dataBus.ReadingReceived += OnReadingReceived;
        _storageService.WriteStatusChanged += OnStorageWriteStatusChanged;

        // 会话列表延迟加载：等用户首次导航到此页面时再加载
    }

    private bool _isLoaded;
    public async Task EnsureLoadedAsync()
    {
        if (_isLoaded) return;
        _isLoaded = true;
        await RefreshSessionsAsync();
    }

    // ---- 采集生命周期管理 ----

    /// <summary>
    /// 采集即将开始：在连接打开之前创建会话并就绪 ActiveSessionId。
    /// 返回 Task（非 async void），供 DataBus.PublishAcquisitionStartingAsync 等待完成，
    /// 确保连接打开后第一条数据到达时会话已存在，不丢数据。
    /// </summary>
    private async Task OnAcquisitionStartingAsync(SensorConfig config)
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            if (ActiveSessionId != null)
                throw new InvalidOperationException("上一个会话尚未完成保存，请先重试存储。");
            _currentSensorConfig = config;
            var name = DefaultSessionName(config.ProtocolType, _dataBus.Clock.Now);
            var connectionConfig = _dataBus.AcquisitionConnectionConfig ?? new ConnectionConfig();
            _savedBaseline = _storageService.WriteStatus.SavedReadings;
            var sessionId = await _storageService.StartSessionAsync(name, config, connectionConfig);
            Serilog.Log.Information("采集会话已创建 {SessionId}（{SessionName}）", sessionId, name);

            OnUi(() =>
            {
                ActiveSessionId = sessionId;
                IsRecording = true;
                ActiveSessionReadingCount = 0;
                SavedReadingCount = 0;
                StorageError = null;
                StorageStatus = "自动保存中";
            });
            long generation = Interlocked.Increment(ref _sessionGeneration);
            Interlocked.Exchange(ref _storageFaulted, 0);
            lock (_bufferLock)
            {
                Interlocked.Exchange(ref _acceptedReadingCount, 0);
                _stoppedAtUtc = null;
                _acceptingReadings = true;
            }
            _flushTimer = new System.Threading.Timer(_ =>
            {
                _dataBus.Clock.Check(); // 读数很久才来一条时，也能及时发现并记下时钟跳变
                _ = ObserveWriteAsync(FlushBufferAsync, generation);
            }, null, FlushIntervalMs, FlushIntervalMs);
            await RefreshSessionsAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "创建会话失败，本次不打开连接");
            // 重新抛出：让连接流程在打开端口之前中止。否则数据库不可用时仍会打开连接，
            // 而 ActiveSessionId 为 null 导致读数被静默丢弃。
            throw;
        }
        finally { _lifecycleGate.Release(); }
    }

    private Task OnAcquisitionStoppingAsync() => StopSessionAsync();

    private async Task StopSessionAsync(string? expectedSessionId = null)
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            if (expectedSessionId != null && ActiveSessionId != expectedSessionId) return;
            StopAccepting();
            var flushTimer = Interlocked.Exchange(ref _flushTimer, null);
            if (flushTimer != null) await flushTimer.DisposeAsync();
            OnUi(() => IsRecording = false);
            if (ActiveSessionId is not { } sessionId) return;
            await FlushAndWaitAsync();
            await _storageService.EndSessionAsync(sessionId, _stoppedAtUtc);
            // 接纳 = 进入本会话缓冲的条数；已提交 = 本会话期间存储服务确认写入数据库的条数。
            Serilog.Log.Information("采集会话已结束 {SessionId}: 接纳 {Accepted} 条，已提交 {Saved} 条",
                sessionId, Interlocked.Read(ref _acceptedReadingCount),
                Math.Max(0, _storageService.WriteStatus.SavedReadings - _savedBaseline));
            OnUi(() =>
            {
                ActiveSessionId = null;
                StorageStatus = "全部保存完成";
            });
            _currentSensorConfig = null;
            await RefreshSessionsAsync();
        }
        catch (Exception ex)
        {
            ReportStorageError(ex);
            throw;
        }
        finally { _lifecycleGate.Release(); }
    }

    /// <summary>停止接收读数，并记下首次停收的时间：之后才重试保存成功时，会话仍在这一刻结束。采集期间调过时钟也不影响时长。</summary>
    private void StopAccepting()
    {
        lock (_bufferLock)
        {
            _acceptingReadings = false;
            _stoppedAtUtc ??= _dataBus.Clock.UtcNow;
        }
    }

    private bool TryAcceptReading(MagnetometerReading reading)
    {
        // DataBus holds its short acceptance gate here. Only transfer ownership to the session buffer.
        lock (_bufferLock)
        {
            if (!_acceptingReadings || ActiveSessionId == null) return false;
            var snapshot = reading.DeepClone();
            snapshot.SessionId = ActiveSessionId;
            _readingBuffer.Add(snapshot);
            Interlocked.Increment(ref _acceptedReadingCount);
            return true;
        }
    }

    private void OnReadingReceived(MagnetometerReading reading)
    {
        // Ordinary observers run outside the DataBus acceptance gate. Do not accept the reading again.
        if (Interlocked.Exchange(ref _readingCountUiPending, 1) == 0)
        {
            void UpdateCount()
            {
                Interlocked.Exchange(ref _readingCountUiPending, 0);
                ActiveSessionReadingCount = Interlocked.Read(ref _acceptedReadingCount);
            }
            if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(UpdateCount);
            else UpdateCount();
        }
        bool flush;
        long generation;
        lock (_bufferLock)
        {
            generation = _sessionGeneration;
            flush = _readingBuffer.Count >= FlushBatchSize ||
                (_readingBuffer.Count > 0 && (_lastFlush is not { } last || Time.GetElapsedTime(last).TotalMilliseconds >= FlushIntervalMs));
        }
        if (flush) _ = ObserveWriteAsync(FlushBufferAsync, generation);
    }

    private Task FlushBufferAsync()
    {
        List<MagnetometerReading> batch;
        lock (_bufferLock)
        {
            if (_readingBuffer.Count == 0) return Task.CompletedTask;
            batch = _readingBuffer.ToList();
            _readingBuffer.Clear();
            _lastFlush = Time.GetTimestamp();
        }
        return _storageService.SaveReadingsAsync(batch);
    }

    /// <summary>
    /// 提交缓冲中的尾批并等全部待写读数落库。必须等 <see cref="IDataStorageService.WaitForPendingWritesAsync"/>：
    /// 只等尾批自己的任务时，存储不知道有人在等，数据库被占用时会按采集中的上限等下去。
    /// </summary>
    private async Task FlushAndWaitAsync()
    {
        var tail = FlushBufferAsync();
        // 下面先抛出时尾批的失败没有人再等；数据仍保留在存储中。
        _ = tail.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        await _storageService.WaitForPendingWritesAsync();
        await tail;
    }

    private static void OnUi(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.Invoke(action);
        else action();
    }

    private async Task ObserveWriteAsync(Func<Task> write, long generation)
    {
        try { await write().ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (generation == Volatile.Read(ref _sessionGeneration) && Volatile.Read(ref _storageFaulted) == 0)
                ReportStorageError(ex, generation);
        }
    }

    private void OnAcquisitionFaulted(Exception error)
    {
        if (ActiveSessionId == null || Interlocked.Exchange(ref _storageFaulted, 1) != 0) return;
        // This must run on the faulting thread, even while the UI is busy.
        StopAccepting();
        // Keep the timer reference: the stop path awaits DisposeAsync so any
        // callback already taking a tail batch must finish enqueueing it first.
        try { _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
        ReportStorageError(error);
    }

    private void ReportStorageError(Exception ex, long? writeGeneration = null)
    {
        long generation = writeGeneration ?? Volatile.Read(ref _sessionGeneration);
        if (generation != Volatile.Read(ref _sessionGeneration)) return;
        if (Volatile.Read(ref _acceptingReadings)) _dataBus.PublishAcquisitionFault(ex);
        Serilog.Log.Error(ex, "会话 {SessionId} 保存失败，采集停止，数据待重试", ActiveSessionId);
        // 不同步阻塞后台写入线程：UI 可能正在等待停止/退出。
        void Update()
        {
            if (generation != Volatile.Read(ref _sessionGeneration) || ActiveSessionId == null) return;
            IsRecording = false;
            StorageError = DatabaseErrorText.Describe(ex);
            StorageStatus = "保存失败 · 采集已停止，数据待重试";
        }
        if (Application.Current?.Dispatcher is { } dispatcher) dispatcher.BeginInvoke(Update);
        else Update();
    }

    private void OnStorageWriteStatusChanged(StorageWriteStatus ignored)
    {
        void Update()
        {
            var status = _storageService.WriteStatus;
            SavedReadingCount = Math.Max(0, status.SavedReadings - _savedBaseline);
            lock (_bufferLock) PendingReadingCount = status.PendingReadings + _readingBuffer.Count;
            StorageError = status.LastError;
            IsDatabaseBusy = status.IsDatabaseBusy;
            StorageStatus = status.LastError != null ? "保存失败 · 数据待重试"
                : status.IsDatabaseBusy ? $"数据库正忙，正在等待保存，{PendingReadingCount:N0} 条待写"
                : PendingReadingCount > 0 ? "正在保存" : IsRecording ? "自动保存中" : "全部保存完成";
        }
        if (Application.Current?.Dispatcher is { } dispatcher) dispatcher.BeginInvoke(Update);
        else Update();
    }

    [RelayCommand]
    private async Task RetryStorageAsync()
    {
        long generation = Volatile.Read(ref _sessionGeneration);
        string? recoveredSessionId = ActiveSessionId;
        try
        {
            Serilog.Log.Information("重试保存会话 {SessionId}，待保存 {Pending} 条", recoveredSessionId, _storageService.WriteStatus.PendingReadings);
            await _storageService.RetryPendingWritesAsync();
            if (generation != Volatile.Read(ref _sessionGeneration)) return;
            await FlushAndWaitAsync();
            if (generation != Volatile.Read(ref _sessionGeneration)) return;
            if (!Volatile.Read(ref _acceptingReadings) && recoveredSessionId != null)
            {
                await StopSessionAsync(recoveredSessionId);
                // StopSessionAsync has released _lifecycleGate. The connection
                // owner can now take its gate and complete the same session's stop.
                await _dataBus.PublishAcquisitionRecoveryCompletedAsync(recoveredSessionId);
            }
            OnStorageWriteStatusChanged(_storageService.WriteStatus);
            Serilog.Log.Information("重试保存完成，剩余待保存 {Pending} 条", _storageService.WriteStatus.PendingReadings);
        }
        catch (Exception ex) { ReportStorageError(ex, generation); }
    }

    // ---- 命令 ----

    /// <summary>按列表中的状态，会话能否读取或修改；正在删除和删除未完成的会话只能删除。</summary>
    internal bool CanUseSession(SessionInfo? session) =>
        session is { IsDeletionPending: false } && session.Id != DeletingSessionId;

    /// <summary>
    /// 打开对话框或回放之前按数据库的当前状态再查一次：读取列表之后，另一个窗口可能已开始删除。
    /// 不能使用时刷新列表，由详情说明原因，返回 false。
    /// </summary>
    internal async Task<bool> EnsureSessionUsableAsync(string sessionId)
    {
        try
        {
            var current = (await _storageService.GetSessionsAsync()).FirstOrDefault(s => s.Id == sessionId);
            if (CanUseSession(current)) return true;
        }
        catch (Exception ex)
        {
            _dialogs.Notify($"读取会话状态失败: {DatabaseErrorText.Describe(ex)}", "错误");
            return false;
        }
        await RefreshSessionsAsync();
        return false;
    }

    [RelayCommand]
    private async Task RefreshSessionsAsync()
    {
        try
        {
            var sessions = await _storageService.GetSessionsAsync();

            OnUi(() =>
            {
                // 先加入新列表并按 Id 改选，再移除旧项：直接 Clear 会让列表把选中项置空，
                // 开始/结束采集或点“刷新”后详情面板就会被清掉。
                var previous = Sessions.ToList();
                foreach (var session in sessions)
                {
                    Sessions.Add(session);
                }
                if (SelectedSession is { } selected)
                    SelectedSession = sessions.FirstOrDefault(s => s.Id == selected.Id);
                foreach (var session in previous)
                {
                    Sessions.Remove(session);
                }
                SessionsView.Refresh();
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"加载会话列表失败: {ex.Message}");
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseSession))]
    private async Task RenameSessionAsync(SessionInfo? session)
    {
        if (session == null || !await EnsureSessionUsableAsync(session.Id)) return;

        // 弹出简单的输入对话框
        var newName = _dialogs.PromptText("重命名会话", "请输入新的会话名称:", session.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName == session.Name) return;

        try
        {
            await SaveEditAsync(session, current => (newName, current.Notes));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"重命名失败: {ex.Message}");
            await ReportEditFailureAsync(session.Id, "新名称", ex);
        }
    }

    /// <summary>
    /// 保存可能要等数据库，期间界面仍可操作、列表也可能重新读取：逐个保存，并从列表中的最新一项取另一个字段，
    /// 名称和备注不会用旧值互相盖掉。
    /// </summary>
    private async Task SaveEditAsync(SessionInfo session, Func<SessionInfo, (string Name, string? Notes)> edit)
    {
        SessionInfo Current() => Sessions.FirstOrDefault(s => s.Id == session.Id) ?? session;
        await _editGate.WaitAsync();
        try
        {
            var (name, notes) = edit(Current());
            await _storageService.UpdateSessionAsync(session.Id, name, notes);
            foreach (var shown in new[] { session, Current() }) (shown.Name, shown.Notes) = (name, notes);
            SessionsView.Refresh();
            // SessionInfo 不发通知；重发选中项让详情面板刷新。
            if (SelectedSession?.Id == session.Id) OnPropertyChanged(nameof(SelectedSession));
        }
        finally { _editGate.Release(); }
    }

    /// <summary>退出前等已提交的名称和备注写完。</summary>
    internal async Task WaitForEditsAsync()
    {
        await _editGate.WaitAsync();
        _editGate.Release();
    }

    /// <summary>
    /// 名称或备注没有写入：输入期间可能已开始删除，先换成最新状态；因此而失败时由列表和详情说明，其他原因弹窗说明。
    /// </summary>
    private async Task ReportEditFailureAsync(string sessionId, string what, Exception ex)
    {
        await RefreshSessionsAsync();
        if (Sessions.FirstOrDefault(s => s.Id == sessionId) is { } current && !CanUseSession(current)) return;
        _dialogs.Notify($"{what}没有保存：{DatabaseErrorText.Describe(ex)}", "没有保存");
    }

    [RelayCommand(CanExecute = nameof(CanUseSession))]
    private async Task EditNotesAsync(SessionInfo? session)
    {
        if (session == null || !await EnsureSessionUsableAsync(session.Id)) return;

        var newNotes = _dialogs.PromptText("编辑备注", "请输入备注内容:", session.Notes ?? "");
        if (newNotes == null) return;

        if (newNotes.Length > 60)
        {
            MessageBox.Show("备注最多 60 字符，已自动截断", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            newNotes = newNotes[..60];
        }

        try
        {
            await SaveEditAsync(session, current => (current.Name, newNotes));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"编辑备注失败: {ex.Message}");
            await ReportEditFailureAsync(session.Id, "备注", ex);
        }
    }

    [RelayCommand]
    private async Task DeleteSessionAsync(SessionInfo? session)
    {
        if (session == null) return;
        if (session.Id == ActiveSessionId)
        {
            _dialogs.Notify("该会话仍在采集或等待保存，请先断开连接并完成保存。", "无法删除");
            return;
        }

        try
        {
            // 条数和占用状态以数据库和会话锁为准：列表中的总数只在结束时更新，本界面也不知道其他实例在采集什么。
            var info = await _storageService.GetSessionDeletionInfoAsync(session.Id);
            if (info.Activity == SessionActivity.InUse)
            {
                _dialogs.Notify($"会话 '{session.Name}' 正在被另一个程序窗口采集或删除，或无法确认是否在采集，不能删除。\n" +
                    $"数据库中已有 {info.ActualReadings} 条读数。请先在采集它的窗口中断开连接。", "无法删除");
                return;
            }
            if (info.Activity != SessionActivity.Ended)
            {
                var reason = info.Activity == SessionActivity.Interrupted
                    ? "采集它的程序已经退出，可能是上次异常退出留下的。"
                    : "软件无法确认它是否仍在采集：它可能由旧版本创建。请先确认没有旧版本程序正在采集。";
                if (!_dialogs.Confirm($"会话 '{session.Name}' 没有正常结束。{reason}\n" +
                        $"数据库中实际有 {info.ActualReadings} 条读数。\n\n" +
                        "删除前需要先恢复：核对条数并补上结束时间，不改动读数。是否恢复？", "会话没有正常结束"))
                    return;
                info = await _storageService.RecoverSessionAsync(session.Id);
                Serilog.Log.Information("已恢复未正常结束的会话 {SessionId}，实存 {Count} 条", session.Id, info.ActualReadings);
                await RefreshSessionsAsync();
            }

            if (!_dialogs.Confirm(
                    $"确定要删除会话 '{session.Name}' 及其 {info.ActualReadings} 条数据吗？此操作不可恢复。", "确认删除"))
                return;

            DeletionStatus = $"正在删除 {session.Name}…可以继续采集和其他操作";
            DeletingSessionId = session.Id;
            try
            {
                var progress = new Progress<SessionDeletionProgress>(p =>
                {
                    if (DeletingSessionId == session.Id) // 迟到的进度不再显示
                        DeletionStatus = $"正在删除 {session.Name}：{(p.CorrectedResults ? "改正结果" : "")}已删 {p.Deleted:N0} / 共 {p.Total:N0} 条，可以继续采集和其他操作";
                });
                await _storageService.DeleteSessionAsync(session.Id, info.ActualReadings, progress);
            }
            finally
            {
                await RefreshSessionsAsync(); // 失败时可能已删掉一部分并标为“删除未完成”
                DeletingSessionId = null;
                DeletionStatus = null;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "删除会话 {SessionId} 未完成", session.Id);
            _dialogs.Notify($"删除会话失败: {DatabaseErrorText.Describe(ex)}", "错误");
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseSession))]
    private async Task ExportSessionAsync(SessionInfo? session)
    {
        if (session == null || !await EnsureSessionUsableAsync(session.Id)) return;

        var fileName = DefaultExportFileName(session);

        if (_dialogs.PickSaveFile("导出会话数据", "CSV 文件 (*.csv)|*.csv", ".csv", fileName) is not { } path) return;

        try
        {
            await ExportToFileAsync(session, path);

            MessageBox.Show($"导出完成: {path}", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败: {DatabaseErrorText.Describe(ex)}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>按当前导出设置写出会话。</summary>
    internal async Task ExportToFileAsync(SessionInfo session, string filePath)
    {
        var options = new ExportOptions
        {
            IncludeHeader = ExportIncludeHeader,
            IncludeCalibratedData = ExportSource != ExportDataSource.Raw,
            IncludeUnits = ExportIncludeUnits,
            Source = ExportSource,
            CorrectionProfileId = _correctionVersionSessionId == session.Id ? SelectedCorrectionVersion?.Id : null,
            StartTime = ExportStartTime,
            EndTime = ExportEndTime,
            DecimalPlaces = ExportDecimalPlaces,
            ChannelIndices = string.IsNullOrWhiteSpace(ExportChannelIndices) ? null : ParseIndices(ExportChannelIndices)
        };
        // 设置在界面线程取好；SQLite 读取和写文件都放到后台。
        await Task.Run(() => _dataExporter.ExportAsync(session.Id, filePath, options));
    }

    [RelayCommand(CanExecute = nameof(CanUseSession))]
    private void PlaybackSession(SessionInfo? session)
    {
        if (session == null) return;
        PlaybackRequested?.Invoke(session.Id);
    }

    // ---- 批量校正命令 ----

    [RelayCommand]
    private async Task LoadCorrectionProfilesAsync()
    {
        try
        {
            var profiles = await _calibrationRepository.GetOrthogonalityProfilesAsync();
            Application.Current?.Dispatcher.Invoke(() =>
            {
                AvailableProfiles.Clear();
                foreach (var p in profiles)
                    AvailableProfiles.Add(p);
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"加载校正配置失败: {ex.Message}");
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseSession))]
    private async Task ApplyBatchCorrectionAsync(SessionInfo? session)
    {
        if (session == null || SelectedCorrectionProfile == null || !await EnsureSessionUsableAsync(session.Id)) return;

        var isDual = SelectedCorrectionProfileSecond != null;
        int[] firstChannels;
        int[]? secondChannels;
        OrthogonalityCorrectionSnapshot snapshot;
        try
        {
            firstChannels = CorrectionMapping(FirstCorrectionChannels, session, false, SelectedCorrectionProfile);
            secondChannels = isDual ? CorrectionMapping(SecondCorrectionChannels, session, true, SelectedCorrectionProfileSecond!) : null;
            snapshot = new OrthogonalityCorrectionSnapshot(SelectedCorrectionProfile, SelectedCorrectionProfileSecond, firstChannels, secondChannels);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "请确认改正通道", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var profileDesc = isDual
            ? $"'{SelectedCorrectionProfile.Name}' + '{SelectedCorrectionProfileSecond!.Name}'"
            : $"'{SelectedCorrectionProfile.Name}'";

        if (!_dialogs.Confirm(
            $"将对会话 '{session.Name}' 应用正交度校正 {profileDesc}。\n" +
            "原始数据将保留不变，校正结果会：\n" +
            "  1) 单独保存到数据库\n" +
            "  2) 导出到你选择的 CSV 文件\n继续？",
            "批量校正", warning: false))
            return;

        if (!await EnsureSessionUsableAsync(session.Id)) return; // 确认期间可能已开始删除

        // 让用户先选导出路径，避免跑完才发现用户取消
        if (_dialogs.PickSaveFile("选择校正结果 CSV 保存位置", "CSV 文件 (*.csv)|*.csv", ".csv",
                $"{SessionFileBaseName(session)}_corrected_{DateTime.Now:yyyyMMdd_HHmmss}.csv") is not { } csvPath) return;

        IsCorrecting = true;
        CorrectionProgress = 0;

        try
        {
            var count = await CorrectAndExportAsync(session, snapshot, csvPath);
            if (count == 0)
            {
                _dialogs.Notify("会话中没有数据，没有生成改正结果和 CSV 文件。", "提示");
                return;
            }

            CorrectionProgress = 100;
            _dialogs.Notify(
                $"校正完成！\n处理 {count} 条数据。\n" +
                $"• 数据库：已保存到 corrected_readings 表\n" +
                $"• 文件：{csvPath}",
                "成功");
        }
        catch (CorrectionExportException ex)
        {
            Serilog.Log.Warning(ex, "改正结果已保存，导出 CSV 失败");
            if (await IsCorrectionAvailableAsync(session.Id, snapshot.VersionId))
                _dialogs.Notify($"{ex.Message}\n可在“导出”中选择这个改正版本重新导出，不必重新生成；如果会话之后又保存了新读数，请重新生成。", "改正已保存，导出失败");
            else
            {
                _dialogs.Notify("生成改正结果后，会话或这个改正版本已被删除，没有导出 CSV 文件。", "导出失败");
                await RefreshSessionsAsync();
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "生成改正结果失败");
            _dialogs.Notify($"生成改正结果失败，没有导出 CSV 文件：{DatabaseErrorText.Describe(ex)}", "错误");
        }
        finally
        {
            IsCorrecting = false;
        }
    }

    /// <summary>刚保存的改正版本现在还能不能用来导出：另一个窗口可能已删除会话。读不到状态时按仍可用处理，原因已在导出失败中说明。</summary>
    private async Task<bool> IsCorrectionAvailableAsync(string sessionId, string versionId)
    {
        try
        {
            return CanUseSession((await _storageService.GetSessionsAsync()).FirstOrDefault(s => s.Id == sessionId))
                && (await _storageService.GetCorrectionVersionIdsAsync(sessionId)).Contains(versionId);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "导出失败后没有读到改正版本的状态");
            return true;
        }
    }

    /// <summary>改正结果已保存，只有随后的 CSV 导出失败。</summary>
    internal sealed class CorrectionExportException(int count, Exception inner)
        : Exception($"改正结果已保存（{count:N0} 条），但导出 CSV 失败：{DatabaseErrorText.Describe(inner)}", inner);

    /// <summary>
    /// 读取原始读数、应用校正、保存结果并导出 CSV；返回处理的条数，会话没有数据时为 0 且不写文件。
    /// 改正和导出用同一批读数，期间新采集的不包含在内。结果已保存而导出失败时抛出 <see cref="CorrectionExportException"/>。
    /// </summary>
    internal async Task<int> CorrectAndExportAsync(SessionInfo session, OrthogonalityCorrectionSnapshot snapshot, string csvPath)
    {
        // SQLite 的异步方法实际同步执行，读取和导出都放到后台。
        var readings = await Task.Run(() => _storageService.GetReadingsAsync(session.Id));
        if (readings.Count == 0) return 0;

        // 批量应用校正（双三轴时含第二组）
        var progress = new Progress<int>(processed => CorrectionProgress = processed);
        var correctedReadings = await snapshot.ApplyBatchAsync(_orthogonalityCorrector, readings, progress);
        // 保存前的整批复制也离开界面线程；写库由存储服务分批进行。
        await Task.Run(() => _storageService.SaveCorrectedReadingsAsync(correctedReadings));
        if (SelectedSession?.Id == session.Id)
        {
            await RefreshCorrectionVersionsAsync();
            if (_correctionVersionSessionId == session.Id)
                SelectedCorrectionVersion = AvailableCorrectionVersions.FirstOrDefault(v => v.Id == snapshot.VersionId);
        }

        try
        {
            await Task.Run(() => _dataExporter.ExportAsync(session.Id, csvPath, new ExportOptions
            {
                Source = ExportDataSource.Corrected,
                CorrectionProfileId = snapshot.VersionId,
                Readings = readings,
                IncludeUnits = true,
                IncludeCalibratedData = true
            }));
        }
        catch (Exception ex) { throw new CorrectionExportException(correctedReadings.Count, ex); }
        return correctedReadings.Count;
    }

    private static int[] ParseIndices(string value)
    {
        return value.Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    }

    private static int[] CorrectionMapping(string text, SessionInfo session, bool second, OrthogonalityParams profile)
    {
        int[] indices;
        if (!string.IsNullOrWhiteSpace(text)) indices = ParseIndices(text);
        else if (session.SensorType is SensorType.TriaxialFluxgate or SensorType.DualTriaxialFluxgate)
            indices = second ? [3, 4, 5] : [0, 1, 2];
        else throw new ArgumentException("请明确填写要改正的三个磁场通道索引，例如 0,1,2；不会自动把温度等辅助通道用于正交度改正。");
        if (indices.Length != 3 || indices.Distinct().Count() != 3 || indices.Any(i => i < 0 || i >= session.ChannelCount))
            throw new ArgumentException("正交度改正需要三个不重复且有效的通道索引。");
        if (session.ChannelUnits.Length != session.ChannelCount)
            throw new ArgumentException("会话缺少完整通道单位，不能确认改正参数适用。");
        var units = indices.Select(i => OrthogonalityParams.CanonicalUnit(session.ChannelUnits[i])).ToArray();
        if (units.Distinct().Count() != 1 || string.IsNullOrEmpty(units[0]))
            throw new ArgumentException("所选三个通道必须使用相同的磁场单位，不能包含温度等辅助通道。");
        profile.ValidateUnit(units[0]);
        return indices;
    }

    // ---- 筛选 ----

    private bool FilterSession(object obj)
    {
        if (obj is not SessionInfo session) return false;

        // 名称搜索
        if (!string.IsNullOrWhiteSpace(SearchText) &&
            !session.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) &&
            !(session.Notes?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false))
            return false;

        // 日期范围
        if (FilterStartDate.HasValue && session.StartedAt < FilterStartDate.Value)
            return false;
        if (FilterEndDate.HasValue && session.StartedAt >= FilterEndDate.Value.Date.AddDays(1))
            return false;

        // 传感器类型
        if (FilterSensorType.HasValue && session.SensorType != FilterSensorType.Value)
            return false;

        return true;
    }

    partial void OnSearchTextChanged(string value) => SessionsView.Refresh();
    partial void OnFilterStartDateChanged(DateTime? value) => SessionsView.Refresh();
    partial void OnFilterEndDateChanged(DateTime? value) => SessionsView.Refresh();
    partial void OnFilterSensorTypeChanged(SensorType? value) => SessionsView.Refresh();

    // ---- 辅助方法 ----

    /// <summary>新会话的默认名称：协议名 + 开始时间，例如“三轴 ASCII (逗号分隔) 2026-10-08 09:30:15”。</summary>
    internal static string DefaultSessionName(string? protocolName, DateTime localTime)
    {
        var protocol = string.IsNullOrWhiteSpace(protocolName) ? "采集" : protocolName.Trim();
        return $"{protocol} {localTime:yyyy-MM-dd HH:mm:ss}";
    }

    /// <summary>导出文件的默认名：会话名（默认即协议名 + 时间）；改过名、不含开始日期时补上开始时间，再接备注。</summary>
    internal static string DefaultExportFileName(SessionInfo session)
    {
        var notes = SanitizeForFileName(session.Notes);
        var baseName = SessionFileBaseName(session);
        return string.IsNullOrEmpty(notes) ? $"{baseName}.csv" : $"{baseName}_{notes}.csv";
    }

    private static string SessionFileBaseName(SessionInfo session)
    {
        // 时间里的冒号不能出现在文件名中，换成短横线，保留可读的时分秒。
        var name = SanitizeForFileName(session.Name.Replace(':', '-'), maxLength: 120);
        var started = session.StartedAt.ToString("yyyy-MM-dd_HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
        if (name.Length == 0) return started;
        return name.Contains(started[..10]) ? name : $"{name}_{started}";
    }

    private static string SanitizeForFileName(string? notes, int maxLength = 60)
    {
        if (string.IsNullOrWhiteSpace(notes)) return string.Empty;

        var invalidChars = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder();
        foreach (var c in notes)
        {
            if (c == '\n' || c == '\r' || c == '\t') { sb.Append(' '); continue; }
            if (Array.IndexOf(invalidChars, c) >= 0) continue;
            sb.Append(c);
        }

        // 压缩连续空白为单空格
        var result = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        if (result.Length > maxLength) result = result[..maxLength];
        // 空格替换为下划线
        return result.Replace(' ', '_');
    }
}
