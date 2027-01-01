using System.Diagnostics;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Core.Sensors;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;

namespace MagnetometerSystem.Core.Acquisition;

/// <summary>
/// 一个 DataBus、一个采集引擎。生命周期操作按连接、会话的顺序取门；
/// 接收、故障通知和写入线程从不等待生命周期门，重试先释放会话门再完成停止。
/// </summary>
public sealed partial class AcquisitionEngine
{
    private readonly DataBus _bus;
    private readonly long _receiveCapacity;
    private readonly TimeSpan _receiveWait;
    private readonly AcquisitionSession _session;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private volatile Receiver? _current;
    private volatile AcquisitionFault? _openFailure;
    private readonly object _displayGate = new();
    private volatile AcquisitionDisplay _display = new();

    public AcquisitionEngine(DataBus bus, IDataStorageService storage, TimeProvider? time = null)
        : this(bus, storage, time ?? TimeProvider.System, ReceiveQueue.DefaultCapacity, TimeSpan.FromSeconds(10)) { }

    internal AcquisitionEngine(DataBus bus, IDataStorageService storage, TimeProvider time, long receiveCapacity, TimeSpan receiveWait)
    {
        (_receiveCapacity, _receiveWait) = (receiveCapacity, receiveWait);
        _bus = bus;
        _session = new(bus, storage, time);
        _session.Changed += () => Notify(SaveChanged);
        bus.AcceptanceFaulted += OnFault;
    }

    public static string DefaultSessionName(string? protocolName, DateTime localTime)
    {
        var protocol = string.IsNullOrWhiteSpace(protocolName) ? "采集" : protocolName.Trim();
        return $"{protocol} {localTime:yyyy-MM-dd HH:mm:ss}";
    }

    public AcquisitionSaveState SaveState => _session.State;
    public bool IsActive => _current is { Finished: false };
    public bool IsConnected => _current is { Disconnected: false, Connected: true };
    public bool IsDisconnecting => _current is { Disconnecting: true };
    public bool IsStoppedUnsaved => _current is { Disconnected: true, Finished: false };
    public long ReceivedBytes => _current?.Bytes ?? 0;
    public long UnacceptedBytes => _current?.Unaccepted ?? 0;
    public string? RawSessionId => _current?.RawSessionId;
    public RawProgress? RawProgress => _current?.Recording?.Progress;
    public long ParseErrors => _current?.Errors ?? 0;
    // 三项可以同时存在。例如记录失败触发停止，尾批保存又发生故障。
    public AcquisitionFault? ReceiveFault => _current?.ReceiveFault;
    public AcquisitionFault? ConnectionFault => _current?.ConnectionFault ?? _openFailure;
    public AcquisitionFault? DatabaseFault => _current?.DatabaseFault;
    public string? LastDiagnostic => _current?.LastDiagnostic;
    public Exception? StopError => _current?.StopError;
    public void SetDisplay(AcquisitionDisplay display)
    {
        // 与新会话登记互斥，保证发布快照前已绑定当前布局。接收线程不需要取锁。
        lock (_displayGate)
        {
            if (_current is { Finished: false } receiver) display.BindSession(receiver.Layout);
            _display = display;
        }
    }

    public AcquisitionDiagnostics DrainDiagnostics() => _current?.Drain() ?? new([], [], 0);

    public event Action? StateChanged;
    public event Action? SaveChanged;
    public event Action? DiagnosticsChanged;

    private bool HasDiagnostics => DiagnosticsChanged != null;
    private void UpdateState() => Notify(StateChanged);
    private void UpdateDiagnostics() => Notify(DiagnosticsChanged);

    private static void Notify(Action? handlers)
    {
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
            try { handler(); }
            catch (Exception ex) { Trace.TraceError($"采集状态订阅者异常: {ex}"); }
    }

