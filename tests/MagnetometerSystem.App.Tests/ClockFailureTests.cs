using System.IO;
using System.Net.Http;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Controls;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.Views.Dialogs;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Serilog;

namespace MagnetometerSystem.App.Tests;

/// <summary>网站证书的日期没有通过检查时，检查更新和下载更新的说明与“打开时间设置”按钮；以及时长和本次日志文件的记录。</summary>
public class ClockFailureTests
{
    internal static HttpRequestException CertificateDate() => new("The SSL connection could not be established, see inner exception.",
        new AuthenticationException("The remote certificate is invalid because of errors in the certificate chain: NotTimeValid"));

    /// <summary>两种可能都写明，不让用户去查网络。</summary>
    internal static void AssertExplained(string text)
    {
        Assert.Contains("可能是电脑的日期、时间或时区不对", text);
        Assert.Contains("也可能是网站证书已过期", text);
        Assert.DoesNotContain("网络", text);
    }

    internal static Exception ConfirmedCertificateDate() => new Infrastructure.Security.ConfirmedCertificateDateException("example.invalid", CertificateDate());

    /// <summary>已核对过时间：不让用户去改电脑时间，也不断定是网站还是代理的问题。</summary>
    internal static void AssertAsksToRetryLater(string text, Button timeSettings)
    {
        Assert.Contains("可能是网站的问题，也可能是网络代理的问题。请稍后重试", text);
        Assert.DoesNotContain("电脑", text);
        Assert.False(timeSettings.IsVisible);
    }

    internal static void AssertOpensTimeSettings(Button button)
    {
        Assert.True(button.IsVisible);
        Assert.Equal("打开时间设置", button.Content);
        var launch = TimeSettings.Launch;
        var opened = new List<string>();
        TimeSettings.Launch = opened.Add;
        try { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
        finally { TimeSettings.Launch = launch; }
        Assert.Equal(["ms-settings:dateandtime"], opened);
    }

    [Fact]
    public Task CheckingForUpdates_ExplainsTheCertificateDate() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"clock-about-{Guid.NewGuid():N}.db");
        var database = new DatabaseInitializer(path); await database.InitializeAsync();
        var service = new FailingService();
        var dialog = new AboutDialog(new UpdateCoordinator(service, new UserPreferencesService(database)))
        { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            dialog.Show(); await WpfTestHost.PumpAsync();
            var status = (TextBlock)dialog.FindName("UpdateStatusText");
            var button = (Button)dialog.FindName("TimeSettingsButton");
            var check = (Button)dialog.FindName("CheckUpdateButton");
            Assert.False(button.IsVisible);
            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => check.IsEnabled);
            await WpfTestHost.PumpAsync();
            AssertExplained(status.Text);
            AssertOpensTimeSettings(button);
            // 固定大小的窗口里，说明和按钮都没有把上面的版本信息挤掉。
            dialog.UpdateLayout();
            var github = (FrameworkElement)((System.Windows.Documents.Hyperlink)dialog.FindName("GitHubLink")).Parent;
            var root = (FrameworkElement)dialog.Content;
            Assert.True(github.TranslatePoint(new Point(0, github.ActualHeight), root).Y <= status.TranslatePoint(new Point(0, 0), root).Y);
            Assert.True(button.TranslatePoint(new Point(0, button.ActualHeight), root).Y <= check.TranslatePoint(new Point(0, 0), root).Y);
            UpdateSourceUiTests.SaveScreenshot(root, "about-certificate-date.png");

