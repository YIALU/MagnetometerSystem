using System.Diagnostics;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Ports;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Core.Sensors;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>
/// 连接配置 ViewModel
/// </summary>
public partial class ConnectionViewModel : ObservableObject
{
    private readonly IConnectionFactory _connectionFactory;
    private readonly DataBus _dataBus;
    private readonly OrthogonalityCorrector _orthogonalityCorrector;
    private readonly ICalibrationRepository _calibrationRepository;
    private IDeviceConnection? _connection;
    private IDataParser? _parser;
    private ISensorAdapter? _sensorAdapter;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly object _receiveGate = new();
    private readonly Queue<string> _rawDisplayQueue = new();
    private int _receiveUiPending;
    private long _receivedBytes, _parsedCount, _parseErrors;
    private long _lastParserRejectedCount;
    private string _activeEndpoint = "";
    private bool _sessionPrepared;
    private string? _preparedSessionId;
    private int _rejectIncomingData;
    private int _faultStopRequested;
    private long _acquisitionGeneration;
    private string[] _activeChannelUnits = [];
    private string? _lastReportedError;

    // ---- 传感器配置 ----

    [ObservableProperty]
    private SensorType _selectedSensorType = SensorType.Generic;

    public SensorType[] SensorTypes { get; } = Enum.GetValues<SensorType>();

    [ObservableProperty]
    private double _sampleRate = 10.0;

    public double[] PresetSampleRates { get; } = SensorConfig.PresetSampleRates;

    // ---- 协议配置 ----

    [ObservableProperty]
    private ProtocolConfig _protocolConfig = ProtocolConfig.CreateDefaultAsciiTriaxial();

    [ObservableProperty]
    private ObservableCollection<ProtocolConfig> _savedProtocols = new();

    [ObservableProperty]
    private ProtocolConfig? _selectedSavedProtocol;

    public ProtocolCategory[] ProtocolCategories { get; } = Enum.GetValues<ProtocolCategory>();

    public ChecksumType[] ChecksumTypes { get; } = Enum.GetValues<ChecksumType>();

    public FieldDataType[] FieldDataTypes { get; } = Enum.GetValues<FieldDataType>();

    public SegmentType[] AvailableSegmentTypes { get; } =
        [SegmentType.Header, SegmentType.LengthField, SegmentType.DataField,
         SegmentType.Checksum, SegmentType.Tail, SegmentType.Padding];

    public ChecksumAlgorithm[] ChecksumAlgorithms { get; } = Enum.GetValues<ChecksumAlgorithm>();

    [ObservableProperty]
    private ObservableCollection<FrameSegment> _protocolSegments = new();

    // ---- 连接类型 ----

    [ObservableProperty]
    private ConnectionType _selectedConnectionType = ConnectionType.Serial;

    public ConnectionType[] ConnectionTypes { get; } = Enum.GetValues<ConnectionType>();

    // ---- 串口参数 ----

    [ObservableProperty]
    private ObservableCollection<string> _availablePorts = new();

    [ObservableProperty]
    private string _selectedPort = "COM1";

    [ObservableProperty]
    private int _baudRate = 115200;

    public int[] BaudRates { get; } = [9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600];

    [ObservableProperty]
    private int _dataBits = 8;

    public int[] DataBitsOptions { get; } = [7, 8];

    [ObservableProperty]
    private string _parity = "None";

    public string[] Parities { get; } = ["None", "Odd", "Even"];

    [ObservableProperty]
    private double _stopBits = 1.0;

    public double[] StopBitsOptions { get; } = [1.0, 1.5, 2.0];

    // ---- TCP 参数 ----

    [ObservableProperty]
    private string _ipAddress = "192.168.1.100";

    [ObservableProperty]
    private int _port = 5000;

