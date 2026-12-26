using CommunityToolkit.Mvvm.ComponentModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Feedback;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Diagnostics;
using MagnetometerSystem.Infrastructure.Feedback;

namespace MagnetometerSystem.App.ViewModels;

public partial class FeedbackViewModel(IFeedbackClient client, FeedbackDraftStore drafts, IFeedbackLogSource? logs = null) : ObservableObject
{
    /// <summary>是否随反馈附带最近的本地日志（已脱敏，只保存在反馈服务器）。没有日志来源时不显示该选项。</summary>
    [ObservableProperty] private bool _includeLogs = logs is not null;
    public bool CanAttachLogs => logs is not null;
    [ObservableProperty] private string _scenario = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _contact = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isSubmitting;
    /// <summary>这次提交因网站证书的日期没有通过检查而失败，且不能排除电脑时间不准：显示“打开时间设置”。</summary>
    [ObservableProperty] private bool _showTimeSettings;
    [ObservableProperty] private bool _hasSubmitted;
    [ObservableProperty] private string? _issueUrl;
    [ObservableProperty] private bool _isInitialized;
    private FeedbackSubmission? _attempt;
    /// <summary>
    /// 本次反馈使用的日志快照（编码后）：第一次预览或提交时读取一次，之后的预览、提交和重试都用这一份，
    /// 只有主动刷新才换。空字符串表示读取过但没有可用日志。取消勾选只是不发送，不清除快照。
    /// </summary>
    private string? _logs;
    /// <summary>快照开始读取的时间；旧草稿没有记录时为 null。</summary>
    private DateTimeOffset? _logsReadAt;
    private Task _logRead = Task.CompletedTask;
    /// <summary>正在读取日志。期间不能刷新，保证显示的和将要发送的始终是同一份。</summary>
    [ObservableProperty] private bool _isReadingLogs;
    /// <summary>快照来自以前打开的窗口（随草稿恢复），不含之后的日志，界面需要明显提示。</summary>
    [ObservableProperty] private bool _isLogSnapshotFromEarlierWindow;
    public bool CanEdit => IsInitialized && !IsSubmitting && !HasSubmitted;
    partial void OnIsInitializedChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); SubmitCommand.NotifyCanExecuteChanged(); }
    private bool CanSubmit() => CanEdit;
    partial void OnIsSubmittingChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); SubmitCommand.NotifyCanExecuteChanged(); NotifyLogsChanged(); }
    partial void OnHasSubmittedChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); SubmitCommand.NotifyCanExecuteChanged(); NotifyLogsChanged(); }
    partial void OnIsReadingLogsChanged(bool value) => NotifyLogsChanged();
    private void NotifyLogsChanged()
    {
        OnPropertyChanged(nameof(LogSnapshotText));
        RefreshLogSnapshotCommand.NotifyCanExecuteChanged();
    }

    /// <summary>主界面说明：将发送的日志是什么时候读取的。</summary>
    public string LogSnapshotText
    {
        get
        {
            if (IsReadingLogs) return "正在读取日志…";
            if (_logs is null) return "日志尚未读取：查看日志内容或提交时读取。";
            var time = _logsReadAt is { } at ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) : null;
            if (HasSubmitted) return _logs.Length == 0 ? "没有可附带的日志。" : time is null ? "已发送以前保存的日志。" : $"已发送 {time} 读取的日志。";
            if (IsLogSnapshotFromEarlierWindow)
            {
                var when = time is null ? "没有记录读取时间" : $"{time} 读取";
                return (_logs.Length == 0 ? $"注意：以前打开反馈窗口时没有可附带的日志（{when}）。" : $"注意：将发送以前保存的日志（{when}），不包含之后的内容。")
                    + "如果要反馈新的问题，请点“刷新日志”。";
            }
            return _logs.Length == 0 ? $"{time} 读取时没有可附带的日志。" : $"将发送 {time} 读取的日志，不包含之后的内容。";
        }
    }

    public async Task InitializeAsync()
    {
        try
        {
            var (saved, savedIncludeLogs, logsReadAt) = await drafts.LoadWithLogTimeAsync(); if (saved is null) return;
            _attempt = saved; Scenario = saved.Scenario; Description = saved.Description;
            Name = saved.Name ?? ""; Contact = saved.Contact ?? "";
            if (saved.Logs is not null && _logs is null && !IsReadingLogs)
            {
                _logs = saved.Logs; _logsReadAt = logsReadAt;
                IsLogSnapshotFromEarlierWindow = true;
            }
            // 恢复用户上次的勾选（取消勾选后重启不能又默认附带）；上次预览或提交时已固定的日志随草稿保留，原样发送。
            if (savedIncludeLogs is { } include) IncludeLogs = include && CanAttachLogs;
            else if (saved.Logs is not null) IncludeLogs = CanAttachLogs;
        }
        catch { Status = "未能读取上次草稿，可以重新填写。"; }
        finally { IsInitialized = true; NotifyLogsChanged(); }
    }
    private FeedbackSubmission Snapshot()
    {
        // 日志快照随草稿保存；文字、勾选或快照变化后换新编号，避免同一编号先后发出不同内容。
        var current = new FeedbackSubmission(_attempt?.FeedbackId ?? Guid.NewGuid(), Scenario, Description, Name, Contact,
            _attempt?.Version ?? AppVersion.DiagnosticVersion, IncludeLogs ? _logs : null);
        if (_attempt is not null && current != _attempt)
            current = current with { FeedbackId = Guid.NewGuid(), Version = AppVersion.DiagnosticVersion };
        return current;
    }
    public async Task SaveDraftAsync()
    {
        if (HasSubmitted || IsSubmitting) return;
        try { _attempt = Snapshot(); await SaveAsync(_attempt); }
        catch { Status = "草稿保存失败，请保留当前填写内容。"; }
    }
    /// <summary>将要发送的日志文本；第一次调用时读取并固定，提交时发送的就是这一份。没有日志时返回 null。</summary>
    public async Task<string?> PreviewLogsAsync() { await EnsureLogsAsync(); return CurrentLogText; }

    /// <summary>当前快照的文本；没有读取过或没有日志时为 null。</summary>
    public string? CurrentLogText => _logs is { } encoded && FeedbackLogPayload.TryDecode(encoded, out var text) ? text : null;

    /// <summary>用户主动刷新：重新读取日志并替换快照。提交中或已提交后不再更换，返回已发送的那一份。</summary>
    public async Task<string?> RefreshLogsAsync()
    {
        if (CanRefreshLogs) _logRead = ReadLogsAsync();
        return await PreviewLogsAsync();
    }

    public bool CanRefreshLogs => CanEdit && CanAttachLogs && !IsReadingLogs;
    [RelayCommand(CanExecute = nameof(CanRefreshLogs))]
    private async Task RefreshLogSnapshotAsync() => await RefreshLogsAsync();

    /// <summary>等待进行中的读取；还没有快照时读取一次。</summary>
    private Task EnsureLogsAsync() => !_logRead.IsCompleted ? _logRead : _logs is null ? _logRead = ReadLogsAsync() : Task.CompletedTask;

    private async Task ReadLogsAsync()
    {
        IsReadingLogs = true;
        // 记开始时间：快照一定包含此刻之前的日志，不会把漏掉的内容说成已包含。
        var startedAt = DateTimeOffset.Now;
        _logs = await CollectEncodedLogsAsync();
        _logsReadAt = startedAt;
        IsLogSnapshotFromEarlierWindow = false;
        IsReadingLogs = false;
    }

    private Task SaveAsync(FeedbackSubmission value) => drafts.SaveAsync(value, IncludeLogs, value.Logs is null ? null : _logsReadAt);

    private async Task<string> CollectEncodedLogsAsync()
    {
        // 空字符串表示“已尝试附带但没有可用日志”，与未勾选（null）区分，重试时不再重新收集。
        if (logs is null) return "";
        try { return await logs.CollectAsync() is { Length: > 0 } text ? FeedbackLogPayload.Encode(text) : ""; }
        catch (Exception ex)
        {
            // 日志读不到不影响文字反馈提交。
            Serilog.Log.Warning(ex, "收集反馈日志失败，本次只提交文字");
            return "";
        }
    }

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        var request = Snapshot(); var error = FeedbackValidation.Error(request);
        if (error is not null) { Status = error; return; }
        IsSubmitting = true; ShowTimeSettings = false; Status = "正在提交…";
        var saved = false;
        try
        {
            // 没有预览过就在这里读取并固定；日志变化时 Snapshot 会换一个从未发出过的编号，
            // 不会出现同一编号先后发出不同内容（服务端会按冲突拒绝）。
            if (IncludeLogs) { await EnsureLogsAsync(); request = Snapshot(); }
            _attempt = request; await SaveAsync(request); saved = true;
            var receipt = await client.SubmitAsync(request);
            HasSubmitted = true; IssueUrl = receipt.IssueUrl;
            Status = $"反馈已收到，编号 {receipt.FeedbackId.ToString()[..8]}。";
            try { await drafts.ClearAsync(); }
            catch { Status += " 本地草稿未能清理，重新提交仍会返回原回执。"; }
        }
        catch (Exception ex)
        {
            var certificateDate = saved ? CertificateDateError.Classify(ex) : CertificateDateProblem.None;
            ShowTimeSettings = certificateDate == CertificateDateProblem.Unconfirmed;
            Status = !saved ? "草稿保存失败，本次未提交，请保留当前填写内容。"
                : certificateDate != CertificateDateProblem.None ? "本次没有提交，内容已保留。" + TimeSettings.Hint(certificateDate)
                : ex is TaskCanceledException or HttpRequestException
                ? "暂时未能确认提交结果，内容已保留，请稍后重试。"
                : ex is InvalidOperationException ? ex.Message : "提交失败，内容已保留，请重试。";
        }
        finally { IsSubmitting = false; }
    }
}
