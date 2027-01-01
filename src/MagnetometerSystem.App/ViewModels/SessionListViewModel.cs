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
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Infrastructure.Recording;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>
/// 会话列表 ViewModel - 展示采集引擎状态，管理列表、搜索与用户操作
/// </summary>
public partial class SessionListViewModel : ObservableObject
{
    private readonly IDataStorageService _storageService;
    private readonly IDataExporter _dataExporter;
    private readonly AcquisitionEngine _engine;
    private readonly OrthogonalityCorrector _orthogonalityCorrector;
    private readonly ICalibrationRepository _calibrationRepository;
    private readonly IDialogService _dialogs;

    private readonly SemaphoreSlim _editGate = new(1, 1);
    private int _saveUiPending;

    [ObservableProperty] private string _storageStatus = "就绪";
    [ObservableProperty] private string? _storageError;
    /// <summary>数据库被其他程序占用，实时保存正在等待；采集继续。</summary>
    [ObservableProperty] private bool _isDatabaseBusy;
    [ObservableProperty] private bool _isBacklogged;
    [ObservableProperty] private long _pendingReadingCount;
    [ObservableProperty] private long _savedReadingCount;
    private readonly CorrectionChannelSelection _channels = new();
    public string FirstCorrectionChannels
    {
        get => _channels.First;
        set { _channels.First = value; OnPropertyChanged(); }
    }
    public string SecondCorrectionChannels
    {
        get => _channels.Second;
        set { _channels.Second = value; OnPropertyChanged(); }
    }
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

    // ---- 数据集合 ----
    public ObservableCollection<SessionInfo> Sessions { get; }
    public ICollectionView SessionsView { get; }

    /// <summary>列表为空时的说明：还没有会话，或筛选后没有匹配项。</summary>
    public string EmptyListHint => Sessions.Count == 0
        ? "还没有会话。连接设备后会自动创建并保存。"
        : "没有符合搜索或日期条件的会话。";

