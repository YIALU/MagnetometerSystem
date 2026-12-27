using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Helpers;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>
/// 参数运行时绑定 —— 保存当前输入值，供 UI 双向绑定
/// </summary>
public partial class CommandParameterBinding : ObservableObject
{
    public CommandParameter Definition { get; }

    [ObservableProperty]
    private string _value = "";

    /// <summary>枚举可选项（有值时 UI 出下拉框，否则出文本框）</summary>
    public IReadOnlyList<string> Choices { get; }

    /// <summary>是否以下拉方式呈现</summary>
    public bool IsChoice => Choices.Count > 0;

    /// <summary>是否以文本框呈现（XAML 里没有 bool 取反，直接给一个反向属性）</summary>
    public bool IsFreeText => !IsChoice;

    public CommandParameterBinding(CommandParameter def)
    {
        Definition = def;

        // 二进制枚举优先；退化到 ASCII 模板用的 EnumOptions
        Choices = def.EnumMap.Count > 0
            ? [.. def.EnumMap.Select(c => c.Label)]
            : (def.Type == CommandParameterType.Enum ? [.. def.EnumOptions] : Array.Empty<string>());

        // 默认值不在候选里时回落到首项，避免下拉空白且发出去的是空值
        Value = IsChoice && !Choices.Contains(def.DefaultValue)
            ? Choices[0]
            : def.DefaultValue;
    }
}

/// <summary>收发记录的方向：发送、接收，或没有字节的说明（超时、发送失败等）。</summary>
public enum TrafficKind { Tx, Rx, Note }

/// <summary>
/// 收发记录的一行。Result 只写有证据的结论：“已写出”只表示本机写出完成，
/// “应答匹配 / ACK / ERR”来自收到的字节，超时表示执行结果未知。Level：ok / warn / err / 空。
/// </summary>
public sealed record TrafficEntry(DateTime Time, TrafficKind Kind, int ByteCount, string Content, string Result, string Level, string? Command)
{
    public string TimeText => Time.ToString("HH:mm:ss.fff");
    public string KindText => Kind switch { TrafficKind.Tx => "发送", TrafficKind.Rx => "接收", _ => "说明" };
    public string SizeText => ByteCount > 0 ? $"{ByteCount} B" : "";
    public override string ToString() =>
        $"{TimeText}\t{KindText}\t{Content}\t{Result}{(Command is null ? "" : "\t" + Command)}";
}

/// <summary>
/// 设备命令 ViewModel — 支持命令目录、命令组、参数化命令，
/// 保留底部"自由发送"区兼容手动输入。
/// </summary>
public partial class DeviceCommandViewModel : ObservableObject, IDisposable
{
    private readonly DataBus _dataBus;
    private readonly IAppConfigService _configService;
    private readonly IDialogService _dialogs;
    private IDeviceConnection? _connection;
    private volatile bool _disposed;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _responseGate = new();
    private CancellationTokenSource? _responseCts;
    private IDeviceConnection? _pendingConnection;
    private byte[]? _expectedResponse;
    private bool _pendingCtmbs;
    private Ctmbs3X2000Parser? _pendingRealtimeParser;
    private readonly List<byte> _responseBuffer = [];
    private long _responseVersion;
    private long _attempt;          // 最近一次发送尝试的编号
    private long _shownAttempt;     // 界面上的写出结果、字节数和应答属于哪次尝试
    private long _responseAttempt;  // 正在等待（或刚结束等待）应答的是哪次尝试
    private readonly List<UnansweredCommand> _unanswered = [];
    private readonly List<byte> _lateBuffer = []; // 收到但还没有算给任何命令的数据；跨过发送和超时保留，归属不取决于怎样分包
    private long _connectionVersion;
    private long _pendingSentTicks;
    private string? _pendingCommandName;
    private const int MaxTrafficEntries = 500;
    private const int MaxRxContentChars = 240;
    private const string CatalogKey = "device.commandCatalog";

    // ---- 目录 / 组 / 命令 ----
    // Groups = 协议自带的内置组（随协议切换）+ 用户目录组。
    // 两者必须分开持有：SaveCatalogAsync 只能写回 _userGroups，
    // 否则内置组会被烙进用户目录，每次加载协议时重复叠加。
    public ObservableCollection<CommandGroup> Groups { get; } = new();

    /// <summary>用户自定义命令组（持久化到配置）</summary>
    private readonly List<CommandGroup> _userGroups = [];

    /// <summary>当前协议自带的内置命令组（不持久化）</summary>
    private List<CommandGroup> _protocolGroups = [];

    [ObservableProperty]
    private CommandGroup? _selectedGroup;

    public ObservableCollection<DeviceCommand> CurrentCommands { get; } = new();

    [ObservableProperty]
    private DeviceCommand? _selectedCommand;

    public ObservableCollection<CommandParameterBinding> CurrentParameters { get; } = new();

    [ObservableProperty]
    private string _previewText = "";

    // ---- 自由发送 ----
    [ObservableProperty]
    private string _freeCommandText = "";

    [ObservableProperty]
    private bool _freeIsHexMode;

    [ObservableProperty]
    private bool _freeAppendNewline = true;

    [ObservableProperty]
    private string _freeLineEnding = "CRLF";

    public string[] FreeLineEndings { get; } = ["CRLF", "LF", "CR", "None"];

    partial void OnFreeLineEndingChanged(string value) => FreeAppendNewline = value != "None";
    partial void OnFreeAppendNewlineChanged(bool value)
    {
        if (!value) FreeLineEnding = "None";
        else if (FreeLineEnding == "None") FreeLineEnding = "CRLF";
    }
    partial void OnFreeIsHexModeChanged(bool value) => FreeLineEnding = value ? "None" : "CRLF";

    [ObservableProperty]
    private bool _showFreeSend;

    // ---- 日志 / 状态 ----
    /// <summary>收发记录（最近 500 条），按 100 ms 节拍从缓冲并入。</summary>
    public BatchObservableCollection<TrafficEntry> TrafficEntries { get; } = new();

    /// <summary>界面来不及刷新、在缓冲中被挤掉的记录数（高速连续数据时可能出现）。</summary>
    [ObservableProperty]
    private long _droppedTrafficEntries;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private string _writeStatus = "尚未发送";
    [ObservableProperty] private string _responseStatus = "尚未等待响应";
    [ObservableProperty] private int _lastSendByteCount;
    [ObservableProperty] private int _responseTimeoutMs = 3000;

    /// <summary>
    /// 暂停滚动：界面列表保持不变，新记录只进后台的最近 500 条；取消暂停时一次刷新到最新并跟到底部。
    /// </summary>
    [ObservableProperty]
    private bool _pauseAutoScroll;

    /// <summary>暂停期间新收到的记录数（含缓冲中被挤掉的），取消暂停或清空时归零。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PausedNewEntriesText))]
    private long _pausedNewEntryCount;

    public string PausedNewEntriesText => $"暂停期间新收到 {PausedNewEntryCount} 条";

