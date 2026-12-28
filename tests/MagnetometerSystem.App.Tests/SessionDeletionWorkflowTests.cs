using MagnetometerSystem.Core.Acquisition;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>数据页删除会话的提示与确认；另一个存储对象访问同一数据库，等价于另一个程序窗口。</summary>
public class SessionDeletionWorkflowTests
{
    [Fact]
    public Task SessionCollectedByAnotherInstance_IsExplainedAndNotDeleted() => RunAsync(async f =>
    {
        var id = await f.StartOtherAsync(3);
        await f.DeleteAsync(id);
        Assert.Empty(f.Dialogs.Confirmations);
        Assert.Contains("3 条", Assert.Single(f.Dialogs.Notifications).Message);
        Assert.Equal(3, (await f.Storage.GetReadingsAsync(id)).Count);
        await f.Other.EndSessionAsync(id);
    });

    [Fact]
    public Task FinishedSession_ConfirmsWithStoredCount() => RunAsync(async f =>
    {
        var id = await f.StartOtherAsync(4);
        await f.Sessions.RefreshSessionsCommand.ExecuteAsync(null);
        var stale = f.Sessions.Sessions.Single(s => s.Id == id);
        Assert.Equal(0, stale.TotalReadings); // 列表是结束前读取的
        await f.Other.EndSessionAsync(id);

        f.Dialogs.ConfirmAnswer = true;
        await f.Sessions.DeleteSessionCommand.ExecuteAsync(stale);
        Assert.Contains("4 条", Assert.Single(f.Dialogs.Confirmations).Message);
        Assert.Empty(await f.Storage.GetSessionsAsync());
        Assert.Empty(f.Dialogs.Notifications);
    });

    [Fact]
    public Task InterruptedSession_NeedsExtraConfirmationAndRecoveryFirst() => RunAsync(async f =>
    {
        var id = await f.StartOtherAsync(5);
        f.Other.Dispose(); // 程序退出，会话没有结束

        await f.DeleteAsync(id); // 不同意恢复：什么都不改
        Assert.Contains("5 条", Assert.Single(f.Dialogs.Confirmations).Message);
        Assert.Null(Assert.Single(await f.Storage.GetSessionsAsync()).EndedAt);

        f.Dialogs.Confirmations.Clear();
        f.Dialogs.ConfirmAnswer = true;
        await f.DeleteAsync(id);
        Assert.Equal(["会话没有正常结束", "确认删除"], f.Dialogs.Confirmations.Select(c => c.Title));
        Assert.All(f.Dialogs.Confirmations, c => Assert.Contains("5 条", c.Message));
        Assert.Empty(await f.Storage.GetSessionsAsync());
    });

    [Fact]
    public Task FailedDeletion_IsShownAsUnfinished_AndCanBeContinuedFromTheList() => RunAsync(async f =>
    {
        var id = await f.StartOtherAsync(3_000);
        await f.Other.EndSessionAsync(id);
        f.Execute("CREATE TRIGGER fail_delete BEFORE DELETE ON readings WHEN OLD.data LIKE '%[2500]%' BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END");
        f.Dialogs.ConfirmAnswer = true;

        await f.DeleteAsync(id);
        Assert.Contains("再次删除", Assert.Single(f.Dialogs.Notifications).Message);
        var shown = f.Sessions.Sessions.Single(s => s.Id == id); // 失败后列表已刷新
        Assert.Equal("删除未完成", shown.ReadingsText);
        var analysis = new AnalysisViewModel(f.Storage);
        await analysis.RefreshSessionsCommand.ExecuteAsync(null);
        Assert.DoesNotContain(analysis.Sessions, s => s.Id == id);

        f.Execute("DROP TRIGGER fail_delete");
        await f.Sessions.DeleteSessionCommand.ExecuteAsync(shown);
        Assert.Empty(await f.Storage.GetSessionsAsync());
        Assert.Empty(f.Sessions.Sessions);
        Assert.Single(f.Dialogs.Notifications);
    });

