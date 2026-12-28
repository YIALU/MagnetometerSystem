using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Infrastructure.Recording;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views.Dialogs;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;
using AppSettings = MagnetometerSystem.Infrastructure.Configuration.AppSettings;

namespace MagnetometerSystem.App.Tests;

public partial class ShutdownUpdateTests
{
    [Fact]
    public Task AConnectionReportsOnlyItsActualDisconnection() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.DoesNotContain(fixture.Main.Events, e => e.Text == "已断开");
        await fixture.Main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Single(fixture.Main.Events, e => e.Text == "已断开");
        Assert.Single(fixture.Main.Events, e => e.Text.StartsWith("正在连接"));
        Assert.DoesNotContain(fixture.Main.Events, e => e.Text.StartsWith("连接中断"));
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public Task SaveStatusDistinguishesNormalBatchingFromSustainedOrLargeBacklogs(int count) => WpfTestHost.RunAsync(async () =>
    {
        var clock = new MagnetometerSystem.Tests.ManualClock();
        await using var fixture = await Fixture.CreateAsync(clock);
        var main = fixture.Main;
        await main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        var turn = fixture.Database.WriteTurns.Turn;
        await turn.WaitAsync();
        try
        {
            fixture.Connection.Feed(string.Concat(Enumerable.Repeat("1,2,3\n", count)));
            await WaitForAsync(() => main.SessionListVM.PendingReadingCount == count);
            if (count == 1)
            {
                Assert.Equal("正常", main.SaveStateText);
                Assert.Equal("自动保存中", main.SessionListVM.StorageStatus);
                clock.Advance(TimeSpan.FromSeconds(1));
            }
            await WaitForAsync(() => main.SaveStateText == "写入中");
            Assert.Equal("正在保存", main.SessionListVM.StorageStatus);
            Assert.Equal(count, main.SessionListVM.PendingReadingCount);
        }
        finally { turn.Release(); }
        await WaitForAsync(() => main.SessionListVM.PendingReadingCount == 0);
        Assert.Equal("正常", main.SaveStateText);
        await main.ConnectionVM.StopAcquisitionAsync();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UpdateWaitsForStorageAndSettingsBeforeInstallerAndHonorsCancellation(bool cancel) => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        var stopping = NewCompletion();
        var releaseStorage = NewCompletion();
        fixture.Bus.AcquisitionStopping += async () => { stopping.TrySetResult(); await releaseStorage.Task; };
        try
        {
            await fixture.Main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
            fixture.Connection.Feed("1,2,3\n");
            fixture.Connection.DisconnectFrame = "7,8,9\n";
            fixture.ClickUpdate();
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, fixture.Updates.ApplyCalls);
            Assert.False(fixture.Window.IsEnabled);
            Assert.False(fixture.Connection.IsConnected);
            releaseStorage.TrySetResult();
            await fixture.Settings.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, fixture.Updates.ApplyCalls);
            var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
            Assert.NotNull(session.EndedAt);
            var saved = await fixture.Storage.GetReadingsAsync(session.Id);
            Assert.Equal(2, saved.Count);
            Assert.Equal(7, saved[1].ChannelValues[0]);
            if (cancel) ((Button)fixture.Dialog.FindName("CancelDownloadButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            fixture.Settings.ReleaseSave.TrySetResult();
            await WaitForAsync(() => fixture.Window.IsEnabled);
            Assert.Equal(cancel ? 0 : 1, fixture.Updates.ApplyCalls);
            Assert.Contains(cancel ? "已取消" : "更新包已下载，但未能开始更新", fixture.Status);
            Assert.False(fixture.Main.ConnectionVM.IsAcquiring);
        }
        finally { releaseStorage.TrySetResult(); fixture.Settings.ReleaseSave.TrySetResult(); }
    });