    partial void OnPauseAutoScrollChanged(bool value)
    {
        PausedNewEntryCount = 0;
        if (value) return;
        // 取消暂停：一次整体替换到最新，并通知视图跟到底部（没有新记录时也跟到底部）。
        FlushLogBuffer();
        _trafficDisplayStale = true;
        if (!_hasTrafficViews || _visibleTrafficViews.Count > 0) ShowTrafficLog();
    }

    // ---- 日志缓冲（高吞吐下按 100ms 节拍批量 flush，避免每帧都触发 UI 重绘）----
    private readonly Queue<TrafficEntry> _logBuffer = new();
    private readonly object _logBufferLock = new();
    private readonly DispatcherTimer _logFlushTimer;

    public DeviceCommandViewModel(DataBus dataBus, IAppConfigService configService, IDialogService? dialogs = null)
    {
        _dialogs = dialogs ?? new WpfDialogService();
        _dataBus = dataBus;
        _configService = configService;
        _connection = dataBus.CurrentConnection;
        IsConnected = _connection?.IsConnected == true;
        if (_connection != null)
        {
            _connection.DataReceived += OnDataReceived;
            _connection.ConnectionStateChanged += OnConnectionStateChanged;
        }

        _dataBus.ConnectionChanged += OnConnectionChanged;

        _logFlushTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _logFlushTimer.Tick += (_, _) => FlushLogBuffer();
        _logFlushTimer.Start();
        // 命令目录在数据库初始化（含迁移）完成后由 MainViewModel 触发读取，见 EnsureCatalogLoadedAsync。
    }