    [Fact]
    public Task DeletionInProgress_ShowsProgress_AndDisablesActionsOnThatSession() => RunAsync(async f =>
    {
        var id = await f.StartOtherAsync(20);
        await f.Other.EndSessionAsync(id);
        var other = await f.StartOtherAsync(5);
        await f.Other.EndSessionAsync(other);
        var storage = new GatedDeletion(f.Storage);
        var bus = new DataBus(); // 一条总线只能有一个会话页
        var repository = new SqliteCalibrationRepository(new DatabaseInitializer(f.DatabasePath));
        var sessions = new SessionListViewModel(storage, new CsvExporter(storage), new AcquisitionEngine(bus, storage), new OrthogonalityCorrector(), repository, f.Dialogs);
        using var playback = new HistoryPlaybackViewModel(storage, bus, new OrthogonalityCorrector(), repository);
        var page = new DataPageViewModel(sessions, playback, bus);
        var view = new DataPageView { DataContext = page };
        var window = new Window { Content = view, Width = 1280, Height = 900, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            await sessions.RefreshSessionsCommand.ExecuteAsync(null);
            sessions.SelectedSession = sessions.Sessions.Single(s => s.Id == id);
            await SettleAsync();
            Assert.Equal(new[] { true, true, true, true, true }, Actions());
            f.Dialogs.ConfirmAnswer = true;

            // 第一次失败：说明清掉，操作恢复。
            storage.Release = NewGate();
            var deleting = sessions.DeleteSessionCommand.ExecuteAsync(sessions.SelectedSession);
            await storage.Started.Task;
            await ShowsAsync("正在删除 另一窗口…可以继续采集和其他操作");
            Assert.False(sessions.DeleteSessionCommand.CanExecute(sessions.SelectedSession));
            Assert.Equal(new[] { false, false, false, false, false }, Actions());
            Assert.False(page.OpenSelectedPlaybackCommand.CanExecute(null));
            Assert.Contains("正在删除", page.PlaybackBlockedReason);
            Assert.Empty(f.Dialogs.Notifications);

            storage.Progress!.Report(new(true, 0, 40));
            storage.Progress.Report(new(true, 1500, 4000));
            await ShowsAsync("正在删除 另一窗口：改正结果已删 1,500 / 共 4,000 条，可以继续采集和其他操作");
            storage.Progress.Report(new(false, 7, 20));
            await ShowsAsync("正在删除 另一窗口：已删 7 / 共 20 条，可以继续采集和其他操作");

            // 换到别的会话：可以导出和回放，进度仍在。
            sessions.SelectedSession = sessions.Sessions.Single(s => s.Id == other);
            await SettleAsync();
            Assert.Equal(new[] { true, true, false, true, true }, Actions()); // 一次只删除一个会话
            Assert.True(page.OpenSelectedPlaybackCommand.CanExecute(null));
            Assert.NotNull(sessions.DeletionStatus);
            sessions.SelectedSession = sessions.Sessions.Single(s => s.Id == id);

            storage.Release.SetException(new IOException("disk I/O error"));
            await deleting;
            Assert.Contains("disk I/O error", Assert.Single(f.Dialogs.Notifications).Message);
            storage.Progress.Report(new(false, 9, 20)); // 迟到的进度不能让说明重新出现
            await SettleAsync();
            Assert.Null(sessions.DeletionStatus);
            Assert.Equal(new[] { true, true, true, true, true }, Actions());

            // 第二次删完：说明清掉，会话从列表消失。
            storage.Release = NewGate();
            storage.Release.SetResult();
            await sessions.DeleteSessionCommand.ExecuteAsync(sessions.SelectedSession);
            await SettleAsync();
            Assert.Null(sessions.DeletionStatus);
            Assert.Equal(other, Assert.Single(sessions.Sessions).Id);
            Assert.Single(f.Dialogs.Notifications);
        }
        finally { window.Close(); }

        async Task SettleAsync() { await WpfTestHost.PumpAsync(); window.UpdateLayout(); await WpfTestHost.PumpAsync(); }
        async Task ShowsAsync(string text)
        {
            await SettleAsync();
            Assert.Equal(text, sessions.DeletionStatus);
            Assert.Single(Descendants<TextBlock>(view), t => t.IsVisible && t.Text == text);
        }
        bool[] Actions() => new[] { "重命名", "编辑备注", "删除", "导出 CSV…", "生成校正数据" }
            .Select(name => Assert.Single(Descendants<Button>(view), b => Equals(b.Content, name)).IsEnabled).ToArray();
    });