    // ---- 选中项 ----
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCorrectionVersionsCommand), nameof(OpenAttachmentCommand), nameof(RelinkRawCommand))]
    private SessionInfo? _selectedSession;

    partial void OnSelectedSessionChanging(SessionInfo? oldValue, SessionInfo? newValue)
    {
        if (oldValue?.Id != newValue?.Id) FirstCorrectionChannels = SecondCorrectionChannels = "";
    }

    partial void OnSelectedSessionChanged(SessionInfo? value)
    {
        OnPropertyChanged(nameof(SelectedRaw));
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

    private bool CanUseSelectedSession() => CanUseSession(SelectedSession);

    [RelayCommand(CanExecute = nameof(CanUseSelectedSession))]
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
        nameof(PlaybackSessionCommand), nameof(ApplyBatchCorrectionCommand), nameof(RefreshCorrectionVersionsCommand),
        nameof(OpenAttachmentCommand), nameof(RelinkRawCommand))]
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
        IDataStorageService storageService, IDataExporter dataExporter, AcquisitionEngine engine,
        OrthogonalityCorrector orthogonalityCorrector, ICalibrationRepository calibrationRepository,
        IDialogService? dialogs = null, RawRecordingCatalog? rawCatalog = null)
    {
        _storageService = storageService;
        _dataExporter = dataExporter;
        _engine = engine;
        _rawCatalog = rawCatalog;
        _orthogonalityCorrector = orthogonalityCorrector;
        _calibrationRepository = calibrationRepository;
        _dialogs = dialogs ?? new WpfDialogService();

        Sessions = new ObservableCollection<SessionInfo>();
        SessionsView = CollectionViewSource.GetDefaultView(Sessions);
        SessionsView.Filter = FilterSession;
        SessionsView.SortDescriptions.Add(
            new SortDescription(nameof(SessionInfo.StartedAtUtc), ListSortDirection.Descending));
        Sessions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(EmptyListHint));

        if (rawCatalog != null) _engine.StateChanged += () => OnUi(RefreshRawAttachments);
        _engine.SaveChanged += ScheduleSaveState;
        if (_engine.IsActive) ShowSaveState();

        // 会话列表延迟加载：等用户首次导航到此页面时再加载
    }

    private bool _isLoaded;
    public async Task EnsureLoadedAsync()
    {
        if (_isLoaded) return;
        _isLoaded = true;
        await RefreshSessionsAsync();
    }

    // 关闭窗口时 Dispatcher 可能还没刷新列表。以实际收尾结果为准。
    internal bool HasUnfinishedSession => _engine.SaveState.SessionId != null;

    private void ScheduleSaveState()
    {
        if (Interlocked.Exchange(ref _saveUiPending, 1) != 0) return;
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(ShowSaveState);
        else ShowSaveState();
    }

    private void ShowSaveState()
    {
        Interlocked.Exchange(ref _saveUiPending, 0);
        var state = _engine.SaveState;
        bool refresh = ActiveSessionId != state.SessionId;
        ActiveSessionId = state.SessionId;
        IsRecording = state.Recording;
        ActiveSessionReadingCount = state.Accepted;
        SavedReadingCount = state.Saved;
        PendingReadingCount = state.Pending;
        IsBacklogged = state.IsBacklogged;
        IsDatabaseBusy = state.DatabaseBusy;
        StorageError = state.WriteError ?? (state.Failure == null ? null : DatabaseErrorText.Describe(state.Failure));
        StorageStatus = state.Failure != null ? "保存失败 · 采集已停止，数据待重试"
            : state.WriteError != null ? "保存失败 · 数据待重试"
            : IsDatabaseBusy ? $"数据库正忙，正在等待保存，{PendingReadingCount:N0} 条待写"
            : IsBacklogged || (!IsRecording && PendingReadingCount > 0) ? "正在保存" : IsRecording ? "自动保存中" : "全部保存完成";
        if (refresh) _ = RefreshSessionsAsync();
    }

    [RelayCommand]
    private async Task RetryStorageAsync()
    {
        try { await _engine.RetryAsync(); }
        catch (Exception ex) { Serilog.Log.Error(ex, "重试保存没有完成"); }
        finally { ShowSaveState(); }
    }

    private static void OnUi(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.Invoke(action);
        else action();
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
                RefreshRawAttachments();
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

            string rawNotice = await RawDeletionNoticeAsync(session.Id);
            if (!_dialogs.Confirm(
                    $"确定要删除会话 '{session.Name}' 及其 {info.ActualReadings} 条数据吗？此操作不可恢复。" + rawNotice, "确认删除"))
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
    private void ClearSecondProfile() => SelectedCorrectionProfileSecond = null;

    public IEnumerable<OrthogonalityParams> IndependentProfiles => AvailableProfiles.Where(p => p.Joint == null);
    public bool CanSelectSecondProfile => SelectedCorrectionProfile?.Joint == null;

    partial void OnSelectedCorrectionProfileChanged(OrthogonalityParams? value)
    {
        if (_channels.Reloading) return;
        if (value?.Joint != null) SelectedCorrectionProfileSecond = null;
        RefreshCorrectionChannels();
    }

    partial void OnSelectedCorrectionProfileSecondChanged(OrthogonalityParams? value) => RefreshCorrectionChannels();

    private void RefreshCorrectionChannels()
    {
        if (_channels.Reloading) return;
        // 批量联合必须手填两组，独立模式留空时到执行前再按目标会话推断。
        _channels.Refresh(default, SelectedCorrectionProfile, SelectedCorrectionProfileSecond, layoutChanged: false);
        OnPropertyChanged(nameof(CanSelectSecondProfile));
        OnPropertyChanged(nameof(FirstCorrectionChannels));
        OnPropertyChanged(nameof(SecondCorrectionChannels));
    }

    [RelayCommand]
    private async Task LoadCorrectionProfilesAsync()
    {
        try
        {
            var profiles = await _calibrationRepository.GetOrthogonalityProfilesAsync();
            OnUi(() =>
            {
                _channels.ReloadProfiles(profiles, SelectedCorrectionProfile, SelectedCorrectionProfileSecond,
                    (available, first, second) =>
                    {
                        AvailableProfiles = available;
                        OnPropertyChanged(nameof(IndependentProfiles));
                        SelectedCorrectionProfile = first;
                        SelectedCorrectionProfileSecond = second;
                    });
                RefreshCorrectionChannels();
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
        if (session == null || !await EnsureSessionUsableAsync(session.Id) || SelectedCorrectionProfile == null
            || SelectedSession != null && SelectedSession.Id != session.Id) return;

        // 确认和文件选择会让出 UI 线程。期间更换配置或映射时，不能再提交旧快照。
        var approved = (SelectedCorrectionProfile, SelectedCorrectionProfileSecond, FirstCorrectionChannels,
            SecondCorrectionChannels, SelectedSession?.Id);
        bool SelectionStillCurrent()
        {
            if (approved == (SelectedCorrectionProfile, SelectedCorrectionProfileSecond, FirstCorrectionChannels,
                    SecondCorrectionChannels, SelectedSession?.Id)) return true;
            _dialogs.Notify("会话、参数或通道已更换，请重新核对后再改正。", "批量校正已取消");
            return false;
        }

        var joint = SelectedCorrectionProfile.Joint;
        var other = joint?.Second ?? SelectedCorrectionProfileSecond;
        int[] firstChannels;
        int[]? secondChannels;
        OrthogonalityCorrectionSnapshot snapshot;
        try
        {
            if (joint != null && (string.IsNullOrWhiteSpace(FirstCorrectionChannels) || string.IsNullOrWhiteSpace(SecondCorrectionChannels)))
                throw new ArgumentException("联合改正请填写两组三轴通道序号。");
            var suggested = FittingChannelMap.SuggestCorrection(session.ChannelNames, session.ChannelUnits,
                SelectedCorrectionProfile, SelectedCorrectionProfileSecond);
            firstChannels = CorrectionMapping(FirstCorrectionChannels, session, suggested.First, SelectedCorrectionProfile);
            secondChannels = other == null ? null : CorrectionMapping(SecondCorrectionChannels, session, suggested.Second, other);
            if (secondChannels != null && firstChannels.Intersect(secondChannels).Any())
                throw new ArgumentException("两组通道不能重叠，请按配置对应的探头明确填写两组三轴通道序号。");
            snapshot = new OrthogonalityCorrectionSnapshot(SelectedCorrectionProfile, SelectedCorrectionProfileSecond, firstChannels, secondChannels);
        }
        catch (Exception ex)
        {
            _dialogs.Notify(ex.Message, "请确认改正通道");
            return;
        }

        var profileDesc = joint != null
            ? $"'{SelectedCorrectionProfile.ProfileDisplayName}'，探头 2 [{string.Join(",", secondChannels!)}] 对齐到探头 1 [{string.Join(",", firstChannels)}]"
            : SelectedCorrectionProfileSecond != null
                ? $"'{SelectedCorrectionProfile.Name}' [{string.Join(",", firstChannels)}] + '{SelectedCorrectionProfileSecond.Name}' [{string.Join(",", secondChannels!)}]"
                : $"'{SelectedCorrectionProfile.Name}' [{string.Join(",", firstChannels)}]";

        if (!_dialogs.Confirm(
            $"将对会话 '{session.Name}' 应用正交度校正 {profileDesc}。\n" +
            "原始数据将保留不变，校正结果会：\n" +
            "  1) 单独保存到数据库\n" +
            "  2) 导出到你选择的 CSV 文件\n继续？",
            "批量校正", warning: false))
            return;

        if (!await EnsureSessionUsableAsync(session.Id) || !SelectionStillCurrent()) return;

        // 让用户先选导出路径，避免跑完才发现用户取消
        if (_dialogs.PickSaveFile("选择校正结果 CSV 保存位置", "CSV 文件 (*.csv)|*.csv", ".csv",
                $"{SessionFileBaseName(session)}_corrected_{DateTime.Now:yyyyMMdd_HHmmss}.csv") is not { } csvPath) return;

        if (!SelectionStillCurrent()) return;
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

    internal static int[] CorrectionMapping(string text, SessionInfo session, int[]? suggested, OrthogonalityParams profile)
    {
        int[] indices = !string.IsNullOrWhiteSpace(text) ? ParseIndices(text) : suggested
            ?? throw new ArgumentException($"无法确认配置“{profile.Name}”对应的探头或轴顺序，请按 X、Y、Z 顺序明确填写三个磁场通道索引。");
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