    public async Task StartAsync(IConnectionFactory factory, ConnectionConfig connection, ProtocolConfig protocol,
        double sampleRate, IBlockRecorder? recorder = null)
    {
        connection = connection.Snapshot();
        var frozen = ProtocolConfig.FromJson(protocol.ToJson()) ?? throw new InvalidOperationException("协议配置无效");
        frozen.Validate();
        var config = new SensorConfig
        {
            Type = SensorType.Generic, SampleRate = sampleRate, ProtocolType = frozen.Name,
            ChannelCountOverride = frozen.DerivedChannelCount,
            ChannelNamesOverride = frozen.DerivedChannelNames.ToArray(),
            ChannelUnitsOverride = frozen.DerivedChannelUnits.ToArray()
        };
        if (!config.ValidateSampleRate())
            throw new ArgumentException("标称采样率必须是有限正数；实际节奏由设备决定");

        await _lifecycle.WaitAsync();
        try
        {
            if (IsActive) throw new InvalidOperationException("上一个会话尚未完成保存，请先重试存储。");
            var parser = ParserFactory.Create(frozen, _bus.Clock);
            _openFailure = null;
            _current = null;
            IDeviceConnection device;
            try { device = factory.Create(connection); }
            catch (Exception ex)
            {
                _openFailure = new(AcquisitionFaultSource.Connection, ex.Message, Endpoint(connection), 0, 0, 0, 0, 0);
                Notify(StateChanged);
                throw;
            }
            var receiver = new Receiver(this, device, config, parser, recorder, frozen);
            try
            {
                lock (_displayGate)
                {
                    _current = receiver;
                    _display.BindSession(receiver.Layout);
                }
                if (receiver.Recording != null) _bus.Clock.Jumped += receiver.Recording.ClockChanged;
                await _bus.PublishAcquisitionStartingAsync(config, connection);
                if (receiver.Faulted || SaveState.SessionId == null)
                    throw new InvalidOperationException("采集准备期间已停止或发生保存故障，不能开始接收。");
                if (recorder != null)
                    await receiver.PrepareAsync(new(SaveState.SessionId, _session.Name, _session.StartedUtc,
                        frozen.ToJson(), sampleRate, parser is Ctmbs3X2000Parser ? "ctmbs-device-v1" : "host-receipt-v1"));
                _bus.PublishAcquisitionStarted(config);
                await receiver.ConnectAsync();
                Notify(StateChanged);
            }
            catch (Exception start)
            {
                if (_session.State.Failure != null || ReferenceEquals(_session.CreationFailure, start))
                    receiver.DatabaseFailed(start);
                else if (receiver.ReceiveFault == null) receiver.ConnectionFailed(start.Message);
                try { await StopCoreAsync(receiver); }
                catch (Exception cleanup) { throw new AggregateException(start, cleanup); }
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    private static string Endpoint(ConnectionConfig config) => config.Type == ConnectionType.Tcp
        ? $"{config.IpAddress}:{config.Port}" : config.PortName;

    public Task StopAsync() => StopAsync(null);

    private async Task StopAsync(Receiver? receiver)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            receiver ??= _current;
            if (receiver != null && ReferenceEquals(receiver, _current) && !receiver.Finished)
                await StopCoreAsync(receiver).ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StopCoreAsync(Receiver receiver)
    {
        bool endingSession = false;
        try
        {
            if (!receiver.Disconnected)
            {
                receiver.Disconnecting = true;
                try { await receiver.DisconnectAsync().ConfigureAwait(false); }
                catch (Exception first)
                {
                    // USB 串口拔出时，驱动可能已释放句柄却在首次关闭时报错。只补一次断开，绝不重试写库。
                    Trace.TraceWarning($"首次断开失败，正在重试: {first}");
                    await receiver.DisconnectAsync().ConfigureAwait(false);
                }
                finally { receiver.Disconnecting = false; }
                Notify(StateChanged);
            }
            await receiver.DrainAsync().ConfigureAwait(false);
            if (ReferenceEquals(_bus.CurrentConnection, receiver.Device)) _bus.PublishConnectionChanged(null);
            endingSession = true;
            await _bus.PublishAcquisitionStoppingAsync().ConfigureAwait(false);
            await receiver.CloseRecordingAsync().ConfigureAwait(false);
            receiver.StopError = null;
            if (_session.State.Failure == null && _session.CreationFailure == null) receiver.DatabaseFault = null;
            receiver.Finished = true;
            _bus.PublishAcquisitionStopped();
        }
        catch (Exception error)
        {
            var cause = endingSession ? _session.State.Failure ?? error : error;
            if (endingSession)
            {
                receiver.DatabaseFailed(cause);
                await receiver.CloseRecordingAsync().ConfigureAwait(false);
            }
            else receiver.ConnectionFailed(error.Message);
            receiver.StopError = cause;
            throw;
        }
        finally { Notify(StateChanged); }
    }

    public async Task RetryAsync()
    {
        var receiver = _current;
        if (await _session.RetryAsync().ConfigureAwait(false) is { } id)
        {
            await StopAsync(receiver).ConfigureAwait(false);
            Trace.TraceInformation($"重试保存完成，会话 {id}");
        }
        // 先独立完成读数提交和会话结束，再补帧索引。禁止与下一次开始或另一次补写交错。
        if (receiver?.Recording == null) return;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(receiver, _current) && receiver.Finished)
            {
                try { await receiver.Recording.RetryCloseAsync(SaveState.Saved).ConfigureAwait(false); }
                catch (Exception) { Trace.TraceWarning($"原始报文收尾重试未完成，会话 {receiver.RawSessionId}"); }
                Notify(StateChanged);
            }
        }
        finally { _lifecycle.Release(); }
    }

    private void OnFault(Exception error, long generation)
    {
        var receiver = _current;
        if (generation != _bus.AcceptanceGeneration || receiver == null || receiver.Finished || receiver.Faulted) return;
        // 接收、解析都已结束时，仍记录尾批写入错误，但无需再次发起自动停止。
        bool stopInput = !receiver.InputCompleted;
        if (stopInput) receiver.Faulted = true;
        receiver.DatabaseFailed(error);
        if (stopInput) ScheduleStop(receiver);
        Notify(StateChanged);
    }

    private void ScheduleStop(Receiver receiver)
    {
        if (Interlocked.Exchange(ref receiver.StopScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await StopAsync(receiver).ConfigureAwait(false); }
            catch (Exception ex) { Trace.TraceError($"采集已停止，未保存数据仍待重试: {ex}"); }
        });
    }

