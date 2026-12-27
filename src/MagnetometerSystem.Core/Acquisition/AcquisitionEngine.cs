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
public sealed class AcquisitionEngine
{
    private readonly DataBus _bus;
    private readonly AcquisitionSession _session;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private volatile Receiver? _current;
    private volatile AcquisitionDisplay _display = new();

    public AcquisitionEngine(DataBus bus, IDataStorageService storage, TimeProvider? time = null)
    {
        _bus = bus;
        _session = new(bus, storage, time ?? TimeProvider.System);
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
    public bool IsStoppedUnsaved => _current is { Disconnected: true, Finished: false };
    public long ReceivedBytes => _current?.Bytes ?? 0;
    public long UnacceptedBytes => _current?.Unaccepted ?? 0;
    public long ParseErrors => _current?.Errors ?? 0;
    public string? ReceiveError => _current?.ReceiveError;
    public string? LastDiagnostic => _current?.LastDiagnostic;
    public Exception? StopError => _current?.StopError;
    public void SetDisplay(AcquisitionDisplay display) => _display = display;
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
            var receiver = new Receiver(this, factory.Create(connection), config, parser, recorder);
            _current = receiver;
            try
            {
                await _bus.PublishAcquisitionStartingAsync(config, connection);
                if (receiver.Faulted || SaveState.SessionId == null)
                    throw new InvalidOperationException("采集准备期间已停止或发生保存故障，不能开始接收。");
                _bus.PublishAcquisitionStarted(config);
                await receiver.ConnectAsync();
                Notify(StateChanged);
            }
            catch (Exception start)
            {
                try { await StopCoreAsync(receiver); }
                catch (Exception cleanup) { throw new AggregateException(start, cleanup); }
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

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
        try
        {
            if (!receiver.Disconnected)
            {
                await receiver.DisconnectAsync().ConfigureAwait(false);
                Notify(StateChanged);
            }
            await receiver.DrainAsync().ConfigureAwait(false);
            if (ReferenceEquals(_bus.CurrentConnection, receiver.Device)) _bus.PublishConnectionChanged(null);
            await _bus.PublishAcquisitionStoppingAsync().ConfigureAwait(false);
            receiver.StopError = null;
            receiver.Finished = true;
            _bus.PublishAcquisitionStopped();
        }
        catch (Exception error)
        {
            receiver.StopError = error;
            throw;
        }
        finally { Notify(StateChanged); }
    }

    public async Task RetryAsync()
    {
        var receiver = _current;
        if (await _session.RetryAsync().ConfigureAwait(false) != null)
            await StopAsync(receiver).ConfigureAwait(false);
    }

    private void OnFault(Exception error, long generation)
    {
        var receiver = _current;
        if (generation != _bus.AcceptanceGeneration || receiver == null || receiver.Finished || receiver.Faulted) return;
        receiver.Faulted = true;
        ScheduleStop(receiver);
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
    private sealed class Receiver(AcquisitionEngine owner, IDeviceConnection device, SensorConfig config,
        IDataParser parser, IBlockRecorder? recorder)
    {
        private readonly ReceiveQueue _queue = new(ReceiveQueue.DefaultCapacity, TimeSpan.FromSeconds(10));
        private readonly AcquisitionPreview _preview = new();
        private readonly ISensorAdapter _adapter = SensorAdapterFactory.Create(config);
        private readonly string[] _units = config.ChannelUnits.ToArray();
        private readonly OrthogonalityCorrector _corrector = new();
        private IDataParser _parser = parser;
        private Task _worker = Task.CompletedTask;
        private long _segment, _sequence, _bytes, _lastAcceptedEnd, _errors, _rejected;
        private ReceivedBlock? _arrival;
        private bool _insideSegment;
        private bool _disposed;
        public IDeviceConnection Device => device;
        public volatile bool Connected, Disconnected, Finished, Faulted;
        public volatile string? ReceiveError, LastDiagnostic;
        public volatile Exception? StopError;
        public int StopScheduled;
        public long Bytes => Interlocked.Read(ref _bytes);
        public long Errors => Interlocked.Read(ref _errors);
        public long Unaccepted => Faulted || ReceiveError != null ? Math.Max(0, Bytes - Interlocked.Read(ref _lastAcceptedEnd)) : 0;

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
            await _worker.ConfigureAwait(false);
            if (!_disposed)
            {
                await device.DisposeAsync().ConfigureAwait(false);
                _disposed = true;
            }
        }

        private void ConnectionChanged(object? sender, bool connected)
        {
            Connected = connected;
            owner.UpdateState();
        }

        private void Error(object? sender, string error) => Diagnose(error);

        private void SegmentChanged(object? sender, bool started)
        {
            if (started) _segment++;
            _insideSegment = started;
            owner._bus.SetReceivingSegment(started ? _segment : 0);
        }

        // TCP 读循环和串口读取边界各自保证串行。绝不从连接状态变化推断段结束。
        private void Receive(object? sender, byte[] data)
        {
            if (Disconnected || data.Length == 0) return;
            var time = owner._bus.Clock.UtcNow;
            var sequence = ++_sequence;
            Interlocked.Add(ref _bytes, data.Length);
            if (!_insideSegment) SegmentChanged(sender, true); // 只实现 DataReceived 的连接在首次交付时开段。
            if (ReceiveError != null) return;
            _arrival = new(sequence, _segment, time, data.ToArray());
        }

        private void EnqueueArrival(object? sender, byte[] data)
        {
            if (_arrival is not { } block) return;
            _arrival = null;
            if (!_queue.Enqueue(block))
                FailReceive($"接收积压超过内存或等待上限，第 {block.Sequence} 块起未入队，已停止接收。");
        }

        private void FailReceive(string error)
        {
            ReceiveError = error;
            RequestStop();
            owner.ScheduleStop(this);
            Diagnose(error);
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
            bool recorderFailed = false;
            DateTime? latestHostReading = null;
            long segment = 0, offset = 0, segmentStart = 0;
            await foreach (var block in _queue.ReadAllAsync().ConfigureAwait(false))
            {
                if (recorderFailed) continue;
                if (block.Segment != segment)
                {
                    _parser.Reset();
                    segment = block.Segment;
                    owner._bus.ReadingSegment = segment;
                    segmentStart = offset;
                }
                offset += block.Data.Length;
                if (recorder != null)
                {
                    try { await recorder.AppendAsync(block).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        recorderFailed = true;
                        FailReceive($"记录第 {block.Sequence} 块失败，已停止接收: {ex.Message}");
                        continue;
                    }
                }
                if (Faulted) continue;
                var data = block.Bytes;
                try
                {
                    _parser.Feed(data, 0, data.Length, block.ReceivedAtUtc);
                    while (!Faulted && _parser.TryParse(out var reading))
                    {
                        if (reading == null) continue;
                        var raw = _adapter.Process(reading);
                        if (!owner._bus.TryPublishAcquisitionReading(raw)) break;
                        if (_parser is not Ctmbs3X2000Parser && (latestHostReading == null || raw.TimestampUtc > latestHostReading))
                            latestHostReading = raw.TimestampUtc;
                        Interlocked.Exchange(ref _lastAcceptedEnd, segmentStart + _parser.ConsumedBytes);
                        var display = raw;
                        try { display = owner._display.Apply(_corrector, raw, _units); }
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
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _errors);
                    _parser.Reset();
                    segmentStart = offset;
                    Diagnose("接收解析失败，已重置解析器: " + ex.Message);
                }
                if (owner.HasDiagnostics)
                    _preview.Append(data, owner._display.Hex, (_parser as IParserDiagnostics)?.Records);
                owner.UpdateDiagnostics();
            }
            _parser.Reset();
            if (latestHostReading.HasValue) owner._session.IncludeReadingTime(latestHostReading.Value);
            if (Faulted) Trace.TraceError($"保存故障：收到 {Bytes} 字节，最后接纳帧之后有 {Unaccepted} 字节未接纳。");
        }
    }
}
