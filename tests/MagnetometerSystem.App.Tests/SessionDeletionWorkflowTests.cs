using System.IO;
using MagnetometerSystem.App.ViewModels;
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
        var sent = 0;
        while (!saving.IsCompleted || sent < 100)
        {
            f.Bus.PublishReading(new MagnetometerReading { Timestamp = DateTime.UtcNow, SensorType = SensorType.Generic, ChannelValues = [sent++] });
            await WpfTestHost.PumpAsync();
        }
        await saving;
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
            return new Fixture
            {
                DatabasePath = path, Bus = bus, Storage = storage, Other = new SqliteStorageService(database, new DataBus()), Dialogs = dialogs,
                Sessions = new SessionListViewModel(storage, new CsvExporter(storage), bus, new OrthogonalityCorrector(),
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