            service.Result = service.Result with { CertificateDate = CertificateDateProblem.Confirmed };
            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => check.IsEnabled);
            AssertAsksToRetryLater(status.Text, button);

            service.Result = UpdateCheckResult.UpToDate();
            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => check.IsEnabled);
            Assert.False(button.IsVisible);
        }
        finally
        {
            dialog.Close();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    });

    [Theory]
    [InlineData(CertificateDateProblem.Unconfirmed)]
    [InlineData(CertificateDateProblem.Confirmed)]
    [InlineData(CertificateDateProblem.None)]
    public Task DownloadingAnUpdate_ExplainsTheCertificateDateOnlyWhenThatIsTheReason(CertificateDateProblem problem) => WpfTestHost.RunAsync(async () =>
    {
        var service = new FailingService
        { DownloadError = new InvalidDataException("无法获取 SHA256 校验文件", problem switch
        {
            CertificateDateProblem.Unconfirmed => CertificateDate(),
            CertificateDateProblem.Confirmed => ConfirmedCertificateDate(),
            _ => new HttpRequestException("offline")
        }) };
        var dialog = new UpdateDialog(service, new UpdateInfo
        {
            Version = "9.0.0", TagName = "v9.0.0", HtmlUrl = "https://example.invalid/release",
            DownloadUrl = "https://example.invalid/setup.exe", FileName = "setup.exe",
        }) { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            dialog.Show(); await WpfTestHost.PumpAsync();
            var update = (Button)dialog.FindName("UpdateButton");
            update.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => Equals(update.Content, "重试"));
            await WpfTestHost.PumpAsync();
            var status = ((TextBlock)dialog.FindName("StatusText")).Text;
            var button = (Button)dialog.FindName("TimeSettingsButton");
            if (problem == CertificateDateProblem.Confirmed) AssertAsksToRetryLater(status, button);
            else if (problem == CertificateDateProblem.Unconfirmed)
            {
                AssertExplained(status);
                AssertOpensTimeSettings(button);
                UpdateSourceUiTests.SaveScreenshot((FrameworkElement)dialog.Content, "update-certificate-date.png");
            }
            else
            {
                Assert.Contains("请检查网络连接", status);
                Assert.False(button.IsVisible);
            }
        }
        finally { dialog.Close(); }
    });

    [Theory]
    [InlineData(-8 * 3600, "-8:00:00")]
    [InlineData(-65, "-01:05")]
    [InlineData(0, "00:00")]
    [InlineData(65, "01:05")]
    [InlineData(30 * 3600 + 61, "30:01:01")]
    public void DurationKeepsItsSign(int seconds, string expected) => Assert.Equal(expected, DurationText.Format(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void LoggerReportsEveryFileItWroteInThisRun()
    {
        var directory = Path.Combine(Path.GetTempPath(), "run-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "app-20180101.log"), "以前运行的日志\n");
            var run = new RunLogFiles();
            using (var logger = new LoggerConfiguration().WriteTo.File(Path.Combine(directory, "app-.log"), rollingInterval: RollingInterval.Day,
                       fileSizeLimitBytes: 200, rollOnFileSizeLimit: true, hooks: run).CreateLogger())
                for (int i = 0; i < 10; i++) logger.Information("第 {Index} 行 {Padding}", i, new string('x', 100));
            var written = Directory.GetFiles(directory).Where(f => !f.EndsWith("app-20180101.log")).ToArray();
            Assert.True(written.Length > 1);
            Assert.Equal(written.Order(StringComparer.OrdinalIgnoreCase), run.Paths.Order(StringComparer.OrdinalIgnoreCase));
            Assert.Contains("第 9 行", File.ReadAllText(run.Paths[^1]));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); !condition(); await Task.Delay(10))
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "等待超时");
    }

    private sealed class FailingService : IUpdateService
    {
        public UpdateCheckResult Result { get; set; } = UpdateCheckResult.Failed("certificate") with { CertificateDate = CertificateDateProblem.Unconfirmed };
        public Exception DownloadError { get; init; } = new HttpRequestException("offline");
        public UpdateOptions Options { get; } = new() { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Portable };
        public Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default) => Task.FromResult(Result);
        public Task<string> DownloadAsync(UpdateInfo info, IProgress<DownloadProgress>? progress, CancellationToken ct = default) => Task.FromException<string>(DownloadError);
        public bool TryApplyUpdate(UpdateInfo info, string localFilePath) => throw new InvalidOperationException("should not install");
        public void OpenReleasePage(UpdateInfo? info = null) { }
        public void CleanupDownloads() { }
    }
}