    // ---- 状态 ----

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty] private bool _isConnecting;
    [ObservableProperty] private bool _isAcquiring;
    [ObservableProperty] private long _receivedByteCount;
    [ObservableProperty] private long _parsedReadingCount;
    [ObservableProperty] private long _parseErrorCount;
    [ObservableProperty] private string _lastError = "";

    [ObservableProperty]
    private string _statusMessage = "就绪";

    [ObservableProperty]
    private ObservableCollection<string> _rawDataLines = new();

    /// <summary>逐帧解析记录（最近 200 行）：通过 / 拒绝原因 / 丢弃字节。随接收状态一起节流刷新。</summary>
    public ObservableCollection<ParseRecordRow> ParseRecords { get; } = new();

    /// <summary>解析记录因界面来不及刷新而被丢弃的条数（解析器内部有界）。</summary>
    [ObservableProperty] private long _droppedParseRecords;

    /// <summary>断开时从解析器取出、尚未显示的记录；只在 _receiveGate 内访问。</summary>
    private readonly List<ParseRecord> _pendingParseRecords = new();

    [ObservableProperty]
    private bool _showHex;

    /// <summary>“原始报文”显示收到的数据块（true）还是逐帧解析记录（false，默认）。只影响显示。</summary>
    [ObservableProperty]
    private bool _showRawBlocks;

    // ---- 正交度校正 ----

    [ObservableProperty]
    private bool _isOrthogonalityCorrectionEnabled;

    [ObservableProperty]
    private ObservableCollection<OrthogonalityParams> _availableOrthogonalityProfiles = new();

    /// <summary>当前活动的正交度校正配置（第一组三轴）</summary>
    [ObservableProperty]
    private OrthogonalityParams? _activeOrthogonalityProfile;

    /// <summary>第二组三轴的正交度校正配置（仅双三轴传感器使用）</summary>
    [ObservableProperty]
    private OrthogonalityParams? _secondOrthogonalityProfile;

    [ObservableProperty] private string _firstOrthogonalityChannelsText = "";
    [ObservableProperty] private string _secondOrthogonalityChannelsText = "";

    private const int MaxRawDataLines = 200;

    private static readonly string ProtocolConfigDir = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "Protocols");

    public ConnectionViewModel(IConnectionFactory connectionFactory, DataBus dataBus,
        OrthogonalityCorrector orthogonalityCorrector, ICalibrationRepository calibrationRepository)
    {
        _connectionFactory = connectionFactory;
        _dataBus = dataBus;
        _orthogonalityCorrector = orthogonalityCorrector;
        _calibrationRepository = calibrationRepository;
        _dataBus.AcquisitionFaulted += OnAcquisitionFaulted;
        _dataBus.SessionStarted += sessionId =>
        {
            if (_sessionPrepared && _connection != null) _preparedSessionId = sessionId;
        };
        _dataBus.AcquisitionRecoveryCompleted += OnAcquisitionRecoveryCompletedAsync;

        // 监听段列表变化，订阅每个段的 PropertyChanged
        ProtocolSegments.CollectionChanged += (s, e) =>
        {
            if (e.NewItems != null)
                foreach (FrameSegment seg in e.NewItems)
                    seg.PropertyChanged += OnSegmentPropertyChanged;
            if (e.OldItems != null)
                foreach (FrameSegment seg in e.OldItems)
                    seg.PropertyChanged -= OnSegmentPropertyChanged;
        };

        RefreshPorts();
        // 协议配置和正交度配置延迟加载（构造函数只做最小化初始化）
    }

    private bool _isLoaded;
    public async Task EnsureLoadedAsync()
    {
        if (_isLoaded) return;
        _isLoaded = true;
        LoadSavedProtocols();
        await LoadOrthogonalityProfilesAsync();
    }

    [RelayCommand]
    private void RefreshPorts()
    {
        AvailablePorts.Clear();
        foreach (var port in SerialPort.GetPortNames())
        {
            AvailablePorts.Add(port);
        }
        if (AvailablePorts.Count > 0 && !AvailablePorts.Contains(SelectedPort))
        {
            SelectedPort = AvailablePorts[0];
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        await _connectionGate.WaitAsync();
        IsConnecting = true;
        bool stopping = _connection != null || _sessionPrepared;
        try
        {
            // 包含 TCP 自动重连期间，避免把“当前断线”误判成可以创建第二个采集会话。
            if (stopping)
            {
                await DisconnectCoreAsync();
                return;
            }
            var protocol = ProtocolConfig.FromJson(ProtocolConfig.ToJson())
                ?? throw new InvalidOperationException("协议配置无效");
            protocol.Validate();
            var sensorConfig = new SensorConfig
            {
                Type = SensorType.Generic,
                SampleRate = SampleRate,
                ChannelCountOverride = protocol.DerivedChannelCount,
                ChannelNamesOverride = protocol.DerivedChannelNames.ToArray(),
                ChannelUnitsOverride = protocol.DerivedChannelUnits.ToArray(),
                ProtocolType = protocol.Name,
            };
            if (!sensorConfig.ValidateSampleRate())
                throw new ArgumentException("标称采样率必须是有限正数；实际节奏由设备决定");
            var connConfig = new ConnectionConfig
            {
                Type = SelectedConnectionType, PortName = SelectedPort, BaudRate = BaudRate,
                DataBits = DataBits, Parity = Parity, StopBits = StopBits,
                IpAddress = IpAddress, Port = Port,
            };
            var connection = _connectionFactory.Create(connConfig);
            _activeEndpoint = DescribeEndpoint(connConfig);
            lock (_receiveGate)
            {
                _parser = ParserFactory.Create(protocol, _dataBus.Clock);
                _sensorAdapter = SensorAdapterFactory.Create(sensorConfig);
                _activeChannelUnits = sensorConfig.ChannelUnits.ToArray();
                Interlocked.Increment(ref _acquisitionGeneration);
                _connection = connection;
                Volatile.Write(ref _rejectIncomingData, 0);
                Interlocked.Exchange(ref _faultStopRequested, 0);
                _receivedBytes = _parsedCount = _parseErrors = _lastParserRejectedCount = 0;
            }
            ReceivedByteCount = ParsedReadingCount = ParseErrorCount = 0;
            LastError = "";
            _lastReportedError = null;
            ShowHex = protocol.Category == ProtocolCategory.Binary;
            connection.DataReceived += OnDataReceived;
            connection.ErrorOccurred += OnErrorOccurred;
            connection.ConnectionStateChanged += OnConnectionStateChanged;
            StatusMessage = "正在准备采集会话...";
            Serilog.Log.Information("开始采集: {Endpoint}，协议 {Protocol}（{ChannelCount} 通道: {Channels}），标称采样率 {SampleRate} Hz",
                _activeEndpoint, protocol.Name, sensorConfig.ChannelCount, string.Join(", ", sensorConfig.ChannelNames.Zip(sensorConfig.ChannelUnits, (n, u) => $"{n}[{u}]")), SampleRate);
            _sessionPrepared = true;
            await _dataBus.PublishAcquisitionStartingAsync(sensorConfig, connConfig);
            IsAcquiring = true;
            // 图表和保存消费者均在首帧前初始化。
            _dataBus.PublishAcquisitionStarted(sensorConfig);
            _dataBus.PublishConnectionChanged(connection);
            await connection.ConnectAsync();
            IsConnected = connection.IsConnected;
            StatusMessage = "已连接 · 原始数据自动保存";
        }
        catch (Exception ex) when (stopping)
        {
            System.Diagnostics.Trace.TraceWarning($"停止采集没有完成: {ex.Message}");
            try
            {
                // 结束会话时已等过占用，不再重来一遍，用户不用多等一倍时间。
                if (DatabaseErrorText.IsBusy(ex)) throw;
                await DisconnectCoreAsync();
            }
            catch (Exception again)
            {
                // 连接已断开时只剩会话没有保存完；它仍在等待重试，不是连接问题。
                ReportError((_connection == null ? "停止时保存没有完成，数据仍保留，可点“重试写入”: " : "断开连接没有完成，可再次停止: ")
                    + DatabaseErrorText.Describe(again));
                _stopFailed = true;
            }
        }
        catch (Exception ex)
        {
            var message = DatabaseErrorText.Describe(ex);
            try { await DisconnectCoreAsync(); }
            catch (Exception cleanup) { message += $"；结束会话失败: {DatabaseErrorText.Describe(cleanup)}"; }
            ReportError("连接失败: " + message);
        }
        finally { IsConnecting = false; _connectionGate.Release(); }
    }

    public async Task StopAcquisitionAsync()
    {
        await _connectionGate.WaitAsync();
        IsConnecting = true;
        try { await DisconnectCoreAsync(); }
        finally { IsConnecting = false; _connectionGate.Release(); }
    }

    private void OnAcquisitionFaulted(Exception error)
    {
        var failedConnection = _connection;
        long generation = Volatile.Read(ref _acquisitionGeneration);
        if (failedConnection == null && !_sessionPrepared) return;
        // Do not acquire _receiveGate here: a receive callback may currently be
        // publishing to storage. Every next frame checks this gate without UI work.
        Volatile.Write(ref _rejectIncomingData, 1);
        if (Interlocked.Exchange(ref _faultStopRequested, 1) != 0) return;
        ReportError("保存失败，采集已停止接收；已接收数据保留待重试: " + DatabaseErrorText.Describe(error), generation);
        _ = Task.Run(() => StopFaultedAcquisitionAsync(failedConnection, generation));
    }

    private async Task StopFaultedAcquisitionAsync(IDeviceConnection? failedConnection, long generation)
    {
        await _connectionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // A delayed fault task must never stop a newer connection/session.
            if (generation != Volatile.Read(ref _acquisitionGeneration)
                || !ReferenceEquals(failedConnection, _connection)) return;
            await DisconnectCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (generation == Volatile.Read(ref _acquisitionGeneration))
                ReportError("采集已停止，未保存数据仍待重试: " + DatabaseErrorText.Describe(ex), generation);
        }
        finally { _connectionGate.Release(); }
    }

    private async Task OnAcquisitionRecoveryCompletedAsync(string sessionId)
    {
        long generation = Volatile.Read(ref _acquisitionGeneration);
        await _connectionGate.WaitAsync();
        try
        {
            if (generation != Volatile.Read(ref _acquisitionGeneration)
                || !_sessionPrepared || sessionId != _preparedSessionId) return;
            // Recovery releases the session lifecycle gate before awaiting this gate.
            // A fault cleanup may still be waiting to disconnect the transport.
            if (_connection == null) CompleteAcquisitionStop();
            else if (Volatile.Read(ref _rejectIncomingData) != 0) await DisconnectCoreAsync();
        }
        finally { _connectionGate.Release(); }
    }

    /// <summary>本软件已停止采集并断开设备，会话还没有保存完。意外断线时连接仍保留，不属于这种状态。</summary>
    [ObservableProperty]
    private bool _isStoppedUnsaved;

    /// <summary>停止时报告过失败；之后保存完成时撤下那条提示。</summary>
    private bool _stopFailed;

    private void CompleteAcquisitionStop()
    {
        bool notifyStopped = _sessionPrepared;
        _sessionPrepared = false;
        _preparedSessionId = null;
        IsAcquiring = false;
        IsStoppedUnsaved = false;
        if (notifyStopped && (_stopFailed || Volatile.Read(ref _faultStopRequested) != 0))
        {
            _stopFailed = false;
            LastError = "";
            _lastReportedError = null;
        }
        StatusMessage = "已断开 · 会话已保存";
        if (notifyStopped) _dataBus.PublishAcquisitionStopped();
    }

    private async Task DisconnectCoreAsync()
    {
        var connection = _connection;
        if (connection != null)
        {
            // 先停止物理接收并等待其当前回调，最后才结束存储会话。
            await connection.DisconnectAsync();
            long receivedBytes, parsedCount, parseErrors;
            lock (_receiveGate)
            {
                (receivedBytes, parsedCount, parseErrors) = (_receivedBytes, _parsedCount, _parseErrors);
                connection.DataReceived -= OnDataReceived;
                connection.ErrorOccurred -= OnErrorOccurred;
                connection.ConnectionStateChanged -= OnConnectionStateChanged;
                _connection = null;
                // 断开前最后一批解析记录留给下一次界面刷新，不随解析器一起丢掉。
                if (_parser is IParserDiagnostics { Records: { } log }) _pendingParseRecords.AddRange(log.Drain());
                _parser?.Reset();
                _parser = null;
                _sensorAdapter = null;
            }
            OnUi(FlushReceiveStatus);
            _dataBus.PublishConnectionChanged(null);
            await connection.DisposeAsync();
            // 帧数是保存消费者已接纳的条数，不等于已提交到数据库的条数（后者见会话结束日志）。
            Serilog.Log.Information("已断开 {Endpoint}: 收到 {ReceivedBytes} 字节，接纳 {ParsedCount} 帧，解析错误 {ParseErrors} 处",
                _activeEndpoint, receivedBytes, parsedCount, parseErrors);
        }
        IsStoppedUnsaved = _sessionPrepared;
        IsConnected = false;
        if (_sessionPrepared)
        {
            StatusMessage = "正在保存尾批数据...";
            await _dataBus.PublishAcquisitionStoppingAsync();
        }
        CompleteAcquisitionStop();
    }

    private void OnDataReceived(object? sender, byte[] data)
    {
        lock (_receiveGate)
        {
            if (Volatile.Read(ref _rejectIncomingData) != 0 || !ReferenceEquals(sender, _connection) || _parser == null) return;
            _receivedBytes += data.Length;
            _rawDisplayQueue.Enqueue(ShowHex ? BitConverter.ToString(data).Replace("-", " ") : System.Text.Encoding.ASCII.GetString(data));
            while (_rawDisplayQueue.Count > MaxRawDataLines) _rawDisplayQueue.Dequeue();
            try
            {
                _parser.Feed(data, 0, data.Length);
                while (Volatile.Read(ref _rejectIncomingData) == 0 && _parser.TryParse(out var reading))
                {
                    if (reading is null) continue;
                    var raw = _sensorAdapter?.Process(reading) ?? reading;
                    // Count and display only after the storage consumer has accepted ownership.
                    // The fault can close acceptance after TryParse succeeds but before this call.
                    if (!_dataBus.TryPublishAcquisitionReading(raw)) break;
                    _parsedCount++;
                    // 原始值已被独立保存消费者接纳；任何可选改正失败均不能中断保存。
                    var display = raw.DeepClone();
                    if (IsOrthogonalityCorrectionEnabled)
                    {
                        try
                        {
                            if (ActiveOrthogonalityProfile is null)
                                throw new ArgumentException("请选择第一组改正参数");
                            var first = ParseChannelSelection(FirstOrthogonalityChannelsText, raw.ChannelValues.Length);
                            var second = SecondOrthogonalityProfile is null ? null
                                : ParseChannelSelection(SecondOrthogonalityChannelsText, raw.ChannelValues.Length);
                            ValidateCorrectionUnits(first, ActiveOrthogonalityProfile);
                            if (second != null) ValidateCorrectionUnits(second, SecondOrthogonalityProfile!);
                            display = _orthogonalityCorrector.ApplyToReading(
                                ActiveOrthogonalityProfile, SecondOrthogonalityProfile, raw.DeepClone(), first, second);
                        }
                        catch (Exception ex) { ReportError("改正未应用，原始数据已保留: " + ex.Message); }
                    }
                    // 默认采集和改正失败也必须绘图；显示只收到与原始流独立的快照。
                    _dataBus.PublishProcessedReading(display);
                }
                if (_parser is IParserDiagnostics diagnostics)
                {
                    var rejected = diagnostics.RejectedFrameCount - _lastParserRejectedCount;
                    _parseErrors += rejected;
                    _lastParserRejectedCount = diagnostics.RejectedFrameCount;
                    if (rejected > 0 && diagnostics.LastError is { } error) ReportError(error);
                }
            }
            catch (Exception ex)
            {
                _parseErrors++;
                _parser.Reset();
                ReportError("接收解析失败，已重置解析器: " + ex.Message);
            }
            if (Interlocked.Exchange(ref _receiveUiPending, 1) == 0) ScheduleReceiveStatus();
        }
    }

    /// <summary>接收状态（计数、原始报文、解析记录）刷新到界面的最小间隔，与收发日志的节拍相同。</summary>
    private static readonly TimeSpan ReceiveStatusInterval = TimeSpan.FromMilliseconds(100);
    private long _lastReceiveStatusFlush;

    /// <summary>
    /// 任意线程：安排一次接收状态刷新。距上次刷新不足 <see cref="ReceiveStatusInterval"/> 时推迟到满间隔再刷新，
    /// 期间到达的数据块并入同一次。高速设备每块都立即刷新时界面线程每秒要重排上百次（窗口最小化时没有显示节拍合并，代价更高）。
    /// 只影响界面上的计数和列表何时更新，不影响解析、保存和计数本身；断开时另行立即刷新最后一批。
    /// </summary>
    private void ScheduleReceiveStatus()
    {
        var wait = ReceiveStatusInterval - Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReceiveStatusFlush));
        if (wait <= TimeSpan.Zero) OnUi(FlushReceiveStatus);
        else _ = Task.Delay(wait).ContinueWith(_ => OnUi(FlushReceiveStatus), TaskScheduler.Default);
    }

    /// <summary>接收状态刷新到界面的次数（诊断与测试用）。</summary>
    internal int ReceiveStatusFlushCount { get; private set; }

    private void FlushReceiveStatus()
    {
        ReceiveStatusFlushCount++;
        Volatile.Write(ref _lastReceiveStatusFlush, Stopwatch.GetTimestamp());
        lock (_receiveGate)
        {
            while (_rawDisplayQueue.Count > 0) RawDataLines.Add(_rawDisplayQueue.Dequeue());
            while (RawDataLines.Count > MaxRawDataLines) RawDataLines.RemoveAt(0);
            IEnumerable<ParseRecord> records = _pendingParseRecords.ToArray();
            _pendingParseRecords.Clear();
            if (_parser is IParserDiagnostics { Records: { } log })
            {
                records = records.Concat(log.Drain());
                DroppedParseRecords = log.DroppedCount;
            }
            foreach (var record in records)
            {
                if (ParseRecords.Count > 0 && ParseRecords[^1].CanMerge(record))
                    ParseRecords[^1] = ParseRecords[^1].Merge(record);
                else
                    ParseRecords.Add(new ParseRecordRow(record));
            }
            while (ParseRecords.Count > MaxRawDataLines) ParseRecords.RemoveAt(0);
            ReceivedByteCount = _receivedBytes;
            ParsedReadingCount = _parsedCount;
            ParseErrorCount = _parseErrors;
            Interlocked.Exchange(ref _receiveUiPending, 0);
        }
    }

    private static int[] ParseChannelSelection(string text, int count)
    {
        var parts = text.Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts.Any(p => !int.TryParse(p, out _)))
            throw new ArgumentException("请明确填写三个通道索引，例如 0,1,2");
        var indices = parts.Select(int.Parse).ToArray();
        if (indices.Distinct().Count() != 3 || indices.Any(i => i < 0 || i >= count))
            throw new ArgumentException("改正通道索引必须唯一且在当前通道范围内");
        return indices;
    }

    private void ValidateCorrectionUnits(int[] channels, OrthogonalityParams profile)
    {
        var units = channels.Select(i => OrthogonalityParams.CanonicalUnit(
            i < _activeChannelUnits.Length ? _activeChannelUnits[i] : "")).ToArray();
        if (units.Distinct().Count() != 1 || string.IsNullOrEmpty(units[0]))
            throw new ArgumentException("改正的三个通道必须具有相同磁场单位，不能包含温度或其他辅助通道");
        profile.ValidateUnit(units[0]);
    }

    private void OnErrorOccurred(object? sender, string message)
    {
        if (ReferenceEquals(sender, _connection)) ReportError(message);
    }

    /// <summary>日志用的连接描述：串口写端口与参数，TCP 写地址与端口。</summary>
    private static string DescribeEndpoint(ConnectionConfig c) => c.Type == ConnectionType.Tcp
        ? $"TCP {c.IpAddress}:{c.Port}"
        : $"串口 {c.PortName} {c.BaudRate} {c.DataBits}-{c.Parity}-{c.StopBits}";

    private void OnConnectionStateChanged(object? sender, bool connected)
    {
        if (ReferenceEquals(sender, _connection))
        {
            // 首次连上、TCP 重连成功、意外中断和主动断开都会走这里，措辞保持中性。
            Serilog.Log.Information("连接状态: {State} {Endpoint}", connected ? "已连接" : "已断开", _activeEndpoint);
        }
        if (!connected && ReferenceEquals(sender, _connection))
            lock (_receiveGate) _parser?.Reset();
        OnUi(() =>
        {
            if (!ReferenceEquals(sender, _connection)) return;
            IsConnected = connected;
            StatusMessage = connected ? "已连接 · 原始数据自动保存" : "连接中断 · 停止后可结束当前会话";
        });
    }

    private void ReportError(string message, long? faultGeneration = null)
    {
        long generation = faultGeneration ?? Volatile.Read(ref _acquisitionGeneration);
        if (generation != Volatile.Read(ref _acquisitionGeneration)
            || (faultGeneration.HasValue && !_sessionPrepared)) return;
        if (Interlocked.Exchange(ref _lastReportedError, message) == message) return;
        System.Diagnostics.Trace.TraceError(message);
        OnUi(() =>
        {
            if (generation != Volatile.Read(ref _acquisitionGeneration)
                || (faultGeneration.HasValue && !_sessionPrepared)) return;
            LastError = message;
            StatusMessage = message;
        });
    }

    private static void OnUi(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(action);
        else action();
    }

    // ---- 协议配置管理 ----

    [RelayCommand]
    private void SaveProtocol()
    {
        try
        {
            ProtocolConfig.Validate();
            Directory.CreateDirectory(ProtocolConfigDir);

            // 过滤非法文件名字符，防止路径穿越
            var invalidChars = Path.GetInvalidFileNameChars();
            var safeName = new string(
                ProtocolConfig.Name.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray());
            var shortId = ProtocolConfig.Id?.Length >= 8 ? ProtocolConfig.Id[..8] : "00000000";
            var fileName = $"{safeName}_{shortId}.json";
            var filePath = Path.GetFullPath(Path.Combine(ProtocolConfigDir, fileName));

            // 验证路径在目标目录内
            var configDirFull = Path.GetFullPath(ProtocolConfigDir);
            if (!filePath.StartsWith(configDirFull + Path.DirectorySeparatorChar)
                && !filePath.StartsWith(configDirFull + Path.AltDirectorySeparatorChar))
            {
                StatusMessage = "保存失败: 协议名称包含非法字符";
                return;
            }

            File.WriteAllText(filePath, ProtocolConfig.ToJson());
            StatusMessage = $"协议配置已保存: {ProtocolConfig.Name}";
            LoadSavedProtocols();
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存协议配置失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void LoadSelectedProtocol()
    {
        if (SelectedSavedProtocol != null)
        {
            ProtocolConfig = ProtocolConfig.FromJson(SelectedSavedProtocol.ToJson())!;
            SyncSegmentsFromConfig();
            StatusMessage = $"已加载协议: {ProtocolConfig.Name}";
        }
    }

    [RelayCommand]
    private void AddFieldMapping()
    {
        var nextIndex = ProtocolConfig.FieldMappings.Count;
        ProtocolConfig.FieldMappings.Add(new FieldMapping
        {
            Name = $"CH{nextIndex}",
            ChannelIndex = nextIndex,
            ByteOffset = ProtocolConfig.Category == ProtocolCategory.Ascii
                ? nextIndex
                : nextIndex * 8,
            DataType = FieldDataType.Double,
        });
        OnPropertyChanged(nameof(ProtocolConfig));
    }

    [RelayCommand]
    private void RemoveFieldMapping(FieldMapping? field)
    {
        if (field != null)
        {
            ProtocolConfig.FieldMappings.Remove(field);
            int index = 0;
            foreach (var mapping in ProtocolConfig.FieldMappings.OrderBy(f => f.ChannelIndex)) mapping.ChannelIndex = index++;
            OnPropertyChanged(nameof(ProtocolConfig));
        }
    }

    // ---- 帧段操作 ----

    [RelayCommand]
    private void AddSegment(SegmentType type)
    {
        var seg = type switch
        {
            SegmentType.Header => new FrameSegment { Type = type, Name = "帧头", ByteCount = 2, FixedHexValue = "AA55" },
            SegmentType.Tail => new FrameSegment { Type = type, Name = "帧尾", ByteCount = 1, FixedHexValue = "0D" },
            SegmentType.LengthField => new FrameSegment { Type = type, Name = "长度", ByteCount = 1 },
            SegmentType.Checksum => new FrameSegment { Type = type, Name = "校验", ByteCount = 1 },
            SegmentType.Padding => new FrameSegment { Type = type, Name = "填充", ByteCount = 1, FixedHexValue = "00" },
            SegmentType.DataField => new FrameSegment
            {
                Type = type,
                Name = $"CH{ProtocolSegments.Count(s => s.Type == SegmentType.DataField)}",
                ByteCount = 4,
                DataType = FieldDataType.Float,
                ChannelIndex = ProtocolSegments.Count(s => s.Type == SegmentType.DataField),
            },
            _ => new FrameSegment { Type = type, Name = "未知", ByteCount = 1 },
        };

        ProtocolSegments.Add(seg);
        SyncSegmentsToConfig();
    }

    [RelayCommand]
    private void RemoveSegment(FrameSegment? seg)
    {
        if (seg != null)
        {
            ProtocolSegments.Remove(seg);
            int index = 0;
            foreach (var field in ProtocolSegments.Where(s => s.Type == SegmentType.DataField).OrderBy(s => s.ChannelIndex)) field.ChannelIndex = index++;
            SyncSegmentsToConfig();
        }
    }

    [RelayCommand]
    private void MoveSegmentUp(FrameSegment? seg)
    {
        if (seg == null) return;
        int idx = ProtocolSegments.IndexOf(seg);
        if (idx > 0)
        {
            ProtocolSegments.Move(idx, idx - 1);
            SyncSegmentsToConfig();
        }
    }

    [RelayCommand]
    private void MoveSegmentDown(FrameSegment? seg)
    {
        if (seg == null) return;
        int idx = ProtocolSegments.IndexOf(seg);
        if (idx >= 0 && idx < ProtocolSegments.Count - 1)
        {
            ProtocolSegments.Move(idx, idx + 1);
            SyncSegmentsToConfig();
        }
    }

    /// <summary>将 ObservableCollection 同步回 ProtocolConfig.Segments 并重算偏移</summary>
    public void SyncSegmentsToConfig()
    {
        ProtocolConfig.Segments = [.. ProtocolSegments];
        ProtocolConfig.ComputeSegmentOffsets();
        // 同步回来以更新 ComputedOffset
        for (int i = 0; i < ProtocolSegments.Count && i < ProtocolConfig.Segments.Count; i++)
        {
            ProtocolSegments[i].ComputedOffset = ProtocolConfig.Segments[i].ComputedOffset;
        }
        OnPropertyChanged(nameof(ProtocolConfig));
        OnPropertyChanged(nameof(TotalFrameLength));
    }

    /// <summary>总帧长度（供 UI 显示）</summary>
    public int TotalFrameLength => ProtocolSegments.Sum(s => s.ByteCount);

    /// <summary>从 ProtocolConfig.Segments 同步到 ObservableCollection</summary>
    private void SyncSegmentsFromConfig()
    {
        ProtocolSegments.Clear();
        foreach (var seg in ProtocolConfig.Segments)
        {
            ProtocolSegments.Add(seg);
        }
        OnPropertyChanged(nameof(TotalFrameLength));
    }

    private void OnSegmentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FrameSegment.ByteCount))
        {
            SyncSegmentsToConfig();
        }
    }

    // ---- 解析测试：不连接设备，用当前协议解析样例数据 ----

    [ObservableProperty] private string _parseTestInput = "";
    [ObservableProperty] private ParseTestInputKind _parseTestKind = ParseTestInputKind.Hex;
    [ObservableProperty] private ParseTestResult? _parseTestResult;
    [ObservableProperty] private string _parseTestMessage = "粘贴一段设备输出，用当前协议试解析。不连接设备，也不写入任何会话。";
    [ObservableProperty] private bool _parseTestIsError;
    [ObservableProperty] private IReadOnlyList<ParseTestRow> _parseTestRows = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasParseTestRecords))]
    private IReadOnlyList<ParseRecordRow> _parseTestRecords = [];

    public bool HasParseTestRecords => ParseTestRecords.Count > 0;

    public ParseTestInputKind[] ParseTestKinds { get; } = Enum.GetValues<ParseTestInputKind>();

    [RelayCommand]
    private void RunParseTest()
    {
        try
        {
            var bytes = ProtocolParseTester.ReadInput(ParseTestInput, ParseTestKind);
            if (bytes.Length == 0) { ShowParseTest(null, "请先粘贴要测试的数据。", true); return; }
            SyncSegmentsToConfig();
            var result = ProtocolParseTester.Run(ProtocolConfig, bytes);
            var names = result.ChannelNames;
            var units = result.ChannelUnits;
            ParseTestRows = result.Frames.Select(f => new ParseTestRow(f.Index, string.Join("    ",
                f.Values.Select((v, i) => $"{names.ElementAtOrDefault(i) ?? $"CH{i}"} = {v:G9}{(string.IsNullOrEmpty(units.ElementAtOrDefault(i)) ? "" : " " + units[i])}")))).ToArray();
            var summary = result.Frames.Count == 0
                ? "没有解出完整的帧。检查帧头、长度、校验和数据类型是否与设备一致。"
                : result.RejectedCount > 0
                    ? $"解出 {result.Frames.Count} 帧；另有 {result.RejectedCount} 处数据被拒绝并重新同步，原因见下方。"
                    : $"解出 {result.Frames.Count} 帧，没有被拒绝的数据。";
            ShowParseTest(result, summary, result.Frames.Count == 0);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        {
            ShowParseTest(null, "无法测试：" + ex.Message, true);
        }
    }

    private void ShowParseTest(ParseTestResult? result, string message, bool error)
    {
        ParseTestResult = result;
        ParseTestRecords = result?.Records.Select(r => new ParseRecordRow(r)).ToArray() ?? [];
        if (result == null) ParseTestRows = [];
        ParseTestMessage = message;
        ParseTestIsError = error;
    }

    /// <summary>把最近收到的原始数据块填入测试框，按当前显示格式（HEX / 文本）。</summary>
    [RelayCommand]
    private void FillParseTestFromRecent()
    {
        if (RawDataLines.Count == 0) { ShowParseTest(null, "还没有收到数据。连接设备后，原始数据块会出现在采集页的「原始报文」中。", true); return; }
        ParseTestKind = ShowHex ? ParseTestInputKind.Hex : ParseTestInputKind.Text;
        var recent = RawDataLines.Skip(Math.Max(0, RawDataLines.Count - 40));
        ParseTestInput = ShowHex ? string.Join(" ", recent) : string.Concat(recent);
        RunParseTest();
    }

    [RelayCommand]
    private void ClearRawData()
    {
        RawDataLines.Clear();
        ParseRecords.Clear();
    }

    [RelayCommand]
    private void ExportProtocol()
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出协议配置",
                Filter = "JSON 文件 (*.json)|*.json",
                FileName = $"{ProtocolConfig.Name}.json",
            };

            if (dialog.ShowDialog() == true)
            {
                File.WriteAllText(dialog.FileName, ProtocolConfig.ToJson());
                StatusMessage = $"协议已导出: {dialog.FileName}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ImportProtocol()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入协议配置",
                Filter = "JSON 文件 (*.json)|*.json",
            };

            if (dialog.ShowDialog() == true)
            {
                var json = File.ReadAllText(dialog.FileName);
                if (json.Length > 1_000_000)
                {
                    StatusMessage = "导入失败: 文件过大";
                    return;
                }

                var config = ProtocolConfig.FromJson(json);
                if (config != null)
                {
                    ProtocolConfig = config;
                    SyncSegmentsFromConfig();
                    StatusMessage = $"已导入协议: {config.Name}";
                }
                else
                {
                    StatusMessage = "导入失败: 无效的协议配置文件";
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"导入失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task LoadOrthogonalityProfilesAsync()
    {
        try
        {
            var profiles = await _calibrationRepository.GetOrthogonalityProfilesAsync();
            AvailableOrthogonalityProfiles.Clear();
            foreach (var profile in profiles)
            {
                AvailableOrthogonalityProfiles.Add(profile);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载正交度配置失败: {DatabaseErrorText.Describe(ex)}";
        }
    }

    private void LoadSavedProtocols()
    {
        SavedProtocols.Clear();

        // 添加内置预设
        SavedProtocols.Add(ProtocolConfig.CreateDefaultAsciiTriaxial());
        SavedProtocols.Add(ProtocolConfig.CreateDefaultAsciiDualTriaxial());
        SavedProtocols.Add(ProtocolConfig.CreateDefaultBinaryTriaxial());
        SavedProtocols.Add(ProtocolConfig.CreateDefaultBinaryTriaxialSegments());
        SavedProtocols.Add(ProtocolConfig.CreateCct5Gradiometer());
        SavedProtocols.Add(ProtocolConfig.CreateZdzC08());
        SavedProtocols.Add(ProtocolConfig.CreateZdzC08MagneticOnly());
        SavedProtocols.Add(ProtocolConfig.CreateCtmbs3X2000());

        // 从文件加载
        if (Directory.Exists(ProtocolConfigDir))
        {
            foreach (var file in Directory.GetFiles(ProtocolConfigDir, "*.json"))
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var config = ProtocolConfig.FromJson(json);
                    if (config != null)
                        SavedProtocols.Add(config);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"跳过损坏的协议配置文件 {file}: {ex.Message}");
                }
            }
        }
    }
}