    /// <summary>每次手动连接独享。重连只切换段；旧回调持有旧对象，不能访问下一次的解析器或队列。</summary>
    private sealed partial class Receiver(AcquisitionEngine owner, IDeviceConnection device, SensorConfig config,
        IDataParser parser, IBlockRecorder? recorder, ProtocolConfig frozen)
    {
        private readonly long _receiveBase = owner._bus.ReceivePosition;
        private readonly ReceiveQueue _queue = new(owner._receiveCapacity, owner._receiveWait);
        private readonly AcquisitionPreview _preview = new();
        private readonly ISensorAdapter _adapter = SensorAdapterFactory.Create(config);
        private readonly string[] _units = config.ChannelUnits.ToArray();
        private readonly OrthogonalityCorrector _corrector = new();
        public Lazy<AcquisitionChannelLayout> Layout { get; } = new(() => new(frozen));
        private AcquisitionDisplay? _checkedDisplay;
        private bool _layoutMatches;
        private IDataParser _parser = parser;
        private Task _worker = Task.CompletedTask;
        private long _segment, _sequence, _bytes, _lastAcceptedEnd, _errors, _rejected;
        private ReceivedBlock? _arrival;
        // 解析任务独占，排空后交收尾读取。接纳开关可能先于 OnFault 关闭，不能抢先设置自动停收使用的 Faulted。
        private bool _refusedFrame;
        private bool ParsingStopped => Faulted || _refusedFrame;
        private bool _insideSegment;
        private bool _disposed;
        private long _unaccepted;
        public IDeviceConnection Device => device;
        public volatile bool Connected, Disconnecting, Disconnected, Finished, Faulted;
        public bool InputCompleted => Disconnected && _worker.IsCompleted;
        public volatile AcquisitionFault? ReceiveFault, DatabaseFault, ConnectionFault;
        public volatile string? LastDiagnostic;
        public volatile Exception? StopError;
        public int StopScheduled;
        public long Bytes => Interlocked.Read(ref _bytes);
        public long Errors => Interlocked.Read(ref _errors);
        public long Unaccepted => Interlocked.Read(ref _unaccepted);

        public async Task ConnectAsync()
        {
            device.ReceiveSegmentChanged += SegmentChanged;
            // 同一次同步通知内先给收到的字节计时、编号，再让命令页直接判定应答，
            // 最后移交测量队列。即使命令匹配耗时或队列已满，也不会分别推迟取时或本次 ACK。
            device.DataReceived += Receive;
            owner._bus.PublishConnectionChanged(device);
            device.DataReceived += EnqueueArrival;
            device.ErrorOccurred += Error;
            device.ConnectionStateChanged += ConnectionChanged;
            if (Recording != null) _writer = Task.Run(WriteRecordingAsync);
            _worker = Task.Run(ConsumeAsync);
            await device.ConnectAsync().ConfigureAwait(false);
            Connected = device.IsConnected;
        }

        public void RequestStop() => _queue.RequestStop();

        public async Task DisconnectAsync()
        {
            // 先取消物理读取，再唤醒已读到最后一块、正等队列空位的回调。
            var closing = device.DisconnectAsync();
            RequestStop();
            await closing.ConfigureAwait(false);
            // 只实现 DataReceived 的连接没有独立的段尾。物理断开返回后才允许补齐。
            if (_insideSegment && Recording != null) SegmentChanged(device, false);
            device.ReceiveSegmentChanged -= SegmentChanged;
            device.DataReceived -= Receive;
            device.DataReceived -= EnqueueArrival;
            device.ErrorOccurred -= Error;
            device.ConnectionStateChanged -= ConnectionChanged;
            // 不把排空、慢订阅者或重试耗时计入会话。
            owner._session.MarkStopped(owner._bus.Clock.UtcNow);
            Disconnected = true;
            Connected = false;
            _queue.Complete();
        }

        public async Task DrainAsync()
        {
            await Task.WhenAll(_worker, _writer).ConfigureAwait(false);
            UpdateUnaccepted();
            if (!_disposed)
            {
                await device.DisposeAsync().ConfigureAwait(false);
                _disposed = true;
            }
        }

        private void ConnectionChanged(object? sender, bool connected)
        {
            Connected = connected;
            if (connected) ConnectionFault = null;
            Trace.TraceInformation($"连接状态: {(connected ? "已连接" : "已断开")} {Endpoint(device.Config)}");
            owner.UpdateState();
        }

        private void Error(object? sender, string error)
        {
            ConnectionFailed(error);
            Diagnose(error);
        }

        public void ConnectionFailed(string reason) =>
            ConnectionFault = AtProgress(AcquisitionFaultSource.Connection, reason, Endpoint(device.Config));

        public void DatabaseFailed(Exception error)
        {
            var failure = AtProgress(AcquisitionFaultSource.Database, error.Message, owner.SaveState.SessionId ?? "创建数据库会话");
            Interlocked.CompareExchange(ref DatabaseFault, failure, null);
        }

        private AcquisitionFault AtProgress(AcquisitionFaultSource source, string reason, string? location)
        {
            var save = owner.SaveState;
            return new(source, reason, location, Interlocked.Read(ref _segment), Interlocked.Read(ref _sequence),
                Bytes, save.Accepted, save.Saved);
        }

        private void SegmentChanged(object? sender, bool started)
        {
            if (started)
            {
                _segment++;
                if (Recording != null)
                {
                    var begin = new ReceivedBlock(-1, _segment, owner._bus.Clock.UtcNow, [],
                        Stopwatch.GetElapsedTime(_epoch).Ticks);
                    if (!_queue.Enqueue(begin))
                        FailReceive(AcquisitionFaultSource.ReceiveBacklog, "段界等待超过积压上限",
                            new(_sequence + 1, _segment, begin.ReceivedAtUtc, []), Bytes, Endpoint(device.Config));
                }
            }
            else _queue.EndSegment(_segment, Recording == null ? null :
                new ReceivedBlock(0, _segment, owner._bus.Clock.UtcNow, [], Stopwatch.GetElapsedTime(_epoch).Ticks));
            _insideSegment = started;
            owner._bus.SetReceivingSegment(started ? _segment : 0);
        }

        // TCP 读循环和串口读取边界各自保证串行。绝不从连接状态变化推断段结束。
        private void Receive(object? sender, byte[] data)
        {
            if (Disconnected || data.Length == 0) return;
            owner._bus.AdvanceReceivePosition(data.Length);
            var time = owner._bus.Clock.UtcNow;
            var sequence = ++_sequence;
            Interlocked.Add(ref _bytes, data.Length);
            if (!_insideSegment) SegmentChanged(sender, true); // 只实现 DataReceived 的连接在首次交付时开段。
            if (ReceiveFault != null) return;
            _arrival = new(sequence, _segment, time, data.ToArray(), Stopwatch.GetElapsedTime(_epoch).Ticks);
        }

        private void EnqueueArrival(object? sender, byte[] data)
        {
            if (_arrival is not { } block) return;
            _arrival = null;
            if (!_queue.Enqueue(block))
                FailReceive(AcquisitionFaultSource.ReceiveBacklog, "接收积压超过内存或等待上限",
                    block, Bytes - block.Data.Length, Endpoint(device.Config));
        }

        private void FailReceive(AcquisitionFaultSource source, string reason, ReceivedBlock block,
            long offset, string location, long? frameIndexOffset = null)
        {
            var state = owner.SaveState;
            var fault = new AcquisitionFault(source, reason, location, block.Segment, block.Sequence, offset,
                state.Accepted, state.Saved, frameIndexOffset);
            // 记录器可能在处理积压时失败。保留最早无法确认的字节位置。
            var previous = ReceiveFault;
            while (previous == null || offset < previous.ByteOffset)
            {
                var found = Interlocked.CompareExchange(ref ReceiveFault, fault, previous);
                if (ReferenceEquals(previous, found)) break;
                previous = found;
            }
            RequestStop();
            owner.ScheduleStop(this);
            if (source == AcquisitionFaultSource.Recording)
                Trace.TraceError($"原始报文故障停收，会话 {RawSessionId}，段 {block.Segment}，块 {block.Sequence}，位置 {offset}");
            else Trace.TraceError($"采集停收 {source}，段 {block.Segment}，块 {block.Sequence}，位置 {offset}: {reason}");
            owner.UpdateState();
        }

        private void Diagnose(string message)
        {
            if (Interlocked.Exchange(ref LastDiagnostic, message) == message) return;
            Trace.TraceError(message);
            owner.UpdateDiagnostics();
        }

        public AcquisitionDiagnostics Drain() => _preview.Drain();

        private async Task ConsumeAsync()
        {
            DateTime? latestHostReading = null;
            long segment = 0, offset = 0, segmentStart = 0;
            ReceivedBlock current = default;
            bool failed = false;
            try
            {
                if (Recording != null && _parser is IParserDiagnostics { Records: { } log })
                    log.OnDiscard = (kind, start, length, reason) =>
                    {
                        // 定长协议可能看完类型就拒收。候选帧的预计长度不能指向尚未交付的字节。
                        if (kind == ParseOutcome.Rejected)
                            length = checked((int)Math.Min(length, offset - segmentStart - start));
                        Recording.IndexFrame(new(kind == ParseOutcome.Skipped ? RawFrameKind.Skipped : RawFrameKind.Rejected,
                            segment, start, length, 0, reason));
                    };
                var input = Recording?.ReadPublishedAsync() ?? _queue.ReadAllAsync();
                await foreach (var block in input.ConfigureAwait(false))
                {
                    if (failed) continue;
                    if (block.Sequence == 0)
                    {
                        FinishSegment();
                        continue;
                    }
                    current = block;
                    if (block.Segment != segment)
                    {
                        FinishSegment();
                        segment = block.Segment;
                        owner._bus.ReadingSegment = segment;
                        segmentStart = offset;
                    }
                    if (Recording == null && recorder is { Enabled: true })
                    {
                        try { await recorder.AppendAsync(block).ConfigureAwait(false); }
                        catch (Exception ex)
                        {
                            // 设备被拔掉时，连路径查询也可能失败，不能盖住首次写入错误。
                            string location;
                            try { location = recorder.Location; }
                            catch (Exception pathError) { location = $"路径不可用（{pathError.Message}）"; }
                            FailReceive(AcquisitionFaultSource.Recording, ex.Message, block, offset, location);
                            failed = true;
                            continue;
                        }
                    }
                    offset += block.Data.Length;
                    if (!ParsingStopped) Parse(block, segmentStart, ref latestHostReading);
                }
                if (!failed) FinishSegment();
            }
            catch (RawRecordingException ex) when (Recording != null)
            {
                FileFailed(ex);
            }
            catch (Exception ex)
            {
                // 未预料的解析、段尾处理或诊断异常不能让停止流程永久等待一个失败的任务。
                Interlocked.Increment(ref _errors);
                FailReceive(AcquisitionFaultSource.Processing, ex.Message, current,
                    Math.Max(0, offset - current.Data.Length), "解析与诊断");
                if (Recording == null)
                    await foreach (var _ in _queue.ReadAllAsync().ConfigureAwait(false)) { }
            }
            finally
            {
                if (latestHostReading.HasValue) owner._session.IncludeReadingTime(latestHostReading.Value);
            }

            void FinishSegment()
            {
                if (segment == 0) return;
                long partialOffset = _parser.IncompleteFrameOffset;
                long remaining = offset - segmentStart - partialOffset;
                // 数据库故障后没有交给解析器的字节单独计入未接纳量，不能误报为残帧。
                if (!ParsingStopped && remaining > 0)
                {
                    Recording?.IndexFrame(new(RawFrameKind.Partial, segment, partialOffset,
                        checked((int)remaining), 0, "段尾残帧"));
                    _preview.IncompleteFrame(segment, remaining);
                    Interlocked.Increment(ref _errors);
                    owner.UpdateDiagnostics();
                }
                _parser.Reset();
                segment = 0;
            }
        }

        private void Parse(ReceivedBlock block, long segmentStart, ref DateTime? latestHostReading)
        {
            var data = block.Bytes;
            _parser.Feed(data, 0, data.Length, block.ReceivedAtUtc);
            while (!Faulted && _parser.TryParse(out var reading))
            {
                if (reading == null) continue;
                var raw = _adapter.Process(reading);
                // 接纳原值前只读解析器的帧边界，不能提前读可选的诊断预览。
                // 内置解析器给出重同步后的实际帧长；未提供时用上一接纳帧末尾作安全下界。
                int length = _parser.ParsedFrameLength;
                long start = length > 0
                    ? segmentStart + _parser.ConsumedBytes - length
                    : Math.Max(segmentStart, _lastAcceptedEnd);
                raw.ReceiveOffset = _receiveBase + start;
                if (!owner._bus.TryPublishAcquisitionReading(raw))
                {
                    _refusedFrame = true;
                    IndexReading(block, accepted: false);
                    break;
                }
                if (_parser is not Ctmbs3X2000Parser && (latestHostReading == null || raw.TimestampUtc > latestHostReading))
                    latestHostReading = raw.TimestampUtc;
                _lastAcceptedEnd = segmentStart + _parser.ConsumedBytes;
                IndexReading(block, accepted: true);
                var display = raw;
                try
                {
                    // 接收线程独占。只在快照变化或本会话首帧核对一次，避免逐帧遍历通道。
                    var settings = owner._display;
                    if (!ReferenceEquals(settings, _checkedDisplay))
                    {
                        _layoutMatches = settings.MatchesSession(Layout);
                        _checkedDisplay = settings;
                        if (!_layoutMatches)
                            Diagnose("改正未应用，原始数据已保留: 改正通道与本次采集协议不一致，请重新确认通道映射。");
                    }
                    if (_layoutMatches) display = settings.Apply(_corrector, raw, _units);
                }
                catch (Exception ex) { Diagnose("改正未应用，原始数据已保留: " + ex.Message); }
                owner._bus.PublishProcessedReading(display);
            }
            if (_parser is IParserDiagnostics diagnostics)
            {
                long rejected = diagnostics.RejectedFrameCount - _rejected;
                _rejected = diagnostics.RejectedFrameCount;
                Interlocked.Add(ref _errors, rejected);
                if (rejected > 0 && diagnostics.LastError != null) Diagnose(diagnostics.LastError);
            }
            if (owner.HasDiagnostics)
                _preview.Append(data, owner._display.Hex, (_parser as IParserDiagnostics)?.Records);
            owner.UpdateDiagnostics();
        }

        // 普通订阅者返回后才有准确的最后一帧位置。不要在刚断开、积压还未排空时估算。
        private void UpdateUnaccepted()
        {
            if (!ParsingStopped && ReceiveFault == null) return;
            long missing = Math.Max(0, Bytes - _lastAcceptedEnd);
            if (Interlocked.Exchange(ref _unaccepted, missing) == missing) return;
            Trace.TraceError($"采集故障：收到 {Bytes} 字节，最后接纳帧之后有 {missing} 字节未接纳。");
            owner.UpdateState();
        }
    }
}
