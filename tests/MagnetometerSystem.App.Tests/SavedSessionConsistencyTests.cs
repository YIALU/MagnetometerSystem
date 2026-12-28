using MagnetometerSystem.Core.Acquisition;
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

/// <summary>读取已保存会话的各个入口：读取途中会话被删除、改正期间又有新读数、旧库的时间文本带不同偏移。</summary>
public class SavedSessionConsistencyTests
{
    private static readonly DateTime Start = new(2025, 11, 2, 6, 0, 0, DateTimeKind.Utc);

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("saved-consistency-").FullName;
        public DatabaseInitializer Database { get; private set; } = null!;
        public SqliteStorageService Storage { get; private set; } = null!;
        public SqliteCalibrationRepository Profiles => new(Database);
        public string File(string name) => Path.Combine(_directory, name);

        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            f.Database = new DatabaseInitializer(f.File("readings.db"));
            await f.Database.InitializeAsync();
            f.Storage = new SqliteStorageService(f.Database, new DataBus());
            return f;
        }

        public Task<string> StartAsync() => Storage.StartSessionAsync("会话", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 3, ChannelNamesOverride = ["X", "Y", "Z"], ChannelUnitsOverride = ["nT", "nT", "nT"],
        }, new ConnectionConfig());

        public Task SaveAsync(string id, int from, int count) => Storage.SaveReadingsAsync(Enumerable.Range(from, count)
            .Select(i => new MagnetometerReading { SessionId = id, Timestamp = Start.AddSeconds(i), SensorType = SensorType.Generic, ChannelValues = [100 + i, 20, 30] }).ToArray());

        /// <summary>直接写入一条指定时间文本的读数，返回编号。</summary>
        public long Insert(string id, int value, string timestamp)
        {
            using var connection = new SqliteConnection(Database.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO readings (session_id, timestamp, data) VALUES ($s, $t, $d); SELECT last_insert_rowid();";
            command.Parameters.AddWithValue("$s", id);
            command.Parameters.AddWithValue("$t", timestamp);
            command.Parameters.AddWithValue("$d", $$"""{"values":[{{value}},20,30],"original":null,"isCalibrated":0,"isOrthoCorrected":0}""");
            return (long)command.ExecuteScalar()!;
        }

        public async Task<SessionInfo> CreateSessionAsync(int count, bool ended = true)
        {
            var id = await StartAsync();
            await SaveAsync(id, 0, count);
            if (ended) await Storage.EndSessionAsync(id);
            return await SessionAsync(id);
        }

        public async Task<SessionInfo> SessionAsync(string id) => (await Storage.GetSessionsAsync()).Single(s => s.Id == id);

        /// <summary>另一个程序窗口（独立的存储实例）完整删除会话。</summary>
        public async Task DeleteElsewhereAsync(string id)
        {
            using var other = new SqliteStorageService(Database, new DataBus());
            await other.DeleteSessionAsync(id);
        }

        public SessionListViewModel Sessions(IDataStorageService? storage = null, IDataExporter? exporter = null, FakeDialogService? dialogs = null) =>
            new(storage ?? Storage, exporter ?? new CsvExporter(storage ?? Storage), new AcquisitionEngine(new DataBus(), storage ?? Storage), new OrthogonalityCorrector(), Profiles, dialogs ?? new FakeDialogService());

        public void Dispose()
        {
            Storage.Dispose();
            SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>在指定的一步之后做一件事（只做一次）。</summary>
    private sealed class InterruptedStorage(IDataStorageService inner) : StorageDecorator(inner)
    {
        public Func<Task>? AfterPage, AfterSessions, AfterCorrections;
        private static Task RunOnce(ref Func<Task>? action) => Interlocked.Exchange(ref action, null)?.Invoke() ?? Task.CompletedTask;

        public override async Task<ReadingPage> GetReadingsPageAsync(string sessionId, DateTime startTime, DateTime endTime, ReadingPageCursor? after, int limit, long maxReadings = long.MaxValue, CancellationToken ct = default)
        {
            var page = await base.GetReadingsPageAsync(sessionId, startTime, endTime, after, limit, maxReadings, ct);
            await RunOnce(ref AfterPage);
            return page;
        }

        public override async Task<IReadOnlyList<SessionInfo>> GetSessionsAsync()
        {
            var sessions = await base.GetSessionsAsync();
            await RunOnce(ref AfterSessions);
            return sessions;
        }

        public override async Task SaveCorrectedReadingsAsync(IEnumerable<CorrectedReading> readings)
        {
            await base.SaveCorrectedReadingsAsync(readings);
            await RunOnce(ref AfterCorrections);
        }
    }

    private static readonly OrthogonalityCorrectionSnapshot Correction =
        new(new OrthogonalityParams { Unit = "nT", Offset = [1, 0, 0] }, null, [0, 1, 2], null);

    // ---- 读取途中会话被删除 ----

    [Fact]
    public Task AnalysisStopsWithoutResultsWhenTheSessionIsDeletedBetweenPages() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var session = await f.CreateSessionAsync(25);
        var storage = new InterruptedStorage(f.Storage);
        var vm = new AnalysisViewModel(storage) { ReadPageSize = 10 };
        await vm.EnsureLoadedAsync();
        storage.AfterPage = () => f.DeleteElsewhereAsync(session.Id);

        await vm.RunCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();

        Assert.True(vm.IsError, vm.StatusMessage);
        Assert.Contains("删除", vm.StatusMessage);
        Assert.Empty(vm.Results);
        Assert.Null(vm.FocusedResult);
        Assert.False(vm.ExportCommand.CanExecute(null));
    });

    /// <summary>分析成功过一次再失败：上一次的说明不能留在图底部，已删除的会话不能还选着。</summary>
    [Fact]
    public Task AFailedAnalysisLeavesNothingOfThePreviousOneAndDropsTheDeletedSession() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var kept = await f.CreateSessionAsync(5);
        var deleted = await f.CreateSessionAsync(25);
        var storage = new InterruptedStorage(f.Storage);
        var vm = new AnalysisViewModel(storage) { ReadPageSize = 10 };
        await vm.EnsureLoadedAsync();
        vm.SelectedSession = vm.Sessions.Single(s => s.Id == deleted.Id);
        await vm.RunCommand.ExecuteAsync(null);
        Assert.False(vm.IsError, vm.StatusMessage);
        Assert.NotEmpty(vm.AnalysisSettingsText);

        storage.AfterPage = () => f.DeleteElsewhereAsync(deleted.Id);
        await vm.RunCommand.ExecuteAsync(null);

        Assert.True(vm.IsError, vm.StatusMessage);
        Assert.Contains("删除", vm.StatusMessage); // 刷新列表不盖掉原因
        Assert.Empty(vm.AnalysisSettingsText);
        Assert.Equal(kept.Id, Assert.Single(vm.Sessions).Id);
        Assert.Equal(kept.Id, vm.SelectedSession?.Id);
    });

    /// <summary>旧格式会话混入一条日期无效的读数：不能少一条还显示成功并允许导出。</summary>
    [Fact]
    public Task AnalysisFailsOnAnUnreadableTimestampInsteadOfSkippingIt() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var id = await f.StartAsync();
        f.Insert(id, 1, "2025-02-28T05:00:00.0000000+00:00");
        var good = f.Insert(id, 2, "2025-03-01T06:00:00.0000000Z");
        await f.Storage.EndSessionAsync(id);
        var vm = new AnalysisViewModel(f.Storage) { ReadPageSize = 2 };
        await vm.EnsureLoadedAsync();
        await vm.RunCommand.ExecuteAsync(null);
        Assert.False(vm.IsError, vm.StatusMessage);

        var bad = f.Insert(id, 999, "2025-02-30T06:00:00.0000000Z");
        await vm.RunCommand.ExecuteAsync(null);

        Assert.True(vm.IsError, vm.StatusMessage);
        Assert.Contains($"第 {bad} 号", vm.StatusMessage);
        Assert.NotEqual(good, bad);
        Assert.Empty(vm.Results);
        Assert.Empty(vm.AnalysisSettingsText);
        Assert.False(vm.ExportCommand.CanExecute(null));
        Assert.Equal(id, vm.SelectedSession?.Id); // 会话还在，不改选择
    });

    [Fact]
    public Task ExportFailsWithoutAFileWhenTheSessionIsDeletedBeforeItsReadingsAreRead() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var session = await f.CreateSessionAsync(3);
        var storage = new InterruptedStorage(f.Storage) { AfterSessions = () => f.DeleteElsewhereAsync(session.Id) };
        var path = f.File("deleted.csv");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new CsvExporter(storage).ExportAsync(session.Id, path, new ExportOptions()));

        Assert.Contains("删除", error.Message);
        Assert.False(File.Exists(path));
    });

    [Fact]
    public Task PlaybackFittingAndCorrectionSayTheSessionIsGoneInsteadOfEmpty() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var kept = await f.CreateSessionAsync(3);
        var deleted = await f.CreateSessionAsync(3);
        var fitting = new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(), f.Profiles, new DataBus(), f.Storage, new FakeDialogService());
        await fitting.LoadSessionDataAsync(kept);
        var storage = new InterruptedStorage(f.Storage);
        using var playback = new HistoryPlaybackViewModel(storage, new DataBus(), new OrthogonalityCorrector(), f.Profiles);
        storage.AfterSessions = () => f.DeleteElsewhereAsync(deleted.Id);

        await playback.LoadSessionByIdAsync(deleted.Id);
        Assert.Contains("加载失败", playback.StatusMessage);
        Assert.Contains("删除", playback.StatusMessage);
        Assert.Equal(0, playback.TotalReadings);

        await fitting.LoadSessionDataAsync(deleted);
        Assert.Contains("加载会话失败", fitting.CollectionStatus);
        Assert.Contains("删除", fitting.CollectionStatus);
        Assert.Equal(3, fitting.CollectedSampleCount); // 原有样本保留

        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Sessions().CorrectAndExportAsync(deleted, Correction, f.File("none.csv")));
    });

    // ---- 批量改正与导出用同一批读数 ----

    [Fact]
    public Task CorrectionExportsTheSameReadingsItCorrectedWhileTheSessionKeepsGrowing() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var session = await f.CreateSessionAsync(25, ended: false);
        var storage = new InterruptedStorage(f.Storage) { AfterCorrections = () => f.SaveAsync(session.Id, 25, 5) };
        var path = f.File("corrected.csv");

        Assert.Equal(25, await f.Sessions(storage).CorrectAndExportAsync(session, Correction, path));

        var lines = File.ReadAllLines(path);
        Assert.Equal(26, lines.Length);
        Assert.Equal(Enumerable.Range(0, 25).Select(i => (99 + i).ToString()), lines.Skip(1).Select(line => line.Split(',')[1]));
        Assert.Equal(30, (await f.Storage.GetReadingsAsync(session.Id)).Count);
        Assert.Equal(25, (await f.Storage.GetCorrectedReadingsAsync(session.Id, Correction.VersionId)).Count);
    });

    private sealed class FailingExporter : IDataExporter
    {
        public string Format => "CSV";
        public Task ExportAsync(string sessionId, string filePath, ExportOptions options, IProgress<double>? progress = null, CancellationToken ct = default) =>
            throw new IOException("磁盘空间不足");
    }

    [Fact]
    public Task FailedExportSaysTheCorrectionItselfIsSaved() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var session = await f.CreateSessionAsync(3);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => f.Sessions(exporter: new FailingExporter()).CorrectAndExportAsync(session, Correction, f.File("x.csv")));

        Assert.Contains("改正结果已保存", error.Message);
        Assert.Contains("磁盘空间不足", error.Message);
        Assert.Equal(3, (await f.Storage.GetCorrectedReadingsAsync(session.Id, Correction.VersionId)).Count);
    });

    /// <summary>从界面命令走一遍：成功、只有导出失败、生成失败，三种结果分别说明。</summary>
    [Theory]
    [InlineData("success", "成功", "校正完成")]
    [InlineData("export", "改正已保存，导出失败", "磁盘空间不足")]
    [InlineData("generate", "错误", "生成改正结果失败，没有导出 CSV 文件")]
    public Task CorrectionCommandReportsWhichPartFailed(string outcome, string title, string message) => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var session = await f.CreateSessionAsync(3);
        var path = f.File("command.csv");
        var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = path };
        // 选好保存位置后，会话在读取前被另一个窗口删除。
        IDataStorageService storage = outcome == "generate" ? new DeletedBeforeReading(f.Storage, () => f.DeleteElsewhereAsync(session.Id)) : f.Storage;
        var vm = f.Sessions(storage, outcome == "export" ? new FailingExporter() : null, dialogs);
        vm.SelectedCorrectionProfile = new OrthogonalityParams { Name = "参数", Unit = "nT", Offset = [1, 0, 0] };
        vm.FirstCorrectionChannels = "0,1,2";

        await vm.ApplyBatchCorrectionCommand.ExecuteAsync(session);

        var shown = Assert.Single(dialogs.Notifications);
        Assert.Equal(title, shown.Title);
        Assert.Contains(message, shown.Message);
        Assert.Equal(outcome == "export", shown.Message.Contains("不必重新生成"));
        Assert.Equal(outcome == "success", File.Exists(path));
        Assert.Equal(outcome == "generate" ? 0 : 1, (await f.Storage.GetCorrectionVersionIdsAsync(session.Id)).Count);
        Assert.False(vm.IsCorrecting);
    });

    /// <summary>改正结果已保存，导出前会话被另一个窗口删除：结果也随之删除，不能再让用户去重新导出。</summary>
    [Fact]
    public Task CorrectionCommandDoesNotSuggestExportingAgainWhenTheSessionIsGone() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var session = await f.CreateSessionAsync(3);
        var path = f.File("gone.csv");
        var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = path };
        var storage = new InterruptedStorage(f.Storage) { AfterCorrections = () => f.DeleteElsewhereAsync(session.Id) };
        var vm = f.Sessions(storage, dialogs: dialogs);
        await vm.RefreshSessionsCommand.ExecuteAsync(null);
        vm.SelectedCorrectionProfile = new OrthogonalityParams { Name = "参数", Unit = "nT", Offset = [1, 0, 0] };
        vm.FirstCorrectionChannels = "0,1,2";

        await vm.ApplyBatchCorrectionCommand.ExecuteAsync(session);

        var shown = Assert.Single(dialogs.Notifications);
        Assert.Contains("删除", shown.Message);
        Assert.DoesNotContain("重新导出", shown.Message);
        Assert.DoesNotContain("已保存", shown.Title);
        Assert.False(File.Exists(path));
        Assert.Empty(vm.Sessions);
        Assert.False(vm.IsCorrecting);
    });

    private sealed class DeletedBeforeReading(IDataStorageService inner, Func<Task> delete) : StorageDecorator(inner)
    {
        public override async Task<IReadOnlyList<MagnetometerReading>> GetReadingsAsync(string sessionId, DateTime? startTime = null, DateTime? endTime = null)
        {
            await delete();
            return await base.GetReadingsAsync(sessionId, startTime, endTime);
        }
    }

    // ---- 旧库的时间文本 ----

    [Fact]
    public Task AnalysisPlotsOldRowsWithDifferentOffsetsInUtcOrderFromOneOrigin() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var id = await f.StartAsync();
        using (var connection = new SqliteConnection(f.Database.ConnectionString))
        {
            connection.Open();
            foreach (var (value, text) in new[] { (10, "2025-11-02T01:59:59.0000000-04:00"), (11, "2025-11-02T01:00:00.0000000-05:00"), (12, "2025-11-02T01:00:01.0000000-05:00") })
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO readings (session_id, timestamp, data) VALUES ($s, $t, $d)";
                command.Parameters.AddWithValue("$s", id);
                command.Parameters.AddWithValue("$t", text);
                command.Parameters.AddWithValue("$d", $$"""{"values":[{{value}},20,30],"original":null,"isCalibrated":0,"isOrthoCorrected":0}""");
                command.ExecuteNonQuery();
            }
        }
        await f.Storage.EndSessionAsync(id);
        foreach (var pageSize in new[] { 1, 2, 100 })
        {
            var vm = new AnalysisViewModel(f.Storage) { ReadPageSize = pageSize };
            await vm.EnsureLoadedAsync();
            await vm.RunCommand.ExecuteAsync(null);

            Assert.False(vm.IsError, vm.StatusMessage);
            var row = Assert.Single(vm.Results);
            Assert.Equal([0d, 1, 2], row.Seconds);
            Assert.Equal([10d, 11, 12], row.Values);
            Assert.Equal(3600, row.Result.DriftPerHour, 6);
            Assert.Equal(10, row.Result.TrendIntercept, 9); // 趋势线在曲线的 0 秒处取值，两者原点相同
            Assert.Contains($"{Start.AddSeconds(-1).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} — {Start.AddSeconds(1).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}", vm.AnalysisSettingsText);
        }
    });
}
