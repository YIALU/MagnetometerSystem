using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views.Dialogs;
using MagnetometerSystem.Core.Feedback;
using MagnetometerSystem.Infrastructure.Feedback;

namespace MagnetometerSystem.App.Tests;

public sealed class FeedbackUiTests
{
    [Fact]
    public Task AnonymousFormAllowsEmptyOptionalFieldsAndKeepsAcquisitionWindowEnabled() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-ui-" + Guid.NewGuid(), "draft.json");
        var client = new Client(); var vm = new FeedbackViewModel(client, new(path));
        var owner = new Window { Width = 200, Height = 200, Left = -10000, Top = -10000, ShowActivated = false };
        owner.Show();
        var dialog = new FeedbackDialog(vm) { Owner = owner, Left = -10000, Top = -10000, ShowActivated = false };
        try
        {
            dialog.Show(); await WpfTestHost.PumpAsync();
            ((TextBox)dialog.FindName("ScenarioInput")).Text = "串口采集后导出";
            ((TextBox)dialog.FindName("DescriptionInput")).Text = "希望导出时保留更多小数位";
            await WpfTestHost.PumpAsync();
            Assert.True(owner.IsEnabled); Assert.True(vm.CanEdit);
            dialog.Width = dialog.MinWidth; dialog.Height = dialog.MinHeight;
            await WpfTestHost.PumpAsync();
            ((ScrollViewer)((Grid)dialog.Content).Children[0]).ScrollToEnd();
            await WpfTestHost.PumpAsync();
            SaveScreenshot((FrameworkElement)dialog.Content);
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.True(vm.HasSubmitted); Assert.False(vm.CanEdit);
            Assert.True(string.IsNullOrEmpty(client.Last!.Name)); Assert.True(string.IsNullOrEmpty(client.Last.Contact));
            Assert.False(File.Exists(path)); Assert.Contains("反馈已收到", vm.Status);
        }
        finally { dialog.Close(); await WpfTestHost.PumpAsync(); owner.Close(); if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task LostResponseRestartAndRetryPreserveIdAndPrivateFields() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-retry-" + Guid.NewGuid(), "draft.json");
        try
        {
            var client = new Client { Fail = true }; var first = new FeedbackViewModel(client, new(path)); await first.InitializeAsync();
            first.Scenario = "连接后显示曲线"; first.Description = "想增加快捷键"; first.Name = "用户"; first.Contact = "example@example.invalid";
            await first.SubmitCommand.ExecuteAsync(null); var id = client.Last!.FeedbackId;
            Assert.False(first.HasSubmitted); Assert.True(File.Exists(path));
            client.Fail = false;
            var restarted = new FeedbackViewModel(client, new(path)); await restarted.InitializeAsync();
            Assert.Equal(first.Contact, restarted.Contact); await restarted.SubmitCommand.ExecuteAsync(null);
            Assert.Equal(id, client.Last!.FeedbackId); Assert.True(restarted.HasSubmitted);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task CertificateDateFailureExplainsBothCausesAndOffersTimeSettings() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-certificate-" + Guid.NewGuid(), "draft.json");
        var client = new Client { Error = ClockFailureTests.CertificateDate() }; var vm = new FeedbackViewModel(client, new(path));
        var dialog = new FeedbackDialog(vm) { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            dialog.Show(); await WpfTestHost.PumpAsync();
            var button = (Button)dialog.FindName("TimeSettingsButton");
            Assert.False(button.IsVisible);
            vm.Scenario = "采集"; vm.Description = "问题";
            await vm.SubmitCommand.ExecuteAsync(null); await WpfTestHost.PumpAsync();
            ClockFailureTests.AssertExplained(vm.Status);
            Assert.Contains("没有提交，内容已保留", vm.Status);
            Assert.True(File.Exists(path)); Assert.True(vm.CanEdit);
            ClockFailureTests.AssertOpensTimeSettings(button);

            client.Error = ClockFailureTests.ConfirmedCertificateDate();
            await vm.SubmitCommand.ExecuteAsync(null); await WpfTestHost.PumpAsync();
            ClockFailureTests.AssertAsksToRetryLater(vm.Status, button);
            Assert.Contains("没有提交，内容已保留", vm.Status);

            client.Error = new HttpRequestException("lost response"); // 换成别的原因后不再这样说
            await vm.SubmitCommand.ExecuteAsync(null); await WpfTestHost.PumpAsync();
            Assert.Contains("暂时未能确认提交结果", vm.Status); Assert.False(button.IsVisible);
        }
        finally { await CloseAndDeleteAsync(dialog, path); }
    });