    [Fact]
    public Task UnfinishedDeletion_DetailsPanelOnlyAllowsDelete() => RunAsync(async f =>
    {
        var normal = await f.StartOtherAsync(5);
        await f.Other.EndSessionAsync(normal);
        var id = await f.StartOtherAsync(3_000);
        await f.Other.EndSessionAsync(id);
        f.Execute("CREATE TRIGGER fail_delete BEFORE DELETE ON readings WHEN OLD.data LIKE '%[2500]%' BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END");
        f.Dialogs.ConfirmAnswer = true;
        await f.DeleteAsync(id);
        f.Execute("DROP TRIGGER fail_delete");

        using var playback = new HistoryPlaybackViewModel(f.Storage, new DataBus(), new OrthogonalityCorrector(),
            new SqliteCalibrationRepository(new DatabaseInitializer(f.DatabasePath)));
        var page = new DataPageViewModel(f.Sessions, playback, f.Bus);
        var view = new DataPageView { DataContext = page };
        var window = new Window { Content = view, Width = 1280, Height = 1400, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            // 对照：正常会话的导出与生成校正输入都可用，下面的断言不是空检查。
            f.Sessions.SelectedSession = f.Sessions.Sessions.Single(s => s.Id == normal);
            await SettleAsync();
            var inputs = DetailInputs().ToArray();
            Assert.True(inputs.OfType<CheckBox>().Count() >= 3, "通道勾选与表头选项"); // 1 个通道 + 2 个表头选项
            Assert.Equal(3, inputs.OfType<ComboBox>().Count(c => c.IsVisible)); // 数据来源与两组参数（数据来源为原始值时改正版本收起）
            Assert.All(inputs, c => Assert.True(c.IsEnabled, Describe(c)));

            f.Sessions.SelectedSession = f.Sessions.Sessions.Single(s => s.Id == id);
            await SettleAsync();
            Assert.True(f.Sessions.SelectedSession!.IsDeletionPending);
            Assert.All(DetailInputs(), c => Assert.False(c.IsEnabled, Describe(c)));
            Assert.Equal(new[] { false, false, true }, new[] { "重命名", "编辑备注", "删除" }
                .Select(name => Assert.Single(Descendants<Button>(view), b => Equals(b.Content, name)).IsEnabled));
        }
        finally { window.Close(); }

        async Task SettleAsync() { await WpfTestHost.PumpAsync(); window.UpdateLayout(); await WpfTestHost.PumpAsync(); }
        // 详情区（导出按钮所在的滚动区）里所有可操作的控件。
        IEnumerable<Control> DetailInputs()
        {
            DependencyObject details = Assert.Single(Descendants<Button>(view), b => Equals(b.Content, "导出 CSV…"));
            while (details is not ScrollViewer) details = VisualTreeHelper.GetParent(details);
            return Descendants<Control>(details).Where(c => c is TextBox or ComboBox or CheckBox or Button
                && c.TemplatedParent is not Control); // 不含下拉框、滚动条等模板内部的部件
        }
        static string Describe(Control c) => $"{c.GetType().Name} {(c as ContentControl)?.Content ?? (c as TextBox)?.ToolTip ?? (c as ComboBox)?.SelectedItem}";
    });

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    /// <summary>删除停在中途，由测试报告进度并决定何时失败或继续；放行后执行真实删除。</summary>
    private sealed class GatedDeletion(IDataStorageService inner) : StorageDecorator(inner)
    {
        public TaskCompletionSource Release { get; set; } = NewGate();
        public TaskCompletionSource Started { get; } = NewGate();
        public IProgress<SessionDeletionProgress>? Progress { get; private set; }

        public override async Task DeleteSessionAsync(string sessionId, long? expectedReadings = null, IProgress<SessionDeletionProgress>? progress = null)
        {
            Progress = progress;
            Started.TrySetResult();
            await Release.Task;
            await base.DeleteSessionAsync(sessionId, expectedReadings, progress);
        }
    }

