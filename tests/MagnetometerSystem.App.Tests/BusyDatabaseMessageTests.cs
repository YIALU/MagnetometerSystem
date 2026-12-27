using MagnetometerSystem.Core.Acquisition;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Dapper;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Services;
using MagnetometerSystem.Infrastructure.Update;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>另一个程序占着数据库时，设置、会话编辑和校准保存失败的说明，以及没有写入的设置之后如何保存。</summary>
public class BusyDatabaseMessageTests
{
    [Fact]
    public Task RefreshRateChangedWhileBusy_SaysWhy_StaysInEffect_AndIsSavedOnExit() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await RunningApp.StartAsync();
        var settings = app.Main.SettingsVM;
        using (app.OccupyDatabase())
        {
            settings.ChartRefreshRate = 60;
            await WaitForAsync(() => settings.IsStatusError);
            Assert.Contains("占用", settings.StatusMessage);
            Assert.DoesNotContain("磁盘空间", settings.StatusMessage);
            // 设置页显示的就是曲线正在使用的值；数据库里还是旧值。
            Assert.Equal(60, settings.ChartRefreshRate);
            Assert.Equal(60, app.Main.RealtimeChartVM.RefreshRate);
            Assert.Equal(30, (await app.Config.LoadSettingsAsync()).ChartRefreshRate);
        }
        await App.PrepareForExitAsync(app.Main, app.Config);
        Assert.Equal(60, (await app.Config.LoadSettingsAsync()).ChartRefreshRate);
    });

    [Fact]
    public Task UpdateChoicesChangedWhileBusy_SayWhy_AndAreSavedOnExit() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await RunningApp.StartAsync();
        var settings = app.Main.SettingsVM;
        using (app.OccupyDatabase())
        {
            settings.AutoCheckUpdateEnabled = false;
            settings.UpdateSource = UpdateSource.GitHub;
            // 另发一次同样的写入并等它结束：前面两项此时也已失败。
            await Assert.ThrowsAsync<SqliteException>(() => app.Preferences.SetPreferenceAsync("after", 1));
            await Task.Delay(500);
            Assert.Contains("占用", settings.AutoCheckNotice);
            Assert.Contains("占用", settings.UpdateSourceNotice);
            Assert.False(settings.IsStatusError); // 绘图刷新率没有改，不显示提示
        }
        await App.PrepareForExitAsync(app.Main, app.Config);
        Assert.Equal("GitHub", await app.Preferences.GetPreferenceAsync<string>(UpdateCoordinator.KeySource));
        Assert.False(await app.Preferences.GetPreferenceAsync<bool?>(UpdateCoordinator.KeyAutoCheck) ?? true, "关掉的“启动时检查”没有保存");
    });

    [Theory]
    [InlineData(1000, true)]
    [InlineData(640, false)]
    public Task UnsavedSettings_AreShownNextToEachSetting_AndSavedOnceTheDatabaseIsWritable(double width, bool byLiveSave) => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await RunningApp.StartAsync();
        var session = await app.Storage.StartSessionAsync("会话", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
        }, new ConnectionConfig());
        var settings = app.Main.SettingsVM;
        var view = new SettingsView { DataContext = settings };
        var window = new Window { Content = view, Width = width, Height = 900, Left = -10000, Top = -10000, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            await WpfTestHost.PumpAsync();
            using (app.OccupyDatabase())
            {
                settings.ChartRefreshRate = 60;
                settings.AutoCheckUpdateEnabled = false;
                settings.UpdateSource = UpdateSource.GitHub;
                // 另发一次同样的写入并等它结束：前面几项此时也已失败。
                await Assert.ThrowsAsync<SqliteException>(() => app.Preferences.SetPreferenceAsync("after", 1));
                await Task.Delay(500);
                window.UpdateLayout();

                var notices = Notices(view);
                Assert.Equal(3, notices.Count);
                double Top(FrameworkElement e) => e.TranslatePoint(new Point(), view).Y;
                var rate = Descendants<ComboBox>(view).Single(c => c.ItemsSource == (object)settings.RefreshRateOptions);
                var autoCheck = Descendants<ToggleButton>(view).Single(c => c.Content as string == "启动时检查");
                var source = Descendants<ComboBox>(view).Single(c => c.ItemsSource == (object)settings.UpdateSources);
                Assert.InRange(Top(notices[0]), Top(rate) - 5, Top(autoCheck) - 60);       // 仍在刷新率那一行
                Assert.InRange(Top(notices[1]), Top(autoCheck) + 5, Top(source) - 5);     // “启动时检查”下方
                Assert.InRange(Top(notices[2]), Top(source) + 5, Top(source) + 80);       // 更新平台下方
                Assert.All(notices, n =>
                {
                    Assert.Null(LayoutInformation.GetLayoutClip(n));
                    Assert.True(n.TranslatePoint(new Point(n.ActualWidth, 0), view).X <= view.ActualWidth, "提示超出了页面右侧");
                    Assert.Equal(TextTrimming.None, n.TextTrimming);
                    if (width >= 1000) Assert.True(n.ActualHeight < 30, $"常用宽度下应为一行：{n.Text}");
                });
            }
            // 没有退出，也没有再改这些设置：实时保存或另一项写入成功后补存。
            if (byLiveSave)
                await app.Storage.SaveReadingsAsync([new MagnetometerReading
                    { SessionId = session, Timestamp = DateTime.UtcNow, SensorType = SensorType.Generic, ChannelValues = [1] }]);
            else await app.Preferences.SetPreferenceAsync("other", 1);
            await WaitForAsync(() => Notices(view).Count == 0);
            Assert.Equal(60, (await app.Config.LoadSettingsAsync()).ChartRefreshRate);
            Assert.Equal("GitHub", await app.Preferences.GetPreferenceAsync<string>(UpdateCoordinator.KeySource));
            Assert.False(await app.Preferences.GetPreferenceAsync<bool?>(UpdateCoordinator.KeyAutoCheck));
        }
        finally { window.Close(); }
    });

    /// <summary>页面上看得见的占用提示，从上到下。</summary>
    private static List<TextBlock> Notices(FrameworkElement view) => Descendants<TextBlock>(view)
        .Where(t => t.IsVisible && t.Text.Contains("占用")).OrderBy(t => t.TranslatePoint(new Point(), view).Y).ToList();

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var inner in Descendants<T>(child)) yield return inner;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SessionEditFailure_IsExplainedWhenBusy_AndKeepsTheOriginalErrorOtherwise(bool busy) => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await RunningApp.StartAsync();
        await app.Storage.StartSessionAsync("原名称", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
        }, new ConnectionConfig());
        var sessions = app.Main.SessionListVM;
        await sessions.EnsureLoadedAsync();
        app.Dialogs.TextAnswer = "新内容";
        if (!busy)
            await app.ExecuteAsync("CREATE TRIGGER refuse BEFORE UPDATE ON sessions BEGIN SELECT RAISE(ABORT, 'disk failure'); END;");
        using (busy ? app.OccupyDatabase() : null)
        {
            await sessions.RenameSessionCommand.ExecuteAsync(sessions.Sessions.Single());
            await sessions.EditNotesCommand.ExecuteAsync(sessions.Sessions.Single());
        }
        Assert.Equal(2, app.Dialogs.Notifications.Count);
        Assert.StartsWith("新名称没有保存", app.Dialogs.Notifications[0].Message);
        Assert.StartsWith("备注没有保存", app.Dialogs.Notifications[1].Message);
        Assert.All(app.Dialogs.Notifications, n =>
        {
            if (busy)
            {
                Assert.Contains("占用", n.Message);
                Assert.DoesNotContain("SQLite", n.Message);
            }
            else Assert.Contains("disk failure", n.Message);
        });
    });

    [Fact]
    public Task CalibrationHistoryFailure_IsReportedWhileTheParametersAreSaved() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await RunningApp.StartAsync();
        var ortho = app.Main.OrthoCalibVM;
        ortho.CalculationResult = new OrthogonalityResult { Success = true, Parameters = new OrthogonalityParams { Unit = "nT" } };
        ortho.ProfileName = "探头";
        await app.ExecuteAsync("CREATE TRIGGER refuse BEFORE INSERT ON orthogonality_calibrations BEGIN SELECT RAISE(ABORT, 'disk failure'); END;");

        await ortho.SaveProfileCommand.ExecuteAsync(null);
        Assert.Equal("探头", Assert.Single(await app.Repository.GetOrthogonalityProfilesAsync()).Name);
        Assert.Contains("参数已保存，历史记录没有保存", ortho.SaveStatus);
        Assert.Contains("disk failure", ortho.SaveStatus);

        await app.ExecuteAsync("DROP TRIGGER refuse;");
        await ortho.SaveProfileCommand.ExecuteAsync(null);
        Assert.DoesNotContain("没有保存", ortho.SaveStatus);
    });

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var until = DateTime.UtcNow.AddSeconds(25); !condition() && DateTime.UtcNow < until;) await Task.Delay(20);
        Assert.True(condition(), "等待界面状态超时");
    }

    private sealed class RunningApp : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"busy-messages-{Guid.NewGuid():N}.db");
        public DataBus Bus { get; } = new();
        public FakeDialogService Dialogs { get; } = new();
        public AppConfigService Config { get; private set; } = null!;
        public UserPreferencesService Preferences { get; private set; } = null!;
        public SqliteStorageService Storage { get; private set; } = null!;
        public SqliteCalibrationRepository Repository { get; private set; } = null!;
        public MainViewModel Main { get; private set; } = null!;

        public static async Task<RunningApp> StartAsync()
        {
            var app = new RunningApp();
            var database = new DatabaseInitializer(app._path);
            await database.InitializeAsync();
            app.Config = new AppConfigService(database);
            app.Preferences = new UserPreferencesService(database);
            app.Storage = new SqliteStorageService(database, app.Bus);
            app.Repository = new SqliteCalibrationRepository(database);
            var corrector = new OrthogonalityCorrector();
            var updates = new UpdateCoordinator(new GiteeUpdateService(new UpdateOptions { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Portable }), app.Preferences);
            var engine = new AcquisitionEngine(app.Bus, app.Storage);
            app.Main = new MainViewModel(new ConnectionViewModel(new ConnectionFactory(), engine, app.Repository),
                new RealtimeChartViewModel(app.Bus, app.Preferences),
                new SessionListViewModel(app.Storage, new CsvExporter(app.Storage), engine, corrector, app.Repository, app.Dialogs),
                new HistoryPlaybackViewModel(app.Storage, app.Bus, corrector, app.Repository),
                new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(), app.Repository, app.Bus, app.Storage),
                new SensorCalibrationViewModel(app.Repository), new SettingsViewModel(app.Config, updates, database),
                new DeviceCommandViewModel(app.Bus, app.Config), app.Bus);
            await app.Main.SettingsVM.EnsureLoadedAsync();
            return app;
        }

        /// <summary>另一个程序占着数据库写锁，释放时回滚。</summary>
        public IDisposable OccupyDatabase()
        {
            var connection = new SqliteConnection($"Data Source={_path}");
            connection.Open();
            connection.BeginTransaction();
            return connection;
        }

        public async Task ExecuteAsync(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={_path}");
            connection.Open();
            await connection.ExecuteAsync(sql);
        }

        public async ValueTask DisposeAsync()
        {
            Main.OrthoCalibVM.Cleanup();
            Main.DeviceCommandVM.Dispose();
            Main.HistoryPlaybackVM.Dispose();
            Main.RealtimeChartVM.Dispose();
            Storage.Dispose();
            // 断言失败时可能还有排队的设置写入；等它们结束再删除，不用清理错误盖住断言。
            for (var until = DateTime.UtcNow.AddSeconds(10); ;)
            {
                SqliteConnection.ClearAllPools();
                try { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix); break; }
                catch (IOException) when (DateTime.UtcNow < until) { await Task.Delay(50); }
            }
        }
    }
}