    [Fact]
    public Task RequiredFieldsRejectEmptySubmissionWithoutCallingNetwork() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-validation-" + Guid.NewGuid(), "draft.json");
        var client = new Client(); var vm = new FeedbackViewModel(client, new(path)); await vm.InitializeAsync();
        await vm.SubmitCommand.ExecuteAsync(null); Assert.Null(client.Last); Assert.Contains("使用场景", vm.Status);
    });

    private static void SaveScreenshot(FrameworkElement root)
    {
        var directory = Environment.GetEnvironmentVariable("MAGNETOMETER_TEST_SCREENSHOTS"); if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory); root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual(); using (var context = visual.RenderOpen())
        { var rect = new Rect(0, 0, root.ActualWidth, root.ActualHeight); context.DrawRectangle(Brushes.White, null, rect); context.DrawRectangle(new VisualBrush(root), null, rect); }
        bitmap.Render(visual); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, "feedback-dialog.png")); encoder.Save(file);
    }
    [Fact]
    public Task DraftSaveFailureDoesNotSubmitOrClaimDurableSuccess() => WpfTestHost.RunAsync(async () =>
    {
        var blockingFile = Path.GetTempFileName();
        try
        {
            var client = new Client(); var vm = new FeedbackViewModel(client, new(Path.Combine(blockingFile, "draft.json")));
            await vm.InitializeAsync(); vm.Scenario = "连接"; vm.Description = "问题";
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.Null(client.Last); Assert.False(vm.HasSubmitted); Assert.Contains("本次未提交", vm.Status);
        }
        finally { File.Delete(blockingFile); }
    });
    [Fact]
    public Task AttachedLogsAreFixedOnFirstSubmitAndResentUnchangedAfterRestart() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-logs-" + Guid.NewGuid(), "draft.json");
        try
        {
            var logs = new LogSource("第一次读取的日志");
            var client = new Client { Fail = true }; var first = new FeedbackViewModel(client, new(path), logs); await first.InitializeAsync();
            Assert.True(first.IncludeLogs);
            first.Scenario = "长时间采集"; first.Description = "断开后数据少了"; await first.SaveDraftAsync();
            await first.SubmitCommand.ExecuteAsync(null);
            var sent = client.Last!;
            Assert.True(FeedbackLogPayload.TryDecode(sent.Logs!, out var text)); Assert.Equal("第一次读取的日志", text);

            logs.Text = "之后又写入的日志"; client.Fail = false;
            var restarted = new FeedbackViewModel(client, new(path), logs); await restarted.InitializeAsync();
            Assert.True(restarted.IncludeLogs);
            Assert.Equal("第一次读取的日志", await restarted.PreviewLogsAsync());
            await restarted.SubmitCommand.ExecuteAsync(null);
            Assert.True(restarted.HasSubmitted);
            Assert.Equal(sent, client.Last);
            Assert.Equal(1, logs.Calls);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task OptOutSurvivesRestartAndRetrySendsNoLogs() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-optout-" + Guid.NewGuid(), "draft.json");
        try
        {
            var logs = new LogSource("不应发送");
            var client = new Client { Fail = true }; var first = new FeedbackViewModel(client, new(path), logs); await first.InitializeAsync();
            first.IncludeLogs = false; first.Scenario = "采集"; first.Description = "结果不明";
            await first.SubmitCommand.ExecuteAsync(null);
            var sent = client.Last!; Assert.Null(sent.Logs);

            client.Fail = false;
            var restarted = new FeedbackViewModel(client, new(path), logs); await restarted.InitializeAsync();
            Assert.False(restarted.IncludeLogs);
            await restarted.SubmitCommand.ExecuteAsync(null);
            Assert.Equal(sent, client.Last); Assert.Equal(0, logs.Calls);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task UncheckedOrUnavailableLogsStillSubmitText() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-nologs-" + Guid.NewGuid(), "draft.json");
        var owner = new Window { Width = 200, Height = 200, Left = -10000, Top = -10000, ShowActivated = false };
        try
        {
            var client = new Client(); var vm = new FeedbackViewModel(client, new(path), new LogSource("不应发送"));
            owner.Show();
            var dialog = new FeedbackDialog(vm) { Owner = owner, Left = -10000, Top = -10000, ShowActivated = false };
            dialog.Show(); await WpfTestHost.PumpAsync();
            var checkbox = (CheckBox)dialog.FindName("IncludeLogsInput");
            Assert.True(checkbox.IsVisible); Assert.True(checkbox.IsChecked);
            checkbox.IsChecked = false; vm.Scenario = "导出"; vm.Description = "问题";
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.Null(client.Last!.Logs); Assert.True(vm.HasSubmitted);
            dialog.Close(); await WpfTestHost.PumpAsync();

            var failing = new FeedbackViewModel(client, new(path), new LogSource(null) { Fail = true }); await failing.InitializeAsync();
            failing.Scenario = "导出"; failing.Description = "日志读不到";
            await failing.SubmitCommand.ExecuteAsync(null);
            Assert.True(failing.HasSubmitted); Assert.Equal("", client.Last!.Logs);

            var withoutSource = new FeedbackViewModel(client, new(path)); await withoutSource.InitializeAsync();
            Assert.False(withoutSource.CanAttachLogs); Assert.False(withoutSource.IncludeLogs);
        }
        finally { owner.Close(); if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    /// <summary>模拟客户端实际收到的附件：解压后的原始 UTF-8 字节。</summary>
    private static byte[] ReceivedLogBytes(FeedbackSubmission submission)
    {
        using var gzip = new System.IO.Compression.GZipStream(new MemoryStream(Convert.FromBase64String(submission.Logs!)),
            System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>每次读取都返回不同内容，模拟采集期间日志持续增长。</summary>
    private sealed class GrowingLogSource : IFeedbackLogSource
    {
        public int Calls { get; private set; }
        public Task<string?> CollectAsync(CancellationToken ct = default) => Task.FromResult<string?>($"快照 snapshot-{++Calls}\r\n");
    }

    [Fact]
    public Task SubmitEditRetryAndRestartSendExactlyThePreviewedLogBytes() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-preview-" + Guid.NewGuid(), "draft.json");
        try
        {
            var logs = new GrowingLogSource();
            var client = new Client { Fail = true }; var vm = new FeedbackViewModel(client, new(path), logs); await vm.InitializeAsync();
            vm.Scenario = "长时间采集"; vm.Description = "断开后数据少了";
            var previewed = System.Text.Encoding.UTF8.GetBytes((await vm.PreviewLogsAsync())!);
            Assert.Equal("快照 snapshot-1\r\n"u8.ToArray(), previewed);

            // 预览后继续填写、自动保存草稿，再提交：发送的仍是预览过的字节。
            vm.Description += "，约 200 条"; await vm.SaveDraftAsync();
            await vm.SubmitCommand.ExecuteAsync(null);
            var first = client.Last!;
            Assert.Equal(previewed, ReceivedLogBytes(first));

            // 未改内容重试：编号和字节都不变。
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.Equal(first, client.Last);

            // 改了文字换新编号，但日志仍是用户看过的那份。
            vm.Description += "。补充说明";
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.NotEqual(first.FeedbackId, client.Last!.FeedbackId);
            Assert.Equal(previewed, ReceivedLogBytes(client.Last));
            var second = client.Last;

            client.Fail = false;
            var restarted = new FeedbackViewModel(client, new(path), logs); await restarted.InitializeAsync();
            await restarted.SubmitCommand.ExecuteAsync(null);
            Assert.True(restarted.HasSubmitted);
            Assert.Equal(second, client.Last);
            Assert.Equal(1, logs.Calls);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task PreviewClosedWithoutSubmittingIsStillWhatTheNextWindowSends() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-preview-close-" + Guid.NewGuid(), "draft.json");
        try
        {
            var logs = new GrowingLogSource(); var client = new Client();
            var vm = new FeedbackViewModel(client, new(path), logs); await vm.InitializeAsync();
            vm.Scenario = "导出"; vm.Description = "问题"; var previewed = await vm.PreviewLogsAsync(); await vm.SaveDraftAsync();
            var reopened = new FeedbackViewModel(client, new(path), logs); await reopened.InitializeAsync();
            reopened.Description = "问题，补充";
            await reopened.SubmitCommand.ExecuteAsync(null);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(previewed!), ReceivedLogBytes(client.Last!));
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task RefreshShowsNewLogsAndUncheckingSendsNone() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-refresh-" + Guid.NewGuid(), "draft.json");
        try
        {
            var logs = new GrowingLogSource(); var client = new Client { Fail = true };
            var vm = new FeedbackViewModel(client, new(path), logs); await vm.InitializeAsync();
            vm.Scenario = "采集"; vm.Description = "结果不明";
            Assert.Equal("快照 snapshot-1\r\n", await vm.PreviewLogsAsync());
            // 再次打开预览仍是同一份，只有主动刷新才换。
            Assert.Equal("快照 snapshot-1\r\n", await vm.PreviewLogsAsync());
            await vm.SubmitCommand.ExecuteAsync(null); var beforeRefresh = client.Last!;
            Assert.Equal("快照 snapshot-2\r\n", await vm.RefreshLogsAsync());
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.Equal("快照 snapshot-2\r\n"u8.ToArray(), ReceivedLogBytes(client.Last!));
            // 换了日志必须换编号，服务端才不会按“同编号不同内容”拒绝。
            Assert.NotEqual(beforeRefresh.FeedbackId, client.Last!.FeedbackId);

            vm.IncludeLogs = false; client.Fail = false;
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.True(vm.HasSubmitted); Assert.Null(client.Last!.Logs);
            // 已提交后预览窗口的刷新不再读取新日志。
            await vm.RefreshLogsAsync();
            Assert.Equal(2, logs.Calls);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task PreviewThatFoundNoLogsDoesNotAttachLaterOnes() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-empty-" + Guid.NewGuid(), "draft.json");
        try
        {
            var logs = new LogSource(null); var client = new Client();
            var vm = new FeedbackViewModel(client, new(path), logs); await vm.InitializeAsync();
            vm.Scenario = "采集"; vm.Description = "问题";
            Assert.True(string.IsNullOrEmpty(await vm.PreviewLogsAsync()));
            logs.Text = "预览之后才出现的日志";
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.Equal("", client.Last!.Logs);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task PreviewWindowRefreshButtonUpdatesTextAndSubmittedLogs() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-preview-ui-" + Guid.NewGuid(), "draft.json");
        var client = new Client(); var vm = new FeedbackViewModel(client, new(path), new GrowingLogSource());
        var dialog = new FeedbackDialog(vm) { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            dialog.Show(); await WpfTestHost.PumpAsync();
            vm.Scenario = "采集"; vm.Description = "问题";
            var link = (System.Windows.Documents.Hyperlink)dialog.FindName("PreviewLogsLink");
            link.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent)); await WpfTestHost.PumpAsync();
            var preview = Assert.Single(dialog.OwnedWindows.Cast<Window>());
            var text = Assert.Single(LogicalDescendants(preview).OfType<TextBox>());
            Assert.Equal("快照 snapshot-1\r\n", text.Text);
            // 重复点击不再开第二个窗口，避免两个窗口显示不同内容。
            link.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent)); await WpfTestHost.PumpAsync();
            Assert.Single(dialog.OwnedWindows.Cast<Window>());
            var refresh = Assert.Single(LogicalDescendants(preview).OfType<Button>());
            refresh.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await WpfTestHost.PumpAsync();
            Assert.Equal("快照 snapshot-2\r\n", text.Text);
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(text.Text), ReceivedLogBytes(client.Last!));
        }
        finally { await CloseAndDeleteAsync(dialog, path); }
    });

    [Fact]
    public Task RefreshIsDisabledUntilTheFirstPreviewReadCompletes() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-preview-slow-" + Guid.NewGuid(), "draft.json");
        var logs = new PendingLogSource(); var vm = new FeedbackViewModel(new Client(), new(path), logs);
        var dialog = new FeedbackDialog(vm) { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            dialog.Show(); await WpfTestHost.PumpAsync();
            var link = (System.Windows.Documents.Hyperlink)dialog.FindName("PreviewLogsLink");
            link.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent)); await WpfTestHost.PumpAsync();
            var preview = Assert.Single(dialog.OwnedWindows.Cast<Window>());
            var refresh = Assert.Single(LogicalDescendants(preview).OfType<Button>());
            Assert.False(refresh.IsEnabled);
            logs.Pending.SetResult("第一次读取"); await WpfTestHost.PumpAsync();
            Assert.Equal("第一次读取", Assert.Single(LogicalDescendants(preview).OfType<TextBox>()).Text);
            Assert.True(refresh.IsEnabled);
        }
        finally { await CloseAndDeleteAsync(dialog, path); }
    });

    /// <summary>窗口关闭前会先在后台保存草稿，保存完才真正关闭；等它关闭后再删除临时目录。</summary>
    private static async Task CloseAndDeleteAsync(Window dialog, string path)
    {
        dialog.Close();
        for (var until = DateTime.UtcNow.AddSeconds(10); dialog.IsVisible && DateTime.UtcNow < until;) await Task.Delay(20);
        await WpfTestHost.PumpAsync();
        if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    private static readonly DateTimeOffset Yesterday = new(2026, 12, 24, 9, 30, 15, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 24, 9, 30, 15)));

    /// <summary>昨天留下的草稿：日志已固定。readAt 为 null 时等同没有记录读取时间的旧草稿。</summary>
    private static Task SaveOldDraftAsync(string path, string text, DateTimeOffset? readAt) => new FeedbackDraftStore(path).SaveAsync(
        new FeedbackSubmission(Guid.NewGuid(), "采集", "昨天的问题", "", "", "0.0.0", FeedbackLogPayload.Encode(text)), true, readAt);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReopenedWindowWarnsAboutOldLogsOnTheMainFormAndSendsThemUnlessRefreshed(bool refresh) => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-old-" + Guid.NewGuid(), "draft.json");
        await SaveOldDraftAsync(path, "昨天的日志", Yesterday);
        var client = new Client(); var vm = new FeedbackViewModel(client, new(path), new LogSource("今天的日志"));
        var dialog = new FeedbackDialog(vm) { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            dialog.Show(); await WpfTestHost.PumpAsync();
            // 窗口最小时提示也必须在可见范围内，不能要滚动才看到。
            dialog.Width = dialog.MinWidth; dialog.Height = dialog.MinHeight; await WpfTestHost.PumpAsync();
            var status = Assert.IsType<TextBlock>(dialog.FindName("LogSnapshotStatus"));
            var button = Assert.IsType<Button>(dialog.FindName("RefreshLogsButton"));
            Assert.True(status.IsVisible); Assert.True(button.IsVisible); Assert.True(button.IsEnabled);
            var root = (FrameworkElement)dialog.Content;
            Assert.True(status.TransformToAncestor(root).TransformBounds(new Rect(status.RenderSize)).Bottom <= root.ActualHeight);
            Assert.True(vm.IsLogSnapshotFromEarlierWindow);
            Assert.Contains("以前", status.Text); Assert.Contains("2026-12-24 09:30:15", status.Text);

            // 改文字不会自动换日志，提示也不消失。
            vm.Description = "今天的另一个问题"; await vm.SaveDraftAsync();
            Assert.True(vm.IsLogSnapshotFromEarlierWindow);
            Assert.Contains("2026-12-24 09:30:15", status.Text);

            if (refresh)
            {
                button.Command.Execute(button.CommandParameter); await WpfTestHost.PumpAsync();
                Assert.False(vm.IsLogSnapshotFromEarlierWindow);
                Assert.DoesNotContain("以前", status.Text); Assert.DoesNotContain("2026-12-24 09:30:15", status.Text);
            }
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(refresh ? "今天的日志" : "昨天的日志"), ReceivedLogBytes(client.Last!));
            Assert.False(button.IsEnabled);
        }
        finally { await CloseAndDeleteAsync(dialog, path); }
    });

    [Fact]
    public Task OldDraftWithoutReadTimeSaysItWasSavedEarlier() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-notime-" + Guid.NewGuid(), "draft.json");
        try
        {
            await SaveOldDraftAsync(path, "旧日志", null);
            var vm = new FeedbackViewModel(new Client(), new(path), new LogSource("新日志")); await vm.InitializeAsync();
            Assert.True(vm.IsLogSnapshotFromEarlierWindow);
            Assert.Contains("以前保存的日志", vm.LogSnapshotText);
            Assert.Contains("没有记录读取时间", vm.LogSnapshotText);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task ReadTimeSurvivesRestartAndStatusFollowsSnapshot() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-time-" + Guid.NewGuid(), "draft.json");
        try
        {
            var client = new Client { Fail = true };
            var first = new FeedbackViewModel(client, new(path), new GrowingLogSource()); await first.InitializeAsync();
            Assert.Contains("提交时读取", first.LogSnapshotText);
            first.Scenario = "采集"; first.Description = "问题";
            await first.SubmitCommand.ExecuteAsync(null); // 没有预览过，提交失败
            var time = System.Text.RegularExpressions.Regex.Match(first.LogSnapshotText, @"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d").Value;
            Assert.NotEqual("", time); Assert.False(first.IsLogSnapshotFromEarlierWindow);

            var reopened = new FeedbackViewModel(client, new(path), new GrowingLogSource()); await reopened.InitializeAsync();
            Assert.True(reopened.IsLogSnapshotFromEarlierWindow);
            Assert.Contains(time, reopened.LogSnapshotText);
            // 再经一次自动保存和重开，读取时间仍是原来的。
            reopened.Description = "改过的文字"; await reopened.SaveDraftAsync();
            var again = new FeedbackViewModel(client, new(path), new GrowingLogSource()); await again.InitializeAsync();
            Assert.Contains(time, again.LogSnapshotText);
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    });

    [Fact]
    public Task RefreshOnTheMainFormAlsoUpdatesAnOpenPreview() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "feedback-both-" + Guid.NewGuid(), "draft.json");
        var client = new Client(); var vm = new FeedbackViewModel(client, new(path), new GrowingLogSource());
        var dialog = new FeedbackDialog(vm) { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            dialog.Show(); await WpfTestHost.PumpAsync(); vm.Scenario = "采集"; vm.Description = "问题";
            ((System.Windows.Documents.Hyperlink)dialog.FindName("PreviewLogsLink")).RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
            await WpfTestHost.PumpAsync();
            var text = Assert.Single(LogicalDescendants(Assert.Single(dialog.OwnedWindows.Cast<Window>())).OfType<TextBox>());
            Assert.Equal("快照 snapshot-1\r\n", text.Text);
            var button = Assert.IsType<Button>(dialog.FindName("RefreshLogsButton"));
            button.Command.Execute(button.CommandParameter); await WpfTestHost.PumpAsync();
            Assert.Equal("快照 snapshot-2\r\n", text.Text);
            await vm.SubmitCommand.ExecuteAsync(null);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(text.Text), ReceivedLogBytes(client.Last!));
        }
        finally { await CloseAndDeleteAsync(dialog, path); }
    });

    private sealed class PendingLogSource : IFeedbackLogSource
    {
        public TaskCompletionSource<string?> Pending { get; } = new();
        public Task<string?> CollectAsync(CancellationToken ct = default) => Pending.Task;
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in LogicalDescendants(child)) yield return nested;
        }
    }

    private sealed class LogSource(string? text) : IFeedbackLogSource
    {
        public string? Text { get; set; } = text; public bool Fail { get; set; } public int Calls { get; private set; }
        public Task<string?> CollectAsync(CancellationToken ct = default)
        { Calls++; return Fail ? Task.FromException<string?>(new IOException("locked")) : Task.FromResult(Text); }
    }
    private sealed class Client : IFeedbackClient
    {
        public FeedbackSubmission? Last { get; private set; } public bool Fail { get; set; } public Exception? Error { get; set; }
        public Task<FeedbackReceipt> SubmitAsync(FeedbackSubmission submission, CancellationToken ct = default)
        { Last = submission; return Error is { } error ? Task.FromException<FeedbackReceipt>(error) : Fail ? Task.FromException<FeedbackReceipt>(new HttpRequestException("lost response")) : Task.FromResult(new FeedbackReceipt(submission.FeedbackId, "pending")); }
    }
}