    /// <summary>
    /// 已保存的命令目录是否已读入（或确认从未保存过）。整份保存会覆盖数据库里的目录，
    /// 因此在此之前不允许新增、导入、导出和保存。
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddGroupCommand), nameof(ImportCatalogCommand), nameof(ExportCatalogCommand))]
    private bool _isCatalogLoaded;

    /// <summary>正在保存导入的目录：完成后会整份替换，期间不能编辑，否则刚做的修改会丢失。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddGroupCommand), nameof(ImportCatalogCommand), nameof(ExportCatalogCommand))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectedGroup))]
    private bool _isImportingCatalog;

    private bool CanChangeCatalog => IsCatalogLoaded && !IsImportingCatalog;

    /// <summary>读取失败、与另一个窗口的修改合并或没有保存时的说明；读取成功、正常保存后为 null。</summary>
    [ObservableProperty]
    private string? _catalogNotice;

    private Task? _catalogLoad;

    /// <summary>上次读到或写入的目录原文（没有保存过时为 null）：保存前据此发现另一个窗口的修改。</summary>
    private string? _savedCatalogJson;

    /// <summary>与 <see cref="_savedCatalogJson"/> 对应的各组内容：据此知道本窗口改了哪些组。</summary>
    private List<string> _savedGroups = [];

    private readonly SemaphoreSlim _catalogSaveGate = new(1, 1);

    /// <summary>
    /// 读取已保存的命令目录，须在数据库初始化（含迁移）完成后调用。
    /// 没有保存过时使用默认目录；读取失败时保留数据库原内容，可再次调用重试。只在界面线程调用。
    /// </summary>
    [RelayCommand]
    public Task EnsureCatalogLoadedAsync() =>
        IsCatalogLoaded ? Task.CompletedTask : _catalogLoad is { IsCompleted: false } running ? running : _catalogLoad = LoadCatalogAsync();

    private async Task LoadCatalogAsync()
    {
        CommandCatalog catalog;
        string? raw;
        try
        {
            raw = await _configService.GetRawAsync(CatalogKey);
            var saved = raw is null ? null : JsonSerializer.Deserialize<CommandCatalog>(raw);
            catalog = saved is null ? CommandCatalog.CreateDefault() : RequireComplete(saved);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "读取命令目录失败，暂停保存命令目录");
            CatalogNotice = $"自定义命令读取失败，暂时不能新增或导入，以免覆盖已保存的命令。（{DatabaseErrorText.Describe(ex)}）";
            return;
        }

        ReplaceUserGroups(catalog);
        (_savedCatalogJson, _savedGroups) = (raw, SerializeGroups(catalog.Groups));
        CatalogNotice = null;
        IsCatalogLoaded = true;
    }

    /// <summary>
    /// 读取数据库中的目录时核对：没有组列表，或组没有命令列表的目录不能使用。单条命令不完整或不合法不影响读取，
    /// 只在发送时拦住那一条（见 <see cref="CommandDefinition"/>）。
    /// </summary>
    private static CommandCatalog RequireComplete(CommandCatalog? catalog)
    {
        var complete = catalog?.Groups?.All(g => g?.Commands is not null) == true;
        return complete ? catalog! : throw new InvalidDataException("命令目录内容不完整");
    }

    /// <summary>
    /// 核对要导入的文件并建好候选目录。根属性 Groups 或组的 Commands 缺失说明它不是命令目录（例如误选了协议配置），
    /// 与显式的空目录不同；组、命令、参数和枚举项有任何不完整或无法识别的内容都不接受。
    /// </summary>
    private static List<CommandGroup> ParseImport(string json)
    {
        using (var document = JsonDocument.Parse(json))
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty(nameof(CommandCatalog.Groups), out var groups) || groups.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("文件中没有命令组列表（Groups），它不是命令目录");
            var index = 0;
            foreach (var group in groups.EnumerateArray())
            {
                index++;
                if (group.ValueKind != JsonValueKind.Object
                    || !group.TryGetProperty(nameof(CommandGroup.Commands), out var commands) || commands.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"第 {index} 个命令组没有命令列表（Commands）");
            }
        }

        var candidate = JsonSerializer.Deserialize<CommandCatalog>(json)!.Groups;
        for (int i = 0; i < candidate.Count; i++)
        {
            var group = candidate[i];
            if (group.Id is null || group.Name is null) throw new InvalidDataException($"第 {i + 1} 个命令组的名称或 Id 为空（null）");
            foreach (var command in group.Commands)
                if (CommandDefinition.FindProblem(command, complete: true) is { } problem)
                    throw new InvalidDataException($"命令组“{group.Name}”中，{problem}");
        }
        return candidate;
    }

    private void ReplaceUserGroups(CommandCatalog catalog)
    {
        _userGroups.Clear();
        foreach (var g in catalog.Groups)
        {
            g.IsBuiltIn = false; // 用户目录里的组一律可编辑，防止读入陈旧标志
            _userGroups.Add(g);
        }
        RebuildGroups();
    }

    /// <summary>
    /// 把内置组与用户组合并进 Groups（内置在前），并尽量保住当前选中项。
    /// </summary>
    private void RebuildGroups()
    {
        var previouslySelected = SelectedGroup;

        Groups.Clear();
        foreach (var g in _protocolGroups) Groups.Add(g);
        foreach (var g in _userGroups) Groups.Add(g);

        SelectedGroup = previouslySelected != null && Groups.Contains(previouslySelected)
            ? previouslySelected
            : Groups.FirstOrDefault();
    }

    /// <summary>
    /// 切换协议时替换内置命令组。协议无自带命令时传入空列表即可。
    /// </summary>
    public void SetProtocolCommands(IEnumerable<CommandGroup>? groups)
    {
        _protocolGroups = groups?.Where(g => g is not null).ToList() ?? []; // 协议 JSON 里可能写成 null
        foreach (var g in _protocolGroups)
            g.IsBuiltIn = true;

        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.Invoke(RebuildGroups);
        else
            RebuildGroups();
    }

    private async Task SaveCatalogAsync()
    {
        if (!IsCatalogLoaded) return;
        // 逐次保存：同一窗口的上一次保存还没有返回时，不能把它当成另一个窗口的修改。
        await _catalogSaveGate.WaitAsync();
        try
        {
            bool merged = false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                // 只持久化用户组：内置组由协议提供，写进去会在下次加载时重复叠加
                var catalog = new CommandCatalog { Groups = [.. _userGroups] };
                var (json, groups) = (JsonSerializer.Serialize(catalog), SerializeGroups(catalog.Groups));
                if (await _configService.TrySetRawAsync(CatalogKey, _savedCatalogJson, json))
                {
                    (_savedCatalogJson, _savedGroups) = (json, groups);
                    CatalogNotice = merged ? CatalogMergedNotice : null;
                    return;
                }
                merged |= MergeSavedCatalog(await _configService.GetRawAsync(CatalogKey));
            }
            throw new IOException("另一个窗口正在不断修改自定义命令");
        }
        catch (Exception ex)
        {
            AddNote($"保存命令目录失败：{DatabaseErrorText.Describe(ex)}", "err");
            CatalogNotice = $"自定义命令没有保存，本窗口的修改仍在，下次修改时会再次保存。（{DatabaseErrorText.Describe(ex)}）";
        }
        finally { _catalogSaveGate.Release(); }
    }

    /// <summary>退出前等已提交的目录修改写完：后一次修改在等前一次时，还没有进入数据库的写入队列。</summary>
    internal async Task WaitForCatalogSavesAsync()
    {
        await _catalogSaveGate.WaitAsync();
        _catalogSaveGate.Release();
    }

    private const string CatalogMergedNotice =
        "另一个窗口也修改了自定义命令，两边的修改已合并保存。同一组两边都改过时，本窗口的版本另存为“组名（本窗口）”。";

    private static List<string> SerializeGroups(IEnumerable<CommandGroup> groups) => [.. groups.Select(g => JsonSerializer.Serialize(g))];

    /// <summary>
    /// 库中的目录已被另一个窗口改动：以它为准，再加上本窗口自上次读取或保存后新增、修改过的组；
    /// 本窗口改过或删除的组，只有另一边没有动过时才去掉旧版本。两边都改过的组都保留。
    /// 目录读不懂时抛出异常，不覆盖。返回界面上的组是否因此改变。
    /// </summary>
    private bool MergeSavedCatalog(string? raw)
    {
        var ourJson = SerializeGroups(_userGroups);
        (var result, _savedGroups) = MergeGroups(raw, _userGroups, _savedGroups);
        _savedCatalogJson = raw;
        if (SerializeGroups(result).SequenceEqual(ourJson)) return false;
        ReplaceUserGroups(new CommandCatalog { Groups = result });
        return true;
    }

    /// <summary>合并的计算部分，不改动界面和已保存的记录：返回合并结果，以及库中各组的内容（下一次比较的基准）。</summary>
    private static (List<CommandGroup> Result, List<string> TheirGroups) MergeGroups(string? raw, List<CommandGroup> edited, List<string> savedGroups)
    {
        var theirs = raw is null ? [] : RequireComplete(JsonSerializer.Deserialize<CommandCatalog>(raw)).Groups;
        var theirJson = SerializeGroups(theirs);
        var ourJson = SerializeGroups(edited);
        var ours = edited.Where((_, i) => !savedGroups.Contains(ourJson[i]) && !theirJson.Contains(ourJson[i])).ToList();
        var result = theirs.Where((_, i) => !savedGroups.Contains(theirJson[i]) || ourJson.Contains(theirJson[i])).ToList();
        foreach (var group in ours)
        {
            if (result.Any(g => g.Id == group.Id))
            {
                group.Id = Guid.NewGuid().ToString();
                group.Name += "（本窗口）";
            }
            result.Add(group);
        }
        return (result, theirJson);
    }

    /// <summary>内置组只读，拦下所有会被下次加载覆盖掉的编辑操作</summary>
    private bool RejectIfBuiltIn(CommandGroup? group)
    {
        if (group?.IsBuiltIn != true) return false;
        MessageBox.Show(
            $"'{group.Name}' 是协议自带的内置命令组，不能修改。\n\n"
            + "如需自定义，请新建命令组，或在协议配置中调整。",
            "内置命令组", MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    partial void OnSelectedGroupChanged(CommandGroup? value)
    {
        CurrentCommands.Clear();
        if (value != null)
        {
            foreach (var c in value.Commands ?? []) if (c is not null) CurrentCommands.Add(c); // 协议 JSON 里可能写成 null
        }
        SelectedCommand = CurrentCommands.FirstOrDefault();
        OnPropertyChanged(nameof(CanEditSelectedGroup));
        OnPropertyChanged(nameof(SelectedGroupIsBuiltIn));
    }

    /// <summary>选中组是否可编辑（内置组只读；未选中时按钮也应禁用）</summary>
    public bool CanEditSelectedGroup => SelectedGroup is { IsBuiltIn: false } && !IsImportingCatalog;

    /// <summary>选中组是否为协议自带的内置组（用于显示只读提示）</summary>
    public bool SelectedGroupIsBuiltIn => SelectedGroup?.IsBuiltIn == true;

    partial void OnSelectedCommandChanged(DeviceCommand? value)
    {
        DetachParameterListeners();
        CurrentParameters.Clear();
        // 定义有问题的命令不能发送，也不列出参数（其中的键或选项可能是 null）；预览说明原因。
        if (value != null && CommandDefinition.FindProblem(value, complete: false) is null)
        {
            foreach (var p in value.Parameters)
            {
                var binding = new CommandParameterBinding(p);
                binding.PropertyChanged += OnParameterBindingChanged;
                CurrentParameters.Add(binding);
            }
        }
        UpdatePreview();
    }

    private void DetachParameterListeners()
    {
        foreach (var b in CurrentParameters)
            b.PropertyChanged -= OnParameterBindingChanged;
    }

    private void OnParameterBindingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CommandParameterBinding.Value))
            UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (SelectedCommand == null)
        {
            PreviewText = "";
            return;
        }

        var values = BuildParamDict();
        try
        {
            if (SelectedCommand.Encoding == CommandEncoding.AsciiTemplate)
            {
                var rendered = CommandFrameBuilder.RenderAsciiTemplate(SelectedCommand, values);
                PreviewText = SelectedCommand.AppendNewline ? rendered + "\\r\\n" : rendered;
            }
            else if (SelectedCommand.Encoding == CommandEncoding.CtmbsRequest)
            {
                var rendered = Ctmbs3X2000FrameBuilder.RenderRequest(SelectedCommand, values);
                PreviewText = rendered + (SelectedCommand.AppendNewline ? "\\n" : "");
            }
            else
            {
                var preview = CommandFrameBuilder.BuildBinaryFrame(SelectedCommand, values);
                var sb = new StringBuilder();
                if (preview.HeaderBytes.Length > 0)
                    sb.AppendLine($"帧头 : {CommandFrameBuilder.ToHexString(preview.HeaderBytes)}");
                sb.AppendLine($"数据 : {CommandFrameBuilder.ToHexString(preview.DataBytes)}");
                if (preview.ChecksumBytes.Length > 0)
                    sb.AppendLine($"校验 : {CommandFrameBuilder.ToHexString(preview.ChecksumBytes)}");
                if (preview.TailBytes.Length > 0)
                    sb.AppendLine($"帧尾 : {CommandFrameBuilder.ToHexString(preview.TailBytes)}");
                var full = preview.FullBytes;
                sb.Append($"完整 : {CommandFrameBuilder.ToHexString(full)}  ({full.Length} 字节)");
                PreviewText = sb.ToString();
            }
        }
        catch (Exception ex)
        {
            PreviewText = $"[预览错误] {ex.Message}";
        }
    }

    private Dictionary<string, string> BuildParamDict()
    {
        var dict = new Dictionary<string, string>();
        foreach (var p in CurrentParameters)
            dict[p.Definition.Key] = p.Value ?? "";
        return dict;
    }

    // ---- 发送 ----

    [RelayCommand]
    private async Task SendSelectedCommandAsync()
    {
        if (SelectedCommand == null) return;
        if (_connection == null)
        {
            ReportNotWritten("写出失败: 未连接设备", "未连接设备，命令未发送", SelectedCommand.Name);
            return;
        }

        var command = SelectedCommand;

        try
        {
            var values = BuildParamDict();
            byte[] data;
            string display;

            if (SelectedCommand.Encoding == CommandEncoding.AsciiTemplate)
            {
                data = CommandFrameBuilder.BuildAsciiBytes(SelectedCommand, values);
                var rendered = CommandFrameBuilder.RenderAsciiTemplate(SelectedCommand, values);
                display = rendered + (SelectedCommand.AppendNewline ? "\\r\\n" : "");
            }
            else if (SelectedCommand.Encoding == CommandEncoding.CtmbsRequest)
            {
                data = Ctmbs3X2000FrameBuilder.BuildRequestBytes(SelectedCommand, values);
                display = Ctmbs3X2000FrameBuilder.RenderRequest(SelectedCommand, values)
                        + (SelectedCommand.AppendNewline ? "\\n" : "");
            }
            else
            {
                data = CommandFrameBuilder.BuildBinaryFrame(SelectedCommand, values).FullBytes;
                display = CommandFrameBuilder.ToHexString(data);
            }

            await SendFrameAsync(data, display, SelectedCommand, IsCtmbsRealtimeRequest(SelectedCommand, values));
        }
        catch (Exception ex) { ReportNotWritten(ex, command.Name); }
    }

    /// <summary>构帧、排队或核对连接时失败，没有任何字节写到设备：按新的一次尝试显示，不留下上一条的字节数和应答。</summary>
    private void ReportNotWritten(Exception ex, string? command)
    {
        // 连接不可用属于写出失败，其余是命令或参数本身的问题。
        if (ex is InvalidOperationException) ReportNotWritten("写出失败: " + ex.Message, $"发送失败：{ex.Message}", command);
        else ReportNotWritten("未发送: " + ex.Message, $"命令未发送：{ex.Message}", command);
    }

    private void ReportNotWritten(string status, string note, string? command)
    {
        ShowAttempt(++_attempt, status, "本次没有发送，不等待应答");
        AddNote(note, "err", command);
    }

    /// <summary>界面线程：写出结果、字节数和应答改为显示这次尝试；更早的尝试之后收到的应答只进收发记录。</summary>
    private void ShowAttempt(long attempt, string writeStatus, string responseStatus)
    {
        lock (_responseGate) _shownAttempt = attempt;
        LastSendByteCount = 0;
        WriteStatus = writeStatus;
        ResponseStatus = responseStatus;
    }

    [RelayCommand]
    private async Task SendFreeCommandAsync()
    {
        if (_connection == null)
        {
            ReportNotWritten("写出失败: 未连接设备", "未连接设备，命令未发送", FreeSendName);
            return;
        }
        if (string.IsNullOrEmpty(FreeCommandText)) return;

        try { await SendRawAsync(FreeCommandText, FreeIsHexMode, FreeAppendNewline); }
        catch (Exception ex) { ReportNotWritten(ex, FreeSendName); }
    }

    private async Task SendRawAsync(string text, bool isHex, bool appendNewline)
    {
        byte[] data;
        string display;

        if (isHex)
        {
            var hex = Regex.Replace(text, @"[\s\-]", "");
            if (hex.Length == 0)
                throw new ArgumentException("Hex 命令为空");
            if (hex.Length % 2 != 0)
                throw new ArgumentException("Hex 字符串长度不合法");
            try
            {
                data = Enumerable.Range(0, hex.Length / 2)
                    .Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16))
                    .ToArray();
            }
            catch (FormatException)
            {
                throw new ArgumentException("Hex 字符串包含非法字符");
            }
            display = BitConverter.ToString(data).Replace("-", " ");
        }
        else
        {
            data = Encoding.UTF8.GetBytes(text);
            display = text;
        }

        string ending = !appendNewline ? "" : FreeLineEnding switch
        {
            "CRLF" => "\r\n", "LF" => "\n", "CR" => "\r", "None" => "",
            _ => throw new ArgumentException("请选择 CRLF、LF、CR 或 None 行尾"),
        };
        if (ending.Length > 0)
        {
            data = [.. data, .. Encoding.ASCII.GetBytes(ending)];
            display += ending.Replace("\r", "\\r").Replace("\n", "\\n");
        }

        await SendFrameAsync(data, display);
    }

    private static bool IsCtmbsRealtimeRequest(DeviceCommand command, IReadOnlyDictionary<string, string> values)
    {
        if (command.Encoding != CommandEncoding.CtmbsRequest || command.Template != "dat") return false;
        var parameters = command.Parameters.Where(p => p.Key != "deviceId").ToArray();
        if (parameters.Length != 1) return false;
        var mode = values.TryGetValue(parameters[0].Key, out var value) && !string.IsNullOrEmpty(value)
            ? value : parameters[0].DefaultValue;
        return CommandFrameBuilder.ResolveEnumValue(parameters[0], mode) == "0"; // 与实际发出的数值一致
    }

    private async Task SendFrameAsync(byte[] data, string display, DeviceCommand? command = null, bool awaitCtmbsRealtime = false)
    {
        if (command?.RequiresIsolatedTransfer == true)
        {
            const string reason = "此命令需要独立传输，当前尚未实现设备存储下载隔离，暂不可用。";
            ReportNotWritten("未发送: " + reason, reason, command.Name);
            return;
        }
        if (data.Length == 0) throw new ArgumentException("命令不能为空");
        int responseTimeoutMs = ResponseTimeoutMs;
        if (responseTimeoutMs <= 0) throw new ArgumentException("响应超时必须为正数");
        bool isCtmbs = command?.Encoding == CommandEncoding.CtmbsRequest;
        byte[]? expected = string.IsNullOrEmpty(command?.ExpectedResponse) ? null
            : command.ExpectedResponseIsHex ? CommandFrameBuilder.ParseHexBytes(command.ExpectedResponse)
            : Encoding.UTF8.GetBytes(Regex.Unescape(command.ExpectedResponse));
        var requestedConnection = _connection;
        var requestedVersion = Interlocked.Read(ref _connectionVersion);
        var name = command?.Name ?? FreeSendName;
        await _sendGate.WaitAsync();
        IsSending = true;
        long attempt = 0;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var connection = _connection;
            if (connection?.IsConnected != true || !ReferenceEquals(requestedConnection, connection)
                || requestedVersion != Interlocked.Read(ref _connectionVersion))
                throw new InvalidOperationException("设备未连接或连接已改变，命令未发送");
            CancellationToken token;
            long version;
            attempt = ++_attempt;
            lock (_responseGate)
            {
                version = ++_responseVersion;
                _responseAttempt = attempt;
                _responseCts?.Cancel();
                _responseCts?.Dispose();
                _responseCts = new CancellationTokenSource();
                token = _responseCts.Token;
                _pendingConnection = connection;
                _expectedResponse = expected;
                _pendingCtmbs = isCtmbs;
                _pendingRealtimeParser = awaitCtmbsRealtime
                    ? new Ctmbs3X2000Parser(ProtocolConfig.CreateCtmbs3X2000()) : null;
                _pendingCommandName = name;
                _pendingSentTicks = Stopwatch.GetTimestamp();
                _responseBuffer.Clear();
                // 没有命令欠应答时不需要之前的数据；这次没有配置应答时，之后收到的也分不清是谁的。
                if (_unanswered.Count == 0 || PendingReply is null) _lateBuffer.Clear();
            }
            ShowAttempt(attempt, "正在写出...", expected is null && !isCtmbs
                ? "等待接收（未配置响应匹配，不能确认执行结果）" : "等待协议响应");
            // 先登记响应，再写出，避免本机/高速设备应答早于 SendAsync continuation。
            var writeStarted = DateTime.Now;
            await connection.SendAsync(data);
            if (attempt == _shownAttempt)
            {
                LastSendByteCount = data.Length;
                WriteStatus = $"已写出 {data.Length} 字节；不代表设备执行成功";
            }
            EnqueueEntry(new TrafficEntry(writeStarted, TrafficKind.Tx, data.Length, display, $"已写出 {data.Length} 字节", "", name));
            // A response without a request ID cannot belong to two outstanding commands.
            // Hold the send gate asynchronously until this wait completes or is canceled.
            await WaitForResponseAsync(token, responseTimeoutMs, version);
        }
        catch (Exception ex) when (attempt != 0)
        {
            // 已经开始写出：可能有部分字节到了设备，之后仍可能收到应答。
            lock (_responseGate) RememberUnanswered();
            CancelResponse("写出未完成，设备执行结果未知");
            if (attempt == _shownAttempt) WriteStatus = "写出失败: " + ex.Message;
            AddNote($"发送失败：{ex.Message}", "err", name);
        }
        finally { IsSending = false; _sendGate.Release(); }
    }

    private async Task WaitForResponseAsync(CancellationToken token, int timeoutMs, long version)
    {
        try
        {
            await Task.Delay(timeoutMs, token).ConfigureAwait(false);
            string? name;
            int received;
            bool hasExpectation;
            lock (_responseGate)
            {
                if (token.IsCancellationRequested || _pendingConnection is null || version != _responseVersion) return;
                RememberUnanswered();
                _pendingConnection = null;
                _pendingRealtimeParser = null;
                name = _pendingCommandName;
                received = _responseBuffer.Count;
                hasExpectation = _expectedResponse is { Length: > 0 } || _pendingCtmbs;
            }
            SetResponseStatus(version, "等待响应超时；设备执行结果未知");
            AddNote(received == 0 ? $"{timeoutMs} ms 内未收到任何数据；执行结果未知"
                : hasExpectation ? $"{timeoutMs} ms 内收到 {received} 字节，但没有匹配的应答；执行结果未知"
                : $"未配置预期应答，{timeoutMs} ms 内收到 {received} 字节；不能确认执行结果", "warn", name);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 等不到应答的命令。协议没有请求编号：它的应答迟到时，与后一条命令的应答分不开。
    /// </summary>
    private sealed record UnansweredCommand(string Name, byte[] Reply, long Deadline);

    /// <summary>超时后多久之内仍当作可能迟到。没有期限时，丢过一次应答的连接上，之后的应答就再也不能确认了。</summary>
    internal TimeSpan LateReplyWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>在 _responseGate 内调用：正在等待的命令没有等到应答，记下它的应答内容。没有配置应答的命令无从识别，不记。</summary>
    private void RememberUnanswered()
    {
        if (_pendingConnection is null) return;
        if (PendingReply is not { } reply) return;
        _unanswered.Add(new(_pendingCommandName ?? "", reply, Stopwatch.GetTimestamp() + (long)(LateReplyWindow.TotalSeconds * Stopwatch.Frequency)));
        TakeLateReply(); // 等待期间可能已收全更早那条的应答
    }

    /// <summary>在 _responseGate 内使用：当前命令期待的应答；没有配置时为 null。</summary>
    private byte[]? PendingReply => _pendingCtmbs ? CtmbsAck : _expectedResponse is { Length: > 0 } ? _expectedResponse : null;

    private void KeepReceived(byte[] data)
    {
        _lateBuffer.AddRange(data);
        if (_lateBuffer.Count > 65536) _lateBuffer.RemoveRange(0, _lateBuffer.Count - 65536);
    }

    /// <summary>
    /// 在 _responseGate 内调用：当前命令收到的 <paramref name="reply"/> 可能属于之前超时的命令、因而不能算给当前命令时，返回那条命令的名称。
    /// 应答的个数足够两边各一个时没有疑问。应答用掉之后仍欠一个，由当前命令接着等，期限不延长。
    /// </summary>
    private string? TakeEarlierClaim(byte[] reply)
    {
        int count = 0, end = 0;
        ReadOnlySpan<byte> received = _lateBuffer.ToArray();
        for (int at; (at = received[end..].IndexOf(reply)) >= 0; count++) end += at + reply.Length;
        _lateBuffer.RemoveRange(0, end); // 已算给当前命令，不能再算给别的命令
        _unanswered.RemoveAll(u => u.Deadline < Stopwatch.GetTimestamp());
        var claims = _unanswered.Where(u => Alike(u.Reply, reply)).ToArray();
        if (claims.Length == 0) return null;
        foreach (var claim in claims) _unanswered.Remove(claim);
        if (count > claims.Length) return null;
        _unanswered.AddRange(claims.Skip(count));
        _unanswered.Add(new(_pendingCommandName ?? "", reply, claims[^1].Deadline));
        return claims[0].Name;
    }

    /// <summary>两种应答相同或一个包含另一个：收到时分不清是哪一种。</summary>
    private static bool Alike(byte[] a, byte[] b) => a.AsSpan().IndexOf(b) >= 0 || b.AsSpan().IndexOf(a) >= 0;

    /// <summary>
    /// 在 _responseGate 内调用：还没有归属的数据里是否有之前超时的命令迟到的应答；有则返回命令名称。一次可能收到几条命令的应答，全部核销。
    /// 正在等待的命令期待 <paramref name="pending"/>：与它分不清的应答留给 <see cref="TakeEarlierClaim"/> 判断。
    /// </summary>
    private string? TakeLateReply(byte[]? pending = null)
    {
        _unanswered.RemoveAll(u => u.Deadline < Stopwatch.GetTimestamp());
        if (_unanswered.Count == 0) return null;
        var names = new List<string>();
        while (true)
        {
            var late = _lateBuffer.ToArray();
            var (command, at) = _unanswered.Where(u => pending is null || !Alike(u.Reply, pending)).Select(u => (Command: u, At: late.AsSpan().IndexOf(u.Reply)))
                .Where(m => m.At >= 0).OrderBy(m => m.At).FirstOrDefault();
            if (command is null) break;
            _unanswered.Remove(command);
            _lateBuffer.RemoveRange(at, command.Reply.Length); // 前面可能还有当前命令的应答，留着
            names.Add(command.Name);
        }
        return names.Count == 0 ? null : string.Join("、", names.Distinct());
    }

    private const string LateReplyNote = "迟到的应答：这条命令先前没有等到应答，执行结果以设备协议为准";
    private static readonly byte[] CtmbsAck = "$ack\n"u8.ToArray();
    private static readonly byte[] CtmbsErr = "$err\n"u8.ToArray();

    /// <summary>停止等待。没有命令在等待时不改动应答状态：已有的结果仍属于原来那次尝试。</summary>
    private void CancelResponse(string message)
    {
        long version;
        bool wasPending;
        lock (_responseGate)
        {
            wasPending = _pendingConnection is not null;
            version = ++_responseVersion;
            _responseCts?.Cancel();
            _pendingConnection = null;
            _pendingRealtimeParser = null;
            _responseBuffer.Clear();
        }
        if (wasPending) SetResponseStatus(version, message);
    }

    private void SetResponseStatus(long version, string message) => OnUi(() =>
    {
        lock (_responseGate)
        {
            if (version == _responseVersion && _responseAttempt == _shownAttempt) ResponseStatus = message;
        }
    });

    private static void OnUi(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(action);
        else action();
    }

    // ---- 目录管理 ----

    [RelayCommand(CanExecute = nameof(CanChangeCatalog))]
    private async Task AddGroupAsync()
    {
        var name = PromptInput("新建命令组", "组名:", "新命令组");
        if (string.IsNullOrWhiteSpace(name)) return;
        await AddUserGroupAsync(name);
    }

    internal async Task AddUserGroupAsync(string name)
    {
        if (!CanChangeCatalog) return;
        var group = new CommandGroup { Name = name };
        _userGroups.Add(group);
        RebuildGroups();
        SelectedGroup = group;
        await SaveCatalogAsync();
    }

    [RelayCommand]
    private async Task RenameGroupAsync(CommandGroup? group)
    {
        group ??= SelectedGroup;
        if (group == null || RejectIfBuiltIn(group)) return;

        var name = PromptInput("重命名命令组", "组名:", group.Name);
        if (string.IsNullOrWhiteSpace(name) || name == group.Name) return;

        group.Name = name;
        // 触发 UI 刷新
        var idx = Groups.IndexOf(group);
        if (idx >= 0)
        {
            Groups.RemoveAt(idx);
            Groups.Insert(idx, group);
            SelectedGroup = group;
        }
        await SaveCatalogAsync();
    }

    [RelayCommand]
    private async Task DeleteGroupAsync(CommandGroup? group)
    {
        group ??= SelectedGroup;
        if (group == null || RejectIfBuiltIn(group)) return;

        var result = MessageBox.Show(
            $"确定删除命令组 '{group.Name}' 及其 {group.Commands.Count} 条命令？",
            "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        _userGroups.Remove(group);
        RebuildGroups();
        await SaveCatalogAsync();
    }

    [RelayCommand]
    private async Task AddCommandAsync()
    {
        if (SelectedGroup == null)
        {
            MessageBox.Show("请先选择或创建命令组", "提示");
            return;
        }
        if (RejectIfBuiltIn(SelectedGroup)) return;

        var cmd = new DeviceCommand { Name = "新命令", Template = "" };
        var dlg = new Views.Dialogs.CommandEditDialog(cmd, "新建命令");
        dlg.Owner = Application.Current?.MainWindow;
        if (dlg.ShowDialog() != true) return;

        SelectedGroup.Commands.Add(cmd);
        CurrentCommands.Add(cmd);
        SelectedCommand = cmd;
        await SaveCatalogAsync();
    }

    [RelayCommand]
    private async Task EditCommandAsync(DeviceCommand? cmd)
    {
        cmd ??= SelectedCommand;
        if (cmd == null || RejectIfBuiltIn(SelectedGroup)) return;

        var dlg = new Views.Dialogs.CommandEditDialog(cmd, "编辑命令");
        dlg.Owner = Application.Current?.MainWindow;
        if (dlg.ShowDialog() != true) return;

        // 刷新参数绑定
        OnSelectedCommandChanged(cmd);
        // 刷新 UI 列表中的显示
        var idx = CurrentCommands.IndexOf(cmd);
        if (idx >= 0)
        {
            CurrentCommands.RemoveAt(idx);
            CurrentCommands.Insert(idx, cmd);
            SelectedCommand = cmd;
        }
        await SaveCatalogAsync();
    }

    [RelayCommand]
    private async Task DeleteCommandAsync(DeviceCommand? cmd)
    {
        cmd ??= SelectedCommand;
        if (cmd == null || SelectedGroup == null || RejectIfBuiltIn(SelectedGroup)) return;

        var result = MessageBox.Show(
            $"确定删除命令 '{cmd.Name}'？", "确认删除",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        SelectedGroup.Commands.Remove(cmd);
        CurrentCommands.Remove(cmd);
        SelectedCommand = CurrentCommands.FirstOrDefault();
        await SaveCatalogAsync();
    }

    [RelayCommand(CanExecute = nameof(CanChangeCatalog))]
    private async Task ImportCatalogAsync()
    {
        if (_dialogs.PickOpenFile("导入命令目录", "JSON 文件 (*.json)|*.json", ".json") is not { } path) return;
        try
        {
            await ImportCatalogFileAsync(path);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "导入命令目录失败");
            _dialogs.Notify($"导入失败，原有命令未改变：{DatabaseErrorText.Describe(ex)}", "错误");
        }
    }

    /// <summary>
    /// 用文件中的目录替换用户组（协议自带的内置组不受影响）。先核对文件并建好候选目录，写入数据库成功后才替换内存；
    /// 任何一步失败都抛出异常，内存和数据库保持原样。
    /// </summary>
    internal async Task ImportCatalogFileAsync(string fileName)
    {
        if (!CanChangeCatalog) return;
        IsImportingCatalog = true;
        try
        {
            var candidate = ParseImport(await File.ReadAllTextAsync(fileName));
            if (candidate.All(g => g.Commands.Count == 0) && _userGroups.Count > 0
                && !_dialogs.Confirm($"文件里没有任何命令。导入后会删除现有的 {_userGroups.Count} 个命令组，共 {_userGroups.Sum(g => g.Commands.Count)} 条命令，不能撤销。\n\n"
                    + "确定要清空吗？", "导入空的命令目录"))
                return;

            await _catalogSaveGate.WaitAsync();
            try { await ReplaceSavedCatalogAsync(candidate); }
            finally { _catalogSaveGate.Release(); }
        }
        finally { IsImportingCatalog = false; }
    }

    private async Task ReplaceSavedCatalogAsync(List<CommandGroup> groups)
    {
        var (savedJson, savedGroups, merged) = (_savedCatalogJson, _savedGroups, false);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var catalog = new CommandCatalog { Groups = groups };
            var json = JsonSerializer.Serialize(catalog);
            if (await _configService.TrySetRawAsync(CatalogKey, savedJson, json))
            {
                (_savedCatalogJson, _savedGroups) = (json, SerializeGroups(groups));
                CatalogNotice = merged ? CatalogMergedNotice : null;
                ReplaceUserGroups(catalog);
                return;
            }
            // 另一个窗口在此期间改过目录：保留它新增、修改的组，再加上导入的组。
            savedJson = await _configService.GetRawAsync(CatalogKey);
            var before = SerializeGroups(groups);
            (groups, savedGroups) = MergeGroups(savedJson, groups, savedGroups);
            merged |= !SerializeGroups(groups).SequenceEqual(before);
        }
        throw new IOException("另一个窗口正在不断修改自定义命令");
    }

    [RelayCommand(CanExecute = nameof(CanChangeCatalog))]
    private async Task ExportCatalogAsync()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出命令目录",
            Filter = "JSON 文件 (*.json)|*.json",
            FileName = "command-catalog.json",
            DefaultExt = ".json"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            // 导出用户组即可；内置组随协议走，导出后再导入会与协议自带的重复
            var catalog = new CommandCatalog { Groups = [.. _userGroups] };
            var json = System.Text.Json.JsonSerializer.Serialize(catalog,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(dlg.FileName, json);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败: {ex.Message}", "错误");
        }
    }

    [RelayCommand]
    private void ClearLog()
    {
        lock (_logBufferLock) _logBuffer.Clear();
        _trafficLog.Clear();
        _trafficDisplayStale = false;
        TrafficEntries.Clear();
        PausedNewEntryCount = 0;
    }

    // ---- 连接 / 接收 ----

    private void OnConnectionChanged(IDeviceConnection? connection)
    {
        Interlocked.Increment(ref _connectionVersion);
        if (_connection != null)
        {
            _connection.DataReceived -= OnDataReceived;
            _connection.ConnectionStateChanged -= OnConnectionStateChanged;
        }

        _connection = connection;
        CancelResponse("连接已结束；未确认的命令执行结果未知");
        lock (_responseGate) _unanswered.Clear(); // 旧连接上的应答不会到新连接
        OnUi(() =>
        {
            if (!ReferenceEquals(connection, _connection)) return;
            IsConnected = connection?.IsConnected == true;
            if (connection is not null) ShowAttempt(++_attempt, "尚未发送", "等待发送命令");
        });

        if (_connection != null)
        {
            _connection.DataReceived += OnDataReceived;
            _connection.ConnectionStateChanged += OnConnectionStateChanged;
        }
    }

    private void OnConnectionStateChanged(object? sender, bool connected)
    {
        if (!ReferenceEquals(sender, _connection)) return;
        Interlocked.Increment(ref _connectionVersion);
        OnUi(() => { if (ReferenceEquals(sender, _connection)) IsConnected = _connection?.IsConnected == true; });
        if (connected) return;
        CancelResponse("连接中断；设备执行结果未知");
        lock (_responseGate) _unanswered.Clear();
    }

    private void OnDataReceived(object? sender, byte[] data)
    {
        if (!ReferenceEquals(sender, _connection)) return;
        var now = DateTime.Now;
        bool isAscii = data.All(b => (b >= 0x20 && b <= 0x7E) || b == '\r' || b == '\n' || b == '\t');
        var display = isAscii
            ? Encoding.UTF8.GetString(data).Replace("\r\n", "\\r\\n").Replace("\r", "\\r").Replace("\n", "\\n")
            : BitConverter.ToString(data).Replace("-", " ");
        if (display.Length > MaxRxContentChars) display = display[..MaxRxContentChars] + " …";

        string result = "", level = "";
        string? command = null;
        lock (_responseGate)
        {
            if (ReferenceEquals(sender, _pendingConnection))
            {
                _responseBuffer.AddRange(data);
                if (_responseBuffer.Count > 65536) _responseBuffer.RemoveRange(0, _responseBuffer.Count - 65536);
                var received = _responseBuffer.ToArray().AsSpan();
                // CTMBS also pushes $err when no realtime data is available. Without
                // a request identifier it cannot be evidence that this command failed.
                // 只看这次才收全的 $err：已经记过的仍在缓冲里，不能让之后的普通数据也标成 ERR。
                var newlyReceived = received[Math.Max(0, received.Length - data.Length - (CtmbsErr.Length - 1))..];
                var ambiguousError = _pendingCtmbs && newlyReceived.IndexOf(CtmbsErr) >= 0;
                var acknowledged = _pendingCtmbs && received.IndexOf(CtmbsAck) >= 0;
                var matched = _expectedResponse is { Length: > 0 } && received.IndexOf(_expectedResponse) >= 0;
                bool realtimeReceived = false;
                if (_pendingRealtimeParser is { } realtimeParser)
                {
                    realtimeParser.Feed(data, 0, data.Length);
                    realtimeReceived = realtimeParser.TryParse(out _);
                }
                command = _pendingCommandName;
                // 当前命令没有配置应答时，收到的内容也可能是它的，不核销。
                string? lateReply = null;
                if (PendingReply is { } pendingReply)
                {
                    KeepReceived(data);
                    lateReply = TakeLateReply(pendingReply);
                }
                if (acknowledged || matched || realtimeReceived)
                {
                    _pendingConnection = null;
                    _pendingRealtimeParser = null;
                    var reply = acknowledged ? "设备 ACK" : "匹配响应";
                    var earlier = realtimeReceived ? null : TakeEarlierClaim(acknowledged ? CtmbsAck : _expectedResponse!);
                    var message = realtimeReceived ? "已收到实时帧；推送已到达，不能据此归因于本次命令"
                        : earlier is not null ? $"收到{reply}，但之前的“{earlier}”超时后仍可能应答，不能确定属于哪一条；执行结果未确认"
                        : acknowledged ? "收到设备 ACK；执行结果以设备协议为准"
                        : "收到匹配响应；执行结果以设备协议为准";
                    // 先更新状态再结束等待：发送完成时界面上已经是这次的结果。
                    SetResponseStatus(_responseVersion, message);
                    _responseCts?.Cancel();
                    var ms = Stopwatch.GetElapsedTime(_pendingSentTicks).TotalMilliseconds;
                    (result, level) = realtimeReceived ? ($"收到实时帧，{ms:0} ms（不能归因于本次命令）", "")
                        : earlier is not null ? ($"收到{reply}，{ms:0} ms，但也可能是之前“{earlier}”的迟到应答，不能确定", "warn")
                        : acknowledged ? ($"设备返回 ACK，{ms:0} ms", "ok")
                        : ($"应答匹配，{ms:0} ms", "ok");
                }
                else if (ambiguousError)
                {
                    SetResponseStatus(_responseVersion, "收到 CTMBS ERR（也可能为无数据推送）；继续等待命令响应，执行结果未确认");
                    (result, level) = ("收到 ERR（也可能是无数据推送），继续等待", "warn");
                }
                else if (lateReply is not null) (command, result, level) = (lateReply, LateReplyNote, "warn");
                else if (_responseBuffer.Count == data.Length)
                {
                    SetResponseStatus(_responseVersion, "已收到数据，尚未匹配命令响应；执行结果未确认");
                    result = _expectedResponse is { Length: > 0 } || _pendingCtmbs ? "尚未匹配应答" : "未配置预期应答";
                }
            }
            else if (_pendingConnection is null && _unanswered.Count > 0)
            {
                KeepReceived(data);
                if (TakeLateReply() is { } late) (command, result, level) = (late, LateReplyNote, "warn");
            }
        }
        // 直接进缓冲区（线程安全），UI 由 _logFlushTimer 节拍刷新
        EnqueueEntry(new TrafficEntry(now, TrafficKind.Rx, data.Length, display, result, level, command));
    }

    private const string FreeSendName = "自由发送";

    /// <summary>任意线程：记录进缓冲，超过上限时挤掉最旧的并计数。</summary>
    private void EnqueueEntry(TrafficEntry entry)
    {
        lock (_logBufferLock)
        {
            _logBuffer.Enqueue(entry);
            while (_logBuffer.Count > MaxTrafficEntries)
            {
                _logBuffer.Dequeue();
                _droppedPending++;
            }
        }
    }

    private long _droppedPending;

    /// <summary>没有字节的说明行：发送失败、超时等。</summary>
    private void AddNote(string result, string level, string? command = null) =>
        EnqueueEntry(new TrafficEntry(DateTime.Now, TrafficKind.Note, 0, "—", result, level, command));

    /// <summary>UI 线程：把缓冲并入最近 500 条记录并按上限裁剪；有日志视图可见时同步到 TrafficEntries。100ms/次。</summary>
    private void FlushLogBuffer()
    {
        TrafficEntry[] pending;
        long dropped;
        lock (_logBufferLock)
        {
            if (_logBuffer.Count == 0) return;
            // 快速设备的应答可能先于发送行入队；按时间排序（发送行用写出开始的时间）。
            pending = _logBuffer.OrderBy(e => e.Time).ToArray();
            _logBuffer.Clear();
            dropped = _droppedPending;
        }
        var removedFromHead = Math.Clamp(_trafficLog.Count + pending.Length - MaxTrafficEntries, 0, _trafficLog.Count);
        _trafficLog.RemoveRange(0, removedFromHead);
        _trafficLog.AddRange(pending.Skip(Math.Max(0, pending.Length - MaxTrafficEntries)));
        _trafficDisplayStale = true;
        if (PauseAutoScroll) PausedNewEntryCount += pending.Length + (dropped - DroppedTrafficEntries);
        DroppedTrafficEntries = dropped;
        if (!_hasTrafficViews || _visibleTrafficViews.Count > 0) ShowTrafficLog();
    }

    // 最近 500 条收发记录（权威内容）；TrafficEntries 是它在界面上的副本。
    private readonly List<TrafficEntry> _trafficLog = new();
    private bool _trafficDisplayStale;
    // 日志视图登记过可见性之后，只在至少一个视图可见时同步到界面；从未登记时（没有界面）每次刷新都同步。
    private bool _hasTrafficViews;
    private readonly HashSet<object> _visibleTrafficViews = new();

    /// <summary>
    /// 把最近的记录整体替换到 <see cref="TrafficEntries"/>：每次只有一个 Reset 通知，列表只重排一次。
    /// 逐条增删时 100 Hz 设备每次刷新有十来次通知，每次都让列表重新布局（有自动化客户端时还逐次发结构变化事件）。
    /// 暂停滚动时不同步：用户正在看的行保持原样，取消暂停时再一次补到最新。
    /// </summary>
    private void ShowTrafficLog()
    {
        if (!_trafficDisplayStale || PauseAutoScroll) return;
        TrafficEntries.ReplaceAll(_trafficLog.ToArray());
        _trafficDisplayStale = false;
        TrafficLogFlushed?.Invoke();
    }

    /// <summary>
    /// 日志视图登记自己是否可见（列表显示在屏幕上且窗口未最小化）。没有可见的视图时只更新内部记录，
    /// 不改动绑定的集合，被隐藏的列表不必每次刷新都重建；有视图重新可见时立即补到最新。
    /// </summary>
    public void SetTrafficViewVisible(object view, bool visible)
    {
        _hasTrafficViews = true;
        if (!visible) { _visibleTrafficViews.Remove(view); return; }
        if (_visibleTrafficViews.Add(view)) ShowTrafficLog();
    }

    /// <summary>
    /// 新的记录已同步到 <see cref="TrafficEntries"/>（在集合通知之后触发），视图据此跟到最新一条。暂停滚动期间不触发。
    /// </summary>
    public event Action? TrafficLogFlushed;

    /// <summary>把当前收发记录复制为制表符分隔的文本。</summary>
    [RelayCommand]
    private void CopyTraffic()
    {
        var text = TrafficCopyText();
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); }
        catch (Exception ex) { AddNote($"复制失败：{ex.Message}", "err"); }
    }

    /// <summary>复制的内容：暂停滚动时是界面上正在看的列表，否则是最近 500 条记录。</summary>
    internal string TrafficCopyText()
    {
        if (PauseAutoScroll) return string.Join(Environment.NewLine, TrafficEntries);
        FlushLogBuffer();
        return string.Join(Environment.NewLine, _trafficLog);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _connectionVersion);
        _logFlushTimer.Stop();
        _dataBus.ConnectionChanged -= OnConnectionChanged;
        if (_connection != null)
        {
            _connection.DataReceived -= OnDataReceived;
            _connection.ConnectionStateChanged -= OnConnectionStateChanged;
        }
        lock (_responseGate)
        {
            ++_responseVersion;
            _responseCts?.Cancel();
            _responseCts?.Dispose();
            _responseCts = null;
            _pendingConnection = null;
            _pendingRealtimeParser = null;
        }
    }

    // ---- 辅助 ----

    private static string? PromptInput(string title, string prompt, string defaultValue)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 380,
            Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current?.MainWindow,
            ResizeMode = ResizeMode.NoResize
        };
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(15) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 8) });
        var tb = new System.Windows.Controls.TextBox { Text = defaultValue, Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(tb);
        var btns = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var ok = new System.Windows.Controls.Button { Content = "确定", Width = 70, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new System.Windows.Controls.Button { Content = "取消", Width = 70, IsCancel = true };
        string? result = null;
        ok.Click += (s, e) => { result = tb.Text; dialog.DialogResult = true; };
        cancel.Click += (s, e) => { dialog.DialogResult = false; };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        panel.Children.Add(btns);
        dialog.Content = panel;
        dialog.ShowDialog();
        return result;
    }
}