    [Fact]
    public Task StorageFailureBlocksInstallerAndRetryCanFinishDespiteOldUiError() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        bool fail = true;
        fixture.Settings.ReleaseSave.TrySetResult();
        fixture.Bus.AcquisitionStopping += () => fail
            ? Task.FromException(new IOException("测试落库失败")) : Task.CompletedTask;
        try
        {
            await fixture.Main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
            fixture.Connection.Feed("4,5,6\n");
            fixture.ClickUpdate();
            await WaitForAsync(() => fixture.Status.Contains("数据或设置未能全部保存"));
            Assert.Equal(0, fixture.Updates.ApplyCalls);
            Assert.False(fixture.Settings.SaveEntered.Task.IsCompleted);
            Assert.True(fixture.Window.IsEnabled);
            Assert.True(fixture.Main.ConnectionVM.IsAcquiring);
            fail = false;
            fixture.Main.SessionListVM.StorageError = "旧的界面错误文本";
            fixture.ClickUpdate();
            await WaitForAsync(() => fixture.Updates.ApplyCalls == 1 && fixture.Window.IsEnabled);
            Assert.False(fixture.Main.ConnectionVM.IsAcquiring);
            Assert.Null(fixture.Main.SessionListVM.ActiveSessionId);
            Assert.Contains("更新包已下载，但未能开始更新", fixture.Status);
        }
        finally { fail = false; }
    });

    [Fact]
    public Task AutomaticStopDoesNotReportAnInterruptionOrReconnect() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        var main = fixture.Main;
        await main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        // 尾批仍能保存，自动断开应直接回到空闲。保留真正中断与恢复的事件。
        fixture.Connection.ChangeState(false);
        Assert.Equal(LinkState.Interrupted, main.LinkState);
        fixture.Connection.ChangeState(true);
        Assert.Equal(LinkState.Acquiring, main.LinkState);
        main.Events.Clear();
        fixture.Bus.PublishAcquisitionFault(new IOException("停止接纳"));
        await WaitForAsync(() => main.LinkState == LinkState.Idle);
        Assert.Single(main.Events, e => e.Text == "已断开");
        Assert.DoesNotContain(main.Events, e => e.Text.StartsWith("连接中断") || e.Text.StartsWith("正在连接"));
    });

    [Fact]
    public Task DatabaseFailureNoticeSurvivesRetryUntilANewConnectionStarts() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        var main = fixture.Main;
        var notice = Assert.IsType<TextBlock>(fixture.Window.FindName("UnacceptedNotice"));
        await main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Equal(Visibility.Collapsed, notice.Visibility);
        using var db = new SqliteConnection($"Data Source={fixture.DatabasePath}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;";
        command.ExecuteNonQuery();
        try
        {
            fixture.Connection.DisconnectFrame = "4,5,6\n";
            fixture.Connection.Feed("1,2,3\n");
            await WaitForAsync(() => main.HasStorageError && main.ConnectionVM.StatusMessage.Contains("停止时保存没有完成"));
            await WpfTestHost.PumpAsync();
            Assert.Equal(Visibility.Visible, notice.Visibility);
            Assert.Contains("6 字节", notice.Text);
            Assert.Contains("没有保存", notice.Text);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER refuse;";
            command.ExecuteNonQuery();
        }
        main.Events.Clear();
        await main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.False(main.HasStorageError);
        Assert.Single(main.Events, e => e.Text == "已断开");
        Assert.DoesNotContain(main.Events, e => e.Text.StartsWith("连接中断") || e.Text.StartsWith("正在连接"));
        Assert.Equal(Visibility.Visible, notice.Visibility);
        Assert.Contains("6 字节", notice.Text);
        Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
        await main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Equal(Visibility.Collapsed, notice.Visibility);
    });

    [Fact]
    public Task ActualSqliteWriteFailurePreventsInstallerAndPreservesSessionForRetry() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Settings.ReleaseSave.TrySetResult();
        await fixture.Main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        await using var database = new SqliteConnection($"Data Source={fixture.DatabasePath}");
        await database.OpenAsync();
        async Task Execute(string sql)
        {
            await using var command = database.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        bool renamed = false;
        try
        {
            await Execute("ALTER TABLE readings RENAME TO temporarily_unavailable_readings");
            renamed = true;
            fixture.Connection.Feed("4,5,6\n");
            fixture.ClickUpdate();
            await WaitForAsync(() => fixture.Main.SessionListVM.StorageError != null && fixture.Window.IsEnabled);
            Assert.Equal(0, fixture.Updates.ApplyCalls);
            Assert.False(fixture.Settings.SaveEntered.Task.IsCompleted);
            Assert.NotNull(fixture.Main.SessionListVM.ActiveSessionId);
            await Execute("ALTER TABLE temporarily_unavailable_readings RENAME TO readings");
            renamed = false;
            // The workbench exposes an explicit retry command; WaitForPendingWrites never hides a prior failure.
            await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
            Assert.Equal(0, fixture.Storage.WriteStatus.PendingReadings);
            fixture.ClickUpdate();
            await WaitForAsync(() => fixture.Updates.ApplyCalls == 1 && fixture.Window.IsEnabled);
            var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
            Assert.Single(await fixture.Storage.GetReadingsAsync(session.Id));
            Assert.NotNull(session.EndedAt);
        }
        finally
        {
            if (renamed)
            {
                await Execute("ALTER TABLE temporarily_unavailable_readings RENAME TO readings");
                await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
            }
        }
    });

    [Fact]
    public Task NormalWindowCloseWaitsForTailAndSettings() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Main.CurrentView = null; // Keep the connection page from loading personal saved protocols in this UI test.
        fixture.Window.ShowInTaskbar = false;
        fixture.Window.ShowActivated = false;
        fixture.Window.Left = -10000;
        fixture.Window.Top = -10000;
        fixture.Window.Show();
        await WpfTestHost.PumpAsync(); // 分开初次布局和随后关闭窗口的等待。
        await fixture.Main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        fixture.Connection.Feed("1,2,3\n");
        fixture.Connection.DisconnectFrame = "7,8,9\n";
        fixture.Window.Close();
        try
        {
            await fixture.Settings.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(fixture.Window.IsVisible);
            Assert.False(fixture.Window.IsEnabled);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)fixture.Window.FindName("ExitProgressOverlay")).Visibility);
            var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
            Assert.NotNull(session.EndedAt);
            Assert.Equal(2, (await fixture.Storage.GetReadingsAsync(session.Id)).Count);
            fixture.Settings.ReleaseSave.TrySetResult();
            await WaitForAsync(() => !fixture.Window.IsVisible);
            Assert.Equal(0, fixture.Updates.ApplyCalls);
        }
        finally { fixture.Settings.ReleaseSave.TrySetResult(); }
    });

    [Fact]
    public Task ImmediatelyCompletedSaveClosesAfterOriginalClosingEventReturns() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Settings.ReleaseSave.TrySetResult();
        fixture.Main.CurrentView = null;
        // 没有活动会话，配置服务立即完成：确保覆盖此前遗漏的同步分支。
        var saved = App.PrepareForExitAsync(fixture.Main, fixture.Settings);
        Assert.True(saved.IsCompletedSuccessfully);
        fixture.Window.ShowInTaskbar = false;
        fixture.Window.ShowActivated = false;
        fixture.Window.Left = -10000;
        fixture.Window.Top = -10000;
        fixture.Window.Show();
        var closingEvents = 0;
        fixture.Window.Closing += (_, _) => closingEvents++;
        fixture.Window.Close();
        Assert.Equal(1, closingEvents);
        Assert.True(fixture.Window.IsVisible);
        await WaitForAsync(() => !fixture.Window.IsVisible);
        Assert.Equal(2, closingEvents);
        Assert.True(fixture.Settings.SaveEntered.Task.IsCompleted);
        Assert.Equal(0, fixture.Updates.ApplyCalls);
    });

    [Fact]
    public Task WindowClosesWithoutWaitingForSessionDeletion() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Settings.ReleaseSave.TrySetResult();
        fixture.Main.CurrentView = null;
        var id = await fixture.Storage.StartSessionAsync("历史", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
        }, new ConnectionConfig());
        await fixture.Storage.EndSessionAsync(id);
        fixture.Window.ShowInTaskbar = false;
        fixture.Window.ShowActivated = false;
        fixture.Window.Left = -10000;
        fixture.Window.Top = -10000;
        fixture.Window.Show();

        Task deletion;
        using (var blocker = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            // 占住写锁，让删除停在中途。
            blocker.Open();
            using var transaction = blocker.BeginTransaction();
            deletion = fixture.Storage.DeleteSessionAsync(id);
            fixture.Window.Close();
            await WaitForAsync(() => !fixture.Window.IsVisible);
            Assert.False(deletion.IsCompleted);
        }
        await deletion;
    });

    [Fact]
    public Task ClosingWhileTheDatabaseIsBusy_ReportsSoonAndKeepsTheWindowUsable() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Settings.ReleaseSave.TrySetResult();
        await fixture.Main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        using (var blocker = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            blocker.Open();
            using var transaction = blocker.BeginTransaction();
            fixture.Connection.Feed("1,2,3\n");
            await WaitForAsync(() => fixture.Main.SessionListVM.IsDatabaseBusy, seconds: 15);
            Assert.Equal("数据库正忙，正在等待保存", fixture.Main.SaveStateText);

            // 窗口关闭按钮走的就是这一步；失败后窗口提示“请先完成保存”。
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var exit = fixture.Window.PrepareForExitAsync();
            int responsive = 0;
            while (!exit.IsCompleted) { await Task.Delay(50); responsive++; }
            var error = await Assert.ThrowsAnyAsync<Exception>(() => exit);
            Assert.True(error is TimeoutException or IOException or SqliteException, error.ToString());
            AssertBusyExplained(error);
            // 存储已放弃等待后再关闭一次：错误换成“尚未全部保存”，说明不变。
            await WaitForAsync(() => fixture.Storage.WriteStatus.LastError != null, seconds: 10);
            AssertBusyExplained(await Assert.ThrowsAnyAsync<Exception>(() => fixture.Window.PrepareForExitAsync()));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"用了 {clock.Elapsed.TotalSeconds:F1} 秒"); // 约 5 秒；余量留给繁忙的机器
            Assert.True(responsive > 10, "等待期间界面线程没有响应");
            Assert.True(fixture.Window.IsEnabled);
            Assert.NotNull(fixture.Main.SessionListVM.ActiveSessionId);
        }
        await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
        await fixture.Window.PrepareForExitAsync();
        var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
        Assert.Equal(1, session.TotalReadings);
        Assert.NotNull(session.EndedAt);
    });

    [Fact]
    public Task UpdateWhileTheDatabaseIsBusy_SaysWhyAndWhatToDo() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Settings.ReleaseSave.TrySetResult();
        await fixture.Main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        using (var blocker = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            blocker.Open();
            using var transaction = blocker.BeginTransaction();
            fixture.Connection.Feed("1,2,3\n");
            fixture.ClickUpdate();
            await WaitForAsync(() => fixture.Status.Contains("数据或设置未能全部保存"), seconds: 20);
            Assert.Contains("数据库正被其他程序占用", fixture.Status);
            Assert.Contains("“重试写入”", fixture.Status);
            Assert.DoesNotContain("磁盘空间", fixture.Status);
            Assert.Equal(0, fixture.Updates.ApplyCalls);
        }
        await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task StoppedButNotSaved_IsNotShownAsAnInterruptedConnection(bool stoppedByUser) => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        var main = fixture.Main;
        Assert.Equal("未连接", main.LinkTitle);
        await main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        Assert.Equal("采集中", main.LinkTitle);
        using (var blocker = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            blocker.Open();
            using var transaction = blocker.BeginTransaction();
            fixture.Connection.Feed("1,2,3\n");
            if (stoppedByUser)
            {
                var stopping = main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
                Assert.Equal("正在停止", main.LinkTitle);
                await stopping;
            }
            else
            {
                await WaitForAsync(() => fixture.Storage.WriteStatus.PendingReadings == 1);
                fixture.Bus.PublishAcquisitionFault(new IOException("保存消费者停止"));
            }
            await WaitForAsync(() => main.LinkTitle == "已停止，保存未完成", seconds: 15);
            await WpfTestHost.PumpAsync();
            Assert.Equal("已停止，保存未完成", main.LinkTitle);
            Assert.True(main.IsLinkActive);
            Assert.True(main.ConnectionVM.IsAcquiring);
        }
        // 等待方可能先报超时，解锁后正在执行的 SQLite 事务仍能提交。
        // 无论写入方先失败，还是已提交但尚未结束会话，重试都必须完成收尾且不能重复提交。
        await WaitForAsync(() => fixture.Storage.WriteStatus.LastError != null || fixture.Storage.WriteStatus.PendingReadings == 0, seconds: 10);
        if (main.LinkTitle != "未连接")
        {
            Assert.Equal("已停止，保存未完成", main.LinkTitle);
            Assert.NotNull(main.SessionListVM.StorageError);
        }
        await main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Equal("未连接", main.LinkTitle);
        var ended = Assert.Single(await fixture.Storage.GetSessionsAsync());
        Assert.NotNull(ended.EndedAt);
        Assert.Equal(1, ended.TotalReadings);
        Assert.Equal([1d, 2, 3], Assert.Single(await fixture.Storage.GetReadingsAsync(ended.Id)).ChannelValues);
        Assert.Null(fixture.Storage.WriteStatus.LastError);
        Assert.Equal(0, fixture.Storage.WriteStatus.PendingReadings);
        await main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        Assert.Equal("采集中", main.LinkTitle);
    });

    [Fact]
    public Task DroppedConnection_IsStillShownAsInterrupted_UntilItReconnectsOrIsStopped() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        var main = fixture.Main;
        await main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        fixture.Connection.ChangeState(false);
        Assert.Equal("连接中断", main.LinkTitle);
        fixture.Connection.ChangeState(true);
        Assert.Equal("采集中", main.LinkTitle);
        fixture.Connection.ChangeState(false);
        Assert.Equal("连接中断", main.LinkTitle);
        await main.ConnectionVM.ConnectCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Equal("未连接", main.LinkTitle);
    });

    private static void AssertBusyExplained(Exception error)
    {
        var message = MainWindow.ExitFailureMessage(error);
        Assert.Contains("数据库正被其他程序占用", message);
        Assert.Contains("“重试写入”", message);
        Assert.DoesNotContain("磁盘空间", message);
    }

    [Fact]
    public void OtherExitFailures_KeepTheDiskAdvice()
    {
        foreach (var error in new Exception[] { new SqliteException("disk full", 13), new IOException("读数尚未全部保存", new SqliteException("disk full", 13)), new TimeoutException() })
        {
            var message = MainWindow.ExitFailureMessage(error);
            Assert.Contains("请检查磁盘空间和保存位置是否可写", message);
            Assert.DoesNotContain("占用", message);
        }
    }

    [Fact]
    public Task ExitWaitsForTheChartOrderToBeWritten() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Settings.ReleaseSave.TrySetResult();
        fixture.Bus.PublishAcquisitionStarted(new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 2, ChannelNamesOverride = ["A", "B"], ChannelUnitsOverride = ["nT", "nT"]
        });
        await WpfTestHost.PumpAsync();
        var preferences = new MagnetometerSystem.Infrastructure.Services.UserPreferencesService(new DatabaseInitializer(fixture.DatabasePath));
        Task exit;
        using (var blocker = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            blocker.Open();
            using var transaction = blocker.BeginTransaction();
            fixture.Main.RealtimeChartVM.ReorderChannels(1, 0);
            exit = App.PrepareForExitAsync(fixture.Main, fixture.Settings);
            await Task.Delay(100);
            Assert.False(exit.IsCompleted);
        }
        await exit;
        Assert.Equal([1, 0], await preferences.GetPreferenceAsync<int[]>("ChartOrder"));
        fixture.Bus.PublishAcquisitionStopped();
    });

    private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task WaitForAsync(Func<bool> predicate, int seconds = 3)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!predicate() && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.True(predicate(), "等待更新/退出界面状态超时");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required DatabaseInitializer Database { get; init; }
        public required AcquisitionEngine Engine { get; init; }
        public required DataBus Bus { get; init; }
        public required MainViewModel Main { get; init; }
        public required MainWindow Window { get; init; }
        public required UpdateDialog Dialog { get; init; }
        public required SqliteStorageService Storage { get; init; }
        public required TestConnection Connection { get; init; }
        public required DelayedSettings Settings { get; init; }
        public required RecordingUpdateService Updates { get; init; }
        public required string DatabasePath { get; init; }
        public Window? PreviousMainWindow { get; init; }
        public string Status => ((TextBlock)Dialog.FindName("StatusText")).Text;
        public void ClickUpdate() => ((Button)Dialog.FindName("UpdateButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        public static async Task<Fixture> CreateAsync(TimeProvider? clock = null, bool raw = false,
            FakeDialogService? dialogs = null, Func<string, RawVolume>? inspect = null,
            IConnectionFactory? factory = null)
        {
            string path = Path.Combine(Path.GetTempPath(), $"shutdown_{Guid.NewGuid():N}.db");
            if (raw)
            {
                Directory.CreateDirectory(path);
                path = Path.Combine(path, "recording.db");
            }
            var database = new DatabaseInitializer(path);
            await database.InitializeAsync();
            var bus = new DataBus();
            var storage = new SqliteStorageService(database, bus);
            var profiles = new SqliteCalibrationRepository(database);
            var corrector = new OrthogonalityCorrector();
            var settings = new DelayedSettings();
            var updates = new RecordingUpdateService();
            var connection = new TestConnection();
            var engine = new AcquisitionEngine(bus, storage, clock);
            if (raw) dialogs ??= new FakeDialogService { ConfirmAnswer = true };
            var catalog = raw ? new RawRecordingCatalog(database) { Inspect = inspect ?? RawVolume.Inspect } : null;
            var connectionVm = new ConnectionViewModel(factory ?? new TestConnectionFactory(connection), engine, profiles, catalog, dialogs);
            var sessions = new SessionListViewModel(storage, new CsvExporter(storage), engine, corrector, profiles, dialogs, catalog);
            var chart = new RealtimeChartViewModel(bus, new MagnetometerSystem.Infrastructure.Services.UserPreferencesService(database));
            var history = new HistoryPlaybackViewModel(storage, bus, corrector, profiles);
            var ortho = new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(), profiles, bus, storage);
            var commands = new DeviceCommandViewModel(bus, settings);
            var settingsVm = new SettingsViewModel(settings, new UpdateCoordinator(updates, new MagnetometerSystem.Infrastructure.Services.UserPreferencesService(database)));
            var main = new MainViewModel(connectionVm, chart, sessions, history, ortho, new SensorCalibrationViewModel(profiles), settingsVm, commands, bus);
            var previous = Application.Current.MainWindow;
            var window = new MainWindow(settings) { DataContext = main };
            Application.Current.MainWindow = window;
            var dialog = new UpdateDialog(updates, new UpdateInfo
            {
                Version = "2.0.0", TagName = "v2.0.0", HtmlUrl = "https://example.invalid/release",
                DownloadUrl = "https://example.invalid/setup.exe", FileName = "setup.exe",
            });
            return new Fixture
            {
                Database = database, Engine = engine, Bus = bus, Main = main, Window = window, Dialog = dialog, Storage = storage,
                Connection = connection, Settings = settings, Updates = updates, DatabasePath = path,
                PreviousMainWindow = previous,
            };
        }

        public async ValueTask DisposeAsync()
        {
            Settings.ReleaseSave.TrySetResult();
            // 断言在占用期间失败时读数还没有保存：先重试写入，不用清理错误盖住断言，也不留下窗口影响其他测试。
            if (Storage.WriteStatus.LastError != null) await Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
            await Main.ConnectionVM.StopAcquisitionAsync();
            Dialog.Close();
            Window.DataContext = null;
            Window.Close();
            Application.Current.MainWindow = PreviousMainWindow;
            Main.OrthoCalibVM.Cleanup();
            Main.DeviceCommandVM.Dispose();
            Main.HistoryPlaybackVM.Dispose();
            Main.RealtimeChartVM.Dispose();
            Storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(DatabasePath + suffix);
            if (Path.GetFileName(DatabasePath) == "recording.db")
                Directory.Delete(Path.GetDirectoryName(DatabasePath)!, recursive: true);
        }
    }

    private sealed class DelayedSettings : IAppConfigService
    {
        public TaskCompletionSource SaveEntered { get; } = NewCompletion();
        public TaskCompletionSource ReleaseSave { get; } = NewCompletion();
        public Task<T?> GetAsync<T>(string key) => Task.FromResult(default(T));
        public Task SetAsync<T>(string key, T value) => Task.CompletedTask;
        public Task<string?> GetRawAsync(string key) => Task.FromResult<string?>(null);
        public Task<bool> TrySetRawAsync(string key, string? expected, string json) => Task.FromResult(true);
        public Task<AppSettings> LoadSettingsAsync() => Task.FromResult(new AppSettings());
        public async Task SaveSettingsAsync(AppSettings settings) { SaveEntered.TrySetResult(); await ReleaseSave.Task; }
    }

    private sealed class RecordingUpdateService : IUpdateService
    {
        public int ApplyCalls { get; private set; }
        public UpdateOptions Options { get; } = new() { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Installer };
        public Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default) => Task.FromResult(UpdateCheckResult.UpToDate());
        public Task<string> DownloadAsync(UpdateInfo info, IProgress<DownloadProgress>? progress, CancellationToken ct = default) => Task.FromResult("unused-test-installer.exe");
        public bool TryApplyUpdate(UpdateInfo info, string localFilePath) { ApplyCalls++; throw new IOException("测试安装器未启动"); }
        public void OpenReleasePage(UpdateInfo? info = null) { }
        public void CleanupDownloads() { }
    }

    private sealed class TestConnectionFactory(TestConnection connection) : IConnectionFactory
    {
        public IDeviceConnection Create(ConnectionConfig config) => connection;
    }

    private sealed class TestConnection : IDeviceConnection
    {
        public event EventHandler<byte[]>? DataReceived;
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged;
        public bool IsConnected { get; private set; }
        public ConnectionConfig Config { get; } = new();
        public Task ConnectAsync(CancellationToken ct = default) { IsConnected = true; ConnectionStateChanged?.Invoke(this, true); return Task.CompletedTask; }
        public string? DisconnectFrame { get; set; }
        public Task DisconnectAsync() { if (DisconnectFrame is { } frame) Feed(frame); DisconnectFrame = null; IsConnected = false; ConnectionStateChanged?.Invoke(this, false); return Task.CompletedTask; }
        public Task SendAsync(byte[] data, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        /// <summary>设备端断开或 TCP 自动重连成功：不是用户操作。</summary>
        public void ChangeState(bool connected) { IsConnected = connected; ConnectionStateChanged?.Invoke(this, connected); }
        public void Feed(string text) => DataReceived?.Invoke(this, Encoding.ASCII.GetBytes(text));
    }
}