    [Fact]
    public Task LiveAcquisitionThroughSessionPage_ContinuesDuringLargeCorrectionSave() => RunAsync(async f =>
    {
        var history = await f.StartOtherAsync(12_000);
        await f.Other.EndSessionAsync(history);
        var readings = await f.Storage.GetReadingsAsync(history);
        var faults = 0;
        f.Bus.AcquisitionFaulted += _ => Interlocked.Increment(ref faults);

        await f.Bus.PublishAcquisitionStartingAsync(Fixture.Config, new ConnectionConfig());
        var live = f.Sessions.ActiveSessionId!;
        var saving = f.Storage.SaveCorrectedReadingsAsync(readings.Select(r => CorrectedReading.FromOriginal(r, [r.ChannelValues[0] + 1], "v")));
        Assert.False(saving.IsCompleted); // 在界面线程上调用后立即返回
        // 按固定 100 Hz 发送（与机器快慢无关），直到校正保存结束且至少发出 1 秒的读数。
        const double rateHz = 100;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int sent = 0, sentWhileSaving = 0;
        while (!saving.IsCompleted || sent < 100)
        {
            var due = (int)(clock.Elapsed.TotalSeconds * rateHz) + 1;
            for (; sent < due; sent++)
            {
                if (!saving.IsCompleted) sentWhileSaving++;
                f.Bus.PublishReading(new MagnetometerReading { Timestamp = DateTime.UtcNow, SensorType = SensorType.Generic, ChannelValues = [sent] });
            }
            await Task.Delay(5);
        }
        await saving;
        Assert.True(sentWhileSaving > 0, "校正保存进行期间有实时读数送出");
        await f.Bus.PublishAcquisitionStoppingAsync();
        f.Bus.PublishAcquisitionStopped();

        Assert.Equal(0, faults);
        Assert.Equal(Enumerable.Range(0, sent).Select(i => (double)i), (await f.Storage.GetReadingsAsync(live)).Select(r => r.ChannelValues[0]).Order());
        Assert.Equal(12_000, (await f.Storage.GetCorrectedReadingsAsync(history, "v")).Count);
    });

    private static Task RunAsync(Func<Fixture, Task> test) => WpfTestHost.RunAsync(async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "delete-workflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var fixture = await Fixture.CreateAsync(Path.Combine(directory, "readings.db"));
        try { await test(fixture); }
        finally
        {
            fixture.Other.Dispose();
            fixture.Storage.Dispose();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    });

    private sealed class Fixture
    {
        public static readonly SensorConfig Config = new()
        {
            Type = SensorType.Generic, SampleRate = 100, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
        };
        public required string DatabasePath { get; init; }
        public required DataBus Bus { get; init; }
        public required SqliteStorageService Storage { get; init; }
        public required SqliteStorageService Other { get; init; }
        public required SessionListViewModel Sessions { get; init; }
        public FakeDialogService Dialogs { get; private init; } = new();

        public static async Task<Fixture> CreateAsync(string path)
        {
            var database = new DatabaseInitializer(path);
            await database.InitializeAsync();
            var bus = new DataBus();
            var storage = new SqliteStorageService(database, bus);
            var dialogs = new FakeDialogService();
            var otherDatabase = new DatabaseInitializer(path); // 另一个程序窗口不共享写入轮次
            await otherDatabase.InitializeAsync();
            return new Fixture
            {
                DatabasePath = path, Bus = bus, Storage = storage, Other = new SqliteStorageService(otherDatabase, new DataBus()), Dialogs = dialogs,
                Sessions = new SessionListViewModel(storage, new CsvExporter(storage), new AcquisitionEngine(bus, storage), new OrthogonalityCorrector(),
                    new SqliteCalibrationRepository(database), dialogs)
            };
        }

        public void Execute(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={DatabasePath}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public async Task<string> StartOtherAsync(int count)
        {
            var id = await Other.StartSessionAsync("另一窗口", Config, new ConnectionConfig());
            var start = DateTime.UtcNow;
            await Other.SaveReadingsAsync(Enumerable.Range(0, count).Select(i => new MagnetometerReading
            { SessionId = id, Timestamp = start.AddMilliseconds(i), SensorType = SensorType.Generic, ChannelValues = [i] }));
            return id;
        }

        public async Task DeleteAsync(string id) =>
            await Sessions.DeleteSessionCommand.ExecuteAsync((await Storage.GetSessionsAsync()).Single(s => s.Id == id));
    }
}
