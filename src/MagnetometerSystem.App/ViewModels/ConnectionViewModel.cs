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
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Infrastructure.Recording;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>
/// 连接配置 ViewModel
/// </summary>
public partial class ConnectionViewModel : ObservableObject
{
    private readonly IConnectionFactory _connectionFactory;
    private readonly AcquisitionEngine _engine;
    private readonly ICalibrationRepository _calibrationRepository;
    private int _receiveUiPending;
    private string? _lastDiagnostic;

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

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfigureRaw))] private bool _isConnecting;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfigureRaw))] private bool _isAcquiring;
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

    private readonly CorrectionChannelSelection _channels = new();
    public string FirstOrthogonalityChannelsText
    {
        get => _channels.First;
        set { _channels.First = value; OnPropertyChanged(); UpdateDisplay(); }
    }
    public string SecondOrthogonalityChannelsText
    {
        get => _channels.Second;
        set { _channels.Second = value; OnPropertyChanged(); UpdateDisplay(); }
    }

    private const int MaxRawDataLines = 200;

    private static readonly string ProtocolConfigDir = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "Protocols");

    public ConnectionViewModel(IConnectionFactory connectionFactory, AcquisitionEngine engine,
        ICalibrationRepository calibrationRepository, RawRecordingCatalog? rawCatalog = null, IDialogService? dialogs = null)
    {
        _rawCatalog = rawCatalog;
        _rawDialogs = dialogs ?? new WpfDialogService();
        _connectionFactory = connectionFactory;
        _engine = engine;
        _calibrationRepository = calibrationRepository;
        _engine.StateChanged += () => OnUi(ShowState);
        _engine.DiagnosticsChanged += () =>
        {
            if (Interlocked.Exchange(ref _receiveUiPending, 1) == 0) ScheduleReceiveStatus();
        };
        if (_engine.IsActive) ShowState();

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

    // 链路事件只使用整组状态更新后的结果，避免断开和重试时观察到中间值。
    private LinkState _captureState;
    internal LinkState CaptureState
    {
        get => _captureState;
        private set => SetProperty(ref _captureState, value);
    }

    [ObservableProperty] private bool _isStoppedUnsaved;
    [ObservableProperty] private string? _unacceptedNotice;
    private string? _startError;

    partial void OnShowHexChanged(bool value) => UpdateDisplay();
    partial void OnIsOrthogonalityCorrectionEnabledChanged(bool value) => UpdateDisplay();
    [RelayCommand]
    private void ClearSecondProfile() => SecondOrthogonalityProfile = null;

    public IEnumerable<OrthogonalityParams> IndependentProfiles => AvailableOrthogonalityProfiles.Where(p => p.Joint == null);
    public bool CanSelectSecondProfile => ActiveOrthogonalityProfile?.Joint == null;

    partial void OnActiveOrthogonalityProfileChanged(OrthogonalityParams? value)
    {
        if (_channels.Reloading) return;
        if (value?.Joint != null) SecondOrthogonalityProfile = null;
        OnPropertyChanged(nameof(CanSelectSecondProfile));
        UpdateDisplay();
    }

    partial void OnSecondOrthogonalityProfileChanged(OrthogonalityParams? value) => UpdateDisplay();
    private AcquisitionChannelLayout? _correctionLayout;
    private bool _initialLayout = true;

    partial void OnProtocolConfigChanged(ProtocolConfig value) => RefreshCorrectionLayout();

    // 通道表和帧段编辑会原地修改协议对象，不触发协议属性的 setter。
    internal void RefreshCorrectionLayout()
    {
        if (ActiveOrthogonalityProfile != null || _correctionLayout != null) UpdateDisplay();
        _initialLayout = false;
    }

    private void UpdateDisplay()
    {
        if (_channels.Reloading) return;
        var first = ActiveOrthogonalityProfile;
        var second = SecondOrthogonalityProfile;
        if (first != null || _correctionLayout != null || _channels.HasManualInput)
        {
            // 编辑器允许原地修改通道。连接前按实际布局重核，两组索引一起发布。
            var layout = new AcquisitionChannelLayout(ProtocolConfig);
            var changed = _correctionLayout != null && !layout.Matches(_correctionLayout);
            // 兼容旧单探头初始化时先填写显式索引再装入首个协议。首次连接后不再跨布局保留。
            var initialSingle = changed && _initialLayout && first is { Joint: null, Probe: null } && second == null
                && ProtocolConfig.DerivedChannelUnits.Count(u => OrthogonalityParams.CanonicalUnit(u).Length > 0) == 3;
            _correctionLayout = layout;
            var previous = (_channels.First, _channels.Second);
            _channels.Refresh(layout.SuggestCorrection(first, second), first, second, changed && !initialSingle);
            if (previous.First != _channels.First) OnPropertyChanged(nameof(FirstOrthogonalityChannelsText));
            if (previous.Second != _channels.Second) OnPropertyChanged(nameof(SecondOrthogonalityChannelsText));
        }

        _engine.SetDisplay(new(ShowHex, IsOrthogonalityCorrectionEnabled, first, second,
            FirstOrthogonalityChannelsText, SecondOrthogonalityChannelsText, _correctionLayout));
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        IsConnecting = true;
        bool stopping = _engine.IsActive;
        try
        {
            if (stopping)
            {
                await _engine.StopAsync();
                return;
            }
            int version = _stopVersion;
            var raw = await PrepareRawAsync(version);
            if (version != _stopVersion || (_rawCatalog != null && raw == null)) return;
            var config = new ConnectionConfig
            {
                Type = SelectedConnectionType, PortName = SelectedPort, BaudRate = BaudRate,
                DataBits = DataBits, Parity = Parity, StopBits = StopBits, IpAddress = IpAddress, Port = Port
            };
            ReceivedByteCount = ParsedReadingCount = ParseErrorCount = DroppedParseRecords = 0;
            LastError = "";
            UnacceptedNotice = _startError = null;
            _lastDiagnostic = null;
            ShowHex = ProtocolConfig.Category == ProtocolCategory.Binary;
            UpdateDisplay();
            _initialLayout = false;
            StatusMessage = "正在准备采集会话...";
            Serilog.Log.Information("开始采集: {Endpoint}，协议 {Protocol}，标称采样率 {SampleRate} Hz",
                DescribeEndpoint(config), ProtocolConfig.Name, SampleRate);
            await _engine.StartAsync(_connectionFactory, config, ProtocolConfig, SampleRate, raw);
            ShowState();
        }
        catch (Exception ex) when (stopping)
        {
            ShowStopError(ex);
        }
        catch (Exception ex)
        {
            _startError = RawFailure ?? "连接失败: " + DatabaseErrorText.Describe(ex);
            ReportError(_startError);
        }
        finally { IsConnecting = false; }
    }

    private void ShowStopError(Exception error)
    {
        if (!_engine.IsStoppedUnsaved)
        {
            ReportError("断开连接没有完成，可再次停止: " + DatabaseErrorText.Describe(error));
            return;
        }
        var save = _engine.SaveState;
        ReportError("停止时保存没有完成，数据仍保留，可点“重试写入”: "
            + (save.WriteError ?? DatabaseErrorText.Describe(save.Failure ?? error)) + UnacceptedNotice);
    }

    public async Task StopAcquisitionAsync()
    {
        // 退出或更新可能发生在异步磁盘检查期间。先作废本次连接请求，禁止检查完成后再打开设备。
        _stopVersion++;
        IsConnecting = true;
        try
        {
            await _engine.StopAsync();
            ShowRecordingState();
        }
        finally { IsConnecting = false; }
    }

    private string? ReceiveFailure(AcquisitionFault? fault) => fault?.Source switch
    {
        AcquisitionFaultSource.Recording => RecordingFailure(fault),
        AcquisitionFaultSource.Processing =>
            $"接收处理失败，已停止接收。第 {fault.Segment} 段，第 {fault.BlockSequence} 块。{fault.Reason}",
        AcquisitionFaultSource.ReceiveBacklog =>
            $"{fault.Reason}，第 {fault.BlockSequence} 块起未入队，已停止接收。",
        _ => null
    };

    private void ShowState()
    {
        var receiveFault = _engine.ReceiveFault;
        var receiveError = ReceiveFailure(receiveFault);
        bool wasAcquiring = IsAcquiring;
        // 后台可在本次刷新期间完成断开或收尾，以更晚读到的结束状态为准。
        var connected = _engine.IsConnected;
        var disconnecting = _engine.IsDisconnecting;
        var stoppedUnsaved = _engine.IsStoppedUnsaved;
        IsAcquiring = _engine.IsActive;
        IsStoppedUnsaved = IsAcquiring && stoppedUnsaved;
        IsConnected = IsAcquiring && !IsStoppedUnsaved && connected;
        CaptureState = !IsAcquiring ? LinkState.Idle
            : IsStoppedUnsaved ? LinkState.StoppedUnsaved
            : IsConnected ? LinkState.Acquiring
            : disconnecting ? LinkState.Stopping : LinkState.Interrupted;
        var missing = _engine.UnacceptedBytes;
        // 原始报文写入故障已有分项提示，其他停收原因也要说明未接纳字节的去向。
        bool recordingFailed = receiveFault?.Source == AcquisitionFaultSource.Recording;
        UnacceptedNotice = missing > 0 && (!recordingFailed || _engine.DatabaseFault != null)
            ? DescribeUnaccepted(missing, _engine.ReceivedBytes, _engine.RawProgress) : null;
        if (!recordingFailed && receiveError != null) receiveError += UnacceptedNotice;
        ShowRecordingState();
        if (!IsAcquiring || IsStoppedUnsaved) FlushReceiveStatus();
        if (!IsAcquiring)
        {
            if (wasAcquiring)
            {
                var saved = _engine.SaveState;
                Serilog.Log.Information("已断开: 收到 {ReceivedBytes} 字节，接纳 {Accepted} 条，已提交 {Saved} 条，解析错误 {Errors} 处",
                    ReceivedByteCount, saved.Accepted, saved.Saved, ParseErrorCount);
            }
            LastError = _startError ?? receiveError ?? _engine.LastDiagnostic ?? "";
            StatusMessage = _startError ?? receiveError ?? (UnacceptedNotice == null
                ? "已断开 · 会话已保存" : "已断开 · 已接纳的读数已保存。" + UnacceptedNotice);
        }
        else if (_engine.StopError is { } stop)
            ShowStopError(stop);
        else if (_engine.SaveState.Failure is { } fault)
            ReportError("保存失败，采集已停止接收，已接纳的读数保留待重试: " + DatabaseErrorText.Describe(fault) + UnacceptedNotice);
        else if (receiveError != null) ReportError(receiveError);
        else StatusMessage = IsStoppedUnsaved || disconnecting ? "正在保存尾批数据..." :
            IsConnected ? "已连接 · 原始数据自动保存" : "连接中断 · 停止后可结束当前会话";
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
        Interlocked.Exchange(ref _receiveUiPending, 0);
        var snapshot = _engine.DrainDiagnostics();
        foreach (var block in snapshot.Blocks) RawDataLines.Add(block);
        while (RawDataLines.Count > MaxRawDataLines) RawDataLines.RemoveAt(0);
        foreach (var record in snapshot.Records)
        {
            if (ParseRecords.Count > 0 && ParseRecords[^1].CanMerge(record))
                ParseRecords[^1] = ParseRecords[^1].Merge(record);
            else ParseRecords.Add(new ParseRecordRow(record));
        }
        while (ParseRecords.Count > MaxRawDataLines) ParseRecords.RemoveAt(0);
        DroppedParseRecords = snapshot.Dropped;
        ReceivedByteCount = _engine.ReceivedBytes;
        RefreshRawProgress();
        ParsedReadingCount = _engine.SaveState.Accepted;
        ParseErrorCount = _engine.ParseErrors;
        if (_engine.LastDiagnostic is { } message && _lastDiagnostic != message)
        {
            _lastDiagnostic = message;
            if (_engine.IsActive && _engine.ReceiveFault == null && _engine.StopError == null && _engine.SaveState.Failure == null) ReportError(message);
        }
    }

    /// <summary>日志用的连接描述：串口写端口与参数，TCP 写地址与端口。</summary>
    private static string DescribeEndpoint(ConnectionConfig c) => c.Type == ConnectionType.Tcp
        ? $"TCP {c.IpAddress}:{c.Port}"
        : $"串口 {c.PortName} {c.BaudRate} {c.DataBits}-{c.Parity}-{c.StopBits}";

    private void ReportError(string message)
    {
        LastError = message;
        StatusMessage = message;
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
        RefreshCorrectionLayout();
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
            RefreshCorrectionLayout();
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
        RefreshCorrectionLayout();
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
            _channels.ReloadProfiles(profiles, ActiveOrthogonalityProfile, SecondOrthogonalityProfile,
                (available, first, second) =>
                {
                    AvailableOrthogonalityProfiles = available;
                    OnPropertyChanged(nameof(IndependentProfiles));
                    ActiveOrthogonalityProfile = first;
                    SecondOrthogonalityProfile = second;
                });
            OnPropertyChanged(nameof(CanSelectSecondProfile));
            UpdateDisplay();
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
    public bool CanMerge(ParseRecord next) => Record.CanMerge(next);

    public ParseRecordRow Merge(ParseRecord next) => new(Record.Merge(next));
}