/// <summary>解析测试的一帧显示行。</summary>
public sealed record ParseTestRow(int Index, string Text);

/// <summary>“原始报文”中的一条解析记录：时间、字节数、开头字节和结论。连续通过的帧合并为一行。</summary>
public sealed record ParseRecordRow(ParseRecord Record)
{
    public string TimeText => Record.FrameCount > 1 || Record.LastTime - Record.FirstTime > TimeSpan.FromMilliseconds(500)
        ? $"{Record.FirstTime:HH:mm:ss.fff} – {Record.LastTime:HH:mm:ss.fff}"
        : Record.FirstTime.ToString("HH:mm:ss.fff");

    public string SizeText => Record.Outcome == ParseOutcome.Accepted && Record.FrameCount > 1
        ? $"{Record.FrameCount:N0} 帧 · {Record.ByteCount:N0} B"
        : $"{Record.ByteCount:N0} B";

    public string StatusText => Record.Outcome switch
    {
        ParseOutcome.Accepted => Record.FrameCount > 1 ? $"✓ 连续 {Record.FrameCount:N0} 帧通过 · {Record.Detail}" : $"✓ 通过 · {Record.Detail}",
        ParseOutcome.Rejected => $"✗ {Record.Detail}，已重新同步",
        _ => $"⚠ {Record.Detail} {Record.ByteCount:N0} 字节",
    };

    /// <summary>ok / err / warn，供界面着色。</summary>
    public string Level => Record.Outcome switch { ParseOutcome.Accepted => "ok", ParseOutcome.Rejected => "err", _ => "warn" };

    /// <summary>同一结论、同一说明的相邻记录合并（跨越两次刷新的连续通过帧或连续丢弃）。</summary>
    public bool CanMerge(ParseRecord next) => Record.Outcome != ParseOutcome.Rejected
        && next.Outcome == Record.Outcome && next.Detail == Record.Detail;

    public ParseRecordRow Merge(ParseRecord next) => new(Record with
    {
        LastTime = next.LastTime,
        FrameCount = Record.FrameCount + next.FrameCount,
        ByteCount = Record.ByteCount + next.ByteCount,
    });
}
