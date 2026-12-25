using CommunityToolkit.Mvvm.ComponentModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.Core.Feedback;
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
    [ObservableProperty] private bool _hasSubmitted;
    [ObservableProperty] private string? _issueUrl;
    [ObservableProperty] private bool _isInitialized;
    private FeedbackSubmission? _attempt;
    /// <summary>
    /// 本次反馈使用的日志快照（编码后）：第一次预览或提交时读取一次，之后的预览、提交和重试都用这一份，
    /// 只有主动刷新才换。空字符串表示读取过但没有可用日志。取消勾选只是不发送，不清除快照。
    /// </summary>
    private Task<string>? _logSnapshot;
    public bool CanEdit => IsInitialized && !IsSubmitting && !HasSubmitted;
    partial void OnIsInitializedChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); SubmitCommand.NotifyCanExecuteChanged(); }
    private bool CanSubmit() => CanEdit;
    public string LogSnapshotText => "";
    public bool IsLogSnapshotFromEarlierWindow => false;
    partial void OnIsSubmittingChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); SubmitCommand.NotifyCanExecuteChanged(); }
    partial void OnHasSubmittedChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); SubmitCommand.NotifyCanExecuteChanged(); }

    public async Task InitializeAsync()
    {
        try
        {
            var (saved, savedIncludeLogs) = await drafts.LoadDraftAsync(); if (saved is null) return;
            _attempt = saved; Scenario = saved.Scenario; Description = saved.Description;
            Name = saved.Name ?? ""; Contact = saved.Contact ?? "";
            if (saved.Logs is not null) _logSnapshot ??= Task.FromResult(saved.Logs);
            // 恢复用户上次的勾选（取消勾选后重启不能又默认附带）；上次预览或提交时已固定的日志随草稿保留，原样发送。
            if (savedIncludeLogs is { } include) IncludeLogs = include && CanAttachLogs;
            else if (saved.Logs is not null) IncludeLogs = CanAttachLogs;
        }
        catch { Status = "未能读取上次草稿，可以重新填写。"; }
        finally { IsInitialized = true; }
    }
    private FeedbackSubmission Snapshot()
    {
        // 日志快照随草稿保存；文字、勾选或快照变化后换新编号，避免同一编号先后发出不同内容。
        var logSnapshot = _logSnapshot is { IsCompletedSuccessfully: true } done ? done.Result : null;
        var current = new FeedbackSubmission(_attempt?.FeedbackId ?? Guid.NewGuid(), Scenario, Description, Name, Contact,
            _attempt?.Version ?? AppVersion.DiagnosticVersion, IncludeLogs ? logSnapshot : null);
        if (_attempt is not null && current != _attempt)
            current = current with { FeedbackId = Guid.NewGuid(), Version = AppVersion.DiagnosticVersion };
        return current;
    }
    public async Task SaveDraftAsync()
    {
        if (HasSubmitted || IsSubmitting) return;
        try { _attempt = Snapshot(); await drafts.SaveAsync(_attempt, IncludeLogs); }
        catch { Status = "草稿保存失败，请保留当前填写内容。"; }
    }
    /// <summary>将要发送的日志文本；第一次调用时读取并固定，提交时发送的就是这一份。没有日志时返回 null。</summary>
    public async Task<string?> PreviewLogsAsync() =>
        FeedbackLogPayload.TryDecode(await (_logSnapshot ??= CollectEncodedLogsAsync()), out var text) ? text : null;

    /// <summary>用户主动刷新：重新读取日志并替换快照。提交中或已提交后不再更换，返回已发送的那一份。</summary>
    public Task<string?> RefreshLogsAsync()
    {
        if (CanEdit) _logSnapshot = CollectEncodedLogsAsync();
        return PreviewLogsAsync();
    }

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
        IsSubmitting = true; Status = "正在提交…";
        var saved = false;
        try
        {
            // 没有预览过就在这里读取并固定；同时换一个从未发出过的编号，
            // 不会出现同一编号先后发出不同内容（服务端会按冲突拒绝）。
            if (IncludeLogs && request.Logs is null)
                request = request with { FeedbackId = Guid.NewGuid(), Logs = await (_logSnapshot ??= CollectEncodedLogsAsync()) };
            _attempt = request; await drafts.SaveAsync(request, IncludeLogs); saved = true;
            var receipt = await client.SubmitAsync(request);
            HasSubmitted = true; IssueUrl = receipt.IssueUrl;
            Status = $"反馈已收到，编号 {receipt.FeedbackId.ToString()[..8]}。";
            try { await drafts.ClearAsync(); }
            catch { Status += " 本地草稿未能清理，重新提交仍会返回原回执。"; }
        }
        catch (Exception ex)
        {
            Status = !saved ? "草稿保存失败，本次未提交，请保留当前填写内容。" : ex is TaskCanceledException or HttpRequestException
                ? "暂时未能确认提交结果，内容已保留，请稍后重试。"
                : ex is InvalidOperationException ? ex.Message : "提交失败，内容已保留，请重试。";
        }
        finally { IsSubmitting = false; }
    }
}
