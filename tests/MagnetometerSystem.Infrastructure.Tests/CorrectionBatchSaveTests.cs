using Dapper;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>批量保存改正结果：不挡住实时保存，中断后旧版本完整、新版本不出现，重试不重不漏。</summary>
public sealed class CorrectionBatchSaveTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "correction-batch-" + Guid.NewGuid().ToString("N"));
    private readonly DataBus _bus = new();
    private readonly List<Exception> _faults = [];
    private DatabaseInitializer _database = null!;
    private SqliteStorageService _storage = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _database = new DatabaseInitializer(Path.Combine(_directory, "readings.db"));
        await _database.InitializeAsync();
        _bus.AcquisitionFaulted += ex => { lock (_faults) _faults.Add(ex); };
        _storage = new SqliteStorageService(_database, _bus);
    }

    public async Task DisposeAsync()
    {
        await _storage.RetryPendingWritesAsync();
        _storage.Dispose();
        TestPools.Clear(_database.DatabasePath);
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task LargeBatch_DoesNotFaultLiveSavingStartedBeforeIt()
    {
        var history = await CreateHistoryAsync(24_000);
        var live = await StartAsync();
        await SaveAsync(live, 0, 1);

        var correcting = Task.Run(() => _storage.SaveCorrectedReadingsAsync(Correct(history, "v1", 1)));
        var (saved, savedDuringBatch) = await SaveLiveUntilAsync(live, 1, correcting);
        await correcting;

        Assert.Empty(_faults);
        Assert.True(savedDuringBatch > 0, "批量保存期间实时读数一条都没能提交");
        await AssertLiveCompleteAsync(live, saved);
        await AssertVersionCompleteAsync(history, "v1", 1);
    }

    [Fact]
    public async Task LiveSaving_Reading_CorrectionsAndSettings_AtTheSameTime_KeepEveryRowAndValue()
    {
        var history = await CreateHistoryAsync(12_000);
        var expected = history.Select(r => (r.Id, r.ChannelValues[0])).ToArray();
        var live = await StartAsync();
        var settings = new AppConfigService(_database);

        var correcting = Task.Run(() => _storage.SaveCorrectedReadingsAsync(Correct(history, "v1", 1)));
        var reading = Task.Run(async () =>
        {
            int rounds = 0;
            for (; rounds == 0 || !correcting.IsCompleted; rounds++)
                Assert.Equal(expected, (await _storage.GetReadingsAsync(history[0].SessionId)).Select(r => (r.Id, r.ChannelValues[0])));
            return rounds;
        });
        var saving = Task.Run(async () =>
        {
            int count = 0;
            for (; count == 0 || !correcting.IsCompleted; count++)
            {
                await settings.SetAsync($"concurrent.{count}", count);
                Assert.Equal(count, await settings.GetAsync<int>($"concurrent.{count}"));
            }
            return count;
        });
        var (saved, _) = await SaveLiveUntilAsync(live, 0, correcting);
        await correcting;
        Assert.True(await reading > 0);
        var settingCount = await saving;
        await _storage.EndSessionAsync(live);

        Assert.Empty(_faults);
        await AssertLiveCompleteAsync(live, saved);
        await AssertVersionCompleteAsync(history, "v1", 1);
        Assert.Equal(settingCount, await CountAsync("settings WHERE key LIKE 'concurrent.%'"));
        for (int i = 0; i < settingCount; i++) Assert.Equal(i, await settings.GetAsync<int>($"concurrent.{i}"));
    }

    [Fact]
    public async Task LiveSessionStartedDuringLargeBatch_SavesAndEndsWithEveryTailRow()
    {
        var history = await CreateHistoryAsync(6_000);
        var correcting = Task.Run(() => _storage.SaveCorrectedReadingsAsync(Correct(history, "v1", 1)));
        // 批量保存已经开始写库之后才开始采集。
        while (await CountAsync("corrected_readings") == 0 && !correcting.IsCompleted) await Task.Yield();
        Assert.False(correcting.IsCompleted, "批量保存一次性提交，未分批");

        var live = await StartAsync();
        var tail = Enumerable.Range(0, 20).Select(i => SaveAsync(live, i * 7, 7)).ToArray();
        await _storage.EndSessionAsync(live); // 不等批量任务，直接停止：尾批必须先提交
        Assert.All(tail, t => Assert.True(t.IsCompletedSuccessfully));
        await AssertLiveCompleteAsync(live, 140);
        Assert.Equal(140, (await _storage.GetSessionsAsync()).Single(s => s.Id == live).TotalReadings);

        await correcting;
        Assert.Empty(_faults);
        await AssertVersionCompleteAsync(history, "v1", 1);
    }

    [Fact]
    public async Task LiveSaveFailureDuringBatch_RetriesWithoutLossOrDuplicates()
    {
        var history = await CreateHistoryAsync(6_000);
        var live = await StartAsync();
        await SaveAsync(live, 0, 10);
        await ExecuteAsync($"CREATE TRIGGER live_failure BEFORE INSERT ON readings WHEN NEW.session_id = '{live}' BEGIN SELECT RAISE(ABORT, 'disk'); END;");

        var correcting = Task.Run(() => _storage.SaveCorrectedReadingsAsync(Correct(history, "v1", 1)));
        await Assert.ThrowsAnyAsync<Exception>(() => SaveAsync(live, 10, 1200));
        Assert.Single(_faults);
        Assert.Equal(1200, _storage.WriteStatus.PendingReadings);
        await ExecuteAsync("DROP TRIGGER live_failure;");
        await _storage.RetryPendingWritesAsync();
        await correcting;

        await AssertLiveCompleteAsync(live, 1210);
        await AssertVersionCompleteAsync(history, "v1", 1);
    }

    [Fact]
    public async Task InterruptedFirstGeneration_StaysHidden_AndRetryIsComplete()
    {
        var history = await CreateHistoryAsync(3_000);
        await _storage.SaveCorrectedReadingsAsync(Correct(history, "old", 1));
        var oldCsv = await ExportAsync(history, "old");

        // 中途写入失败，且清理也做不了 —— 等价于生成到一半时进程退出，半成品留在库里。
        await InterruptAfterAsync(history[2_000].Id);
        await Assert.ThrowsAsync<SqliteException>(() => _storage.SaveCorrectedReadingsAsync(Correct(history, "new", 2)));
        await RemoveInterruptAsync();

        Assert.Equal(["old"], await _storage.GetCorrectionVersionIdsAsync(history[0].SessionId));
        Assert.Empty(await _storage.GetCorrectedReadingsAsync(history[0].SessionId, "new"));
        Assert.All(await _storage.GetCorrectedReadingsAsync(history[0].SessionId), r => Assert.Equal("old", r.CorrectionProfileId));
        Assert.Equal(oldCsv, await ExportAsync(history, "old"));

        await _storage.SaveCorrectedReadingsAsync(Correct(history, "new", 2));
        Assert.Equal(["new", "old"], (await _storage.GetCorrectionVersionIdsAsync(history[0].SessionId)).Order());
        await AssertVersionCompleteAsync(history, "new", 2);
        Assert.Equal(oldCsv, await ExportAsync(history, "old"));
        Assert.Equal(6_000, await CountAsync("corrected_readings")); // 中断留下的半成品已清掉
    }

    [Fact]
    public async Task InterruptedRegenerationOfSameVersion_KeepsPreviousResultsWhole()
    {
        var history = await CreateHistoryAsync(3_000);
        await _storage.SaveCorrectedReadingsAsync(Correct(history, "v", 1));
        var before = await ExportAsync(history, "v");

        await InterruptAfterAsync(history[2_000].Id);
        await Assert.ThrowsAsync<SqliteException>(() => _storage.SaveCorrectedReadingsAsync(Correct(history, "v", 2)));
        await RemoveInterruptAsync();
        Assert.Equal(["v"], await _storage.GetCorrectionVersionIdsAsync(history[0].SessionId));
        Assert.Equal(before, await ExportAsync(history, "v")); // 不能是新旧数值的混合

        // 连续重生成：每次都完整替换，不残留上一代。
        foreach (var offset in new[] { 2, 3, 4 })
        {
            await _storage.SaveCorrectedReadingsAsync(Correct(history, "v", offset));
            Assert.Equal(["v"], await _storage.GetCorrectionVersionIdsAsync(history[0].SessionId));
            await AssertVersionCompleteAsync(history, "v", offset);
            Assert.Equal(3_000, await CountAsync("corrected_readings"));
        }
    }

    [Fact]
    public async Task SavingPartOfAnExistingVersion_KeepsItsOtherRows()
    {
        var history = await CreateHistoryAsync(1_500);
        await _storage.SaveCorrectedReadingsAsync(Correct(history, "v", 1));
        await _storage.SaveCorrectedReadingsAsync(Correct(history.Take(700).ToArray(), "v", 5));
        var stored = (await _storage.GetCorrectedReadingsAsync(history[0].SessionId, "v")).ToDictionary(r => r.OriginalReadingId);
        Assert.Equal(1_500, stored.Count);
        for (var i = 0; i < history.Count; i++)
            Assert.Equal(i + (i < 700 ? 5 : 1), stored[history[i].Id].CorrectedValues[0]);
    }

    [Fact]
    public async Task DuplicateOriginalIdsInOneSave_KeepOnlyTheLast()
    {
        var history = await CreateHistoryAsync(3);
        await _storage.SaveCorrectedReadingsAsync([.. Correct(history, "v", 1), .. Correct(history, "v", 2)]);
        await AssertVersionCompleteAsync(history, "v", 2);
    }

    [Fact]
    public async Task InvalidRowInALaterBatch_PublishesNothing()
    {
        var history = await CreateHistoryAsync(1_500);
        var corrected = Correct(history, "v", 1).ToList();
        corrected[1_400] = CorrectedReading.FromOriginal(new MagnetometerReading
            { Id = long.MaxValue, SessionId = history[0].SessionId, Timestamp = DateTime.UtcNow, ChannelValues = [0] }, [0], "v");
        await Assert.ThrowsAsync<ArgumentException>(() => _storage.SaveCorrectedReadingsAsync(corrected));
        Assert.Empty(await _storage.GetCorrectionVersionIdsAsync(history[0].SessionId));
        Assert.False(await _storage.HasCorrectedReadingsAsync(history[0].SessionId));
        Assert.Equal(0, await CountAsync("corrected_readings"));
    }

    [Fact]
    public async Task LiveSavingInAnotherInstance_IsNotFaultedByTheBatch()
    {
        // 另一个程序窗口不共享写入轮次，只能在批次之间的空档拿到数据库写锁。
        var history = await CreateHistoryAsync(12_000);
        var otherBus = new DataBus();
        var faults = 0;
        otherBus.AcquisitionFaulted += _ => Interlocked.Increment(ref faults);
        var otherDatabase = new DatabaseInitializer(_database.DatabasePath);
        await otherDatabase.InitializeAsync();
        using var other = new SqliteStorageService(otherDatabase, otherBus);
        var live = await other.StartSessionAsync("另一窗口", Config, new ConnectionConfig());

        var correcting = _storage.SaveCorrectedReadingsAsync(Correct(history, "v1", 1));
        var count = 0;
        while (!correcting.IsCompleted)
            await other.SaveReadingsAsync([new MagnetometerReading
                { SessionId = live, Timestamp = T0.AddMilliseconds(count), SensorType = SensorType.Generic, ChannelValues = [count++] }]);
        await correcting;
        await other.EndSessionAsync(live);

        Assert.Equal(0, faults);
        await AssertLiveCompleteAsync(live, count);
        await AssertVersionCompleteAsync(history, "v1", 1);
        // 同一数据库同时只有一个实例写改正结果。
        using (DatabaseLocks.TryHoldCorrection(_database.DatabasePath))
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.SaveCorrectedReadingsAsync(Correct(history, "v2", 1)));
    }

    [Fact]
    public async Task BatchSave_ReturnsToTheCallerBeforeWriting()
    {
        // 界面命令直接调用：同步写完才返回会卡住界面线程。
        var history = await CreateHistoryAsync(3_000);
        var saving = _storage.SaveCorrectedReadingsAsync(Correct(history, "v", 1));
        Assert.False(saving.IsCompleted);
        await saving;
        await AssertVersionCompleteAsync(history, "v", 1);
    }

    [Fact]
    public async Task FailureWhileSwitchingVersions_KeepsPreviousVersion()
    {
        var history = await CreateHistoryAsync(600);
        await _storage.SaveCorrectedReadingsAsync(Correct(history, "v", 1));
        await ExecuteAsync("CREATE TRIGGER switch_failure BEFORE UPDATE ON correction_generations WHEN NEW.state='ready' BEGIN SELECT RAISE(ABORT, 'switch'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => _storage.SaveCorrectedReadingsAsync(Correct(history, "v", 2)));
        await AssertVersionCompleteAsync(history, "v", 1);
        await ExecuteAsync("DROP TRIGGER switch_failure;");
        await _storage.SaveCorrectedReadingsAsync(Correct(history, "v", 2));
        await AssertVersionCompleteAsync(history, "v", 2);
    }

    [Fact]
    public async Task DeleteCorrectedReadings_RemovesReplacedVersionAndKeepsOthers()
    {
        var history = await CreateHistoryAsync(700);
        await _storage.SaveCorrectedReadingsAsync(Correct(history, "keep", 1));
        await _storage.SaveCorrectedReadingsAsync(Correct(history, "drop", 1));
        await _storage.SaveCorrectedReadingsAsync(Correct(history, "drop", 2));
        await _storage.DeleteCorrectedReadingsAsync(history[0].SessionId, "drop");
        Assert.Equal(["keep"], await _storage.GetCorrectionVersionIdsAsync(history[0].SessionId));
        Assert.Equal(700, await CountAsync("corrected_readings"));
        await _storage.DeleteCorrectedReadingsAsync(history[0].SessionId);
        Assert.False(await _storage.HasCorrectedReadingsAsync(history[0].SessionId));
        Assert.Equal(0, await CountAsync("correction_generations"));
    }

    [Fact]
    public async Task ProcessedHistory_RegeneratesFromOriginals_AndMissingOriginalKeepsSavedVersion()
    {
        var id = await _storage.StartSessionAsync("已处理的历史", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 3,
            ChannelNamesOverride = ["X", "Y", "Z"], ChannelUnitsOverride = ["nT", "nT", "nT"]
        }, new ConnectionConfig());
        // 保存的处理值已扣过一次偏移；条数超过一批，确认每一批都从原始值重算。
        await _storage.SaveReadingsAsync(Enumerable.Range(0, 600).Select(i => new MagnetometerReading
        {
            SessionId = id, Timestamp = T0.AddMilliseconds(i), SensorType = SensorType.Generic,
            ChannelValues = [i - 1, 20, 30], OriginalChannelValues = [i, 20, 30], IsOrthogonalityCorrected = true
        }));
        await _storage.WaitForPendingWritesAsync();
        var history = await _storage.GetReadingsAsync(id);
        var snapshot = new OrthogonalityCorrectionSnapshot(
            new OrthogonalityParams { Id = "p", Unit = "nT", Offset = [1, 0, 0] }, null, [0, 1, 2]);

        // 旧版软件重复扣除偏移的结果用的是同一版本标识，重新生成后应整代替换。
        await _storage.SaveCorrectedReadingsAsync(history.Select(r =>
            CorrectedReading.FromOriginal(r, [r.ChannelValues[0] - 1, 20, 30], snapshot.VersionId)));
        await _storage.SaveCorrectedReadingsAsync(await snapshot.ApplyBatchAsync(new OrthogonalityCorrector(), history));
        Assert.Equal(600, await CountAsync("corrected_readings"));
        await AssertVersionCompleteAsync(history, snapshot.VersionId, 0); // 等于只扣一次偏移的处理值
        async Task<(long, long, double, DateTime)[]> SavedAsync() =>
            (await _storage.GetCorrectedReadingsAsync(id, snapshot.VersionId))
                .Select(r => (r.Id, r.OriginalReadingId, r.CorrectedValues[0], r.CorrectedAt)).ToArray();
        var before = await SavedAsync();

        // 追加一条缺原始值的读数：整批拒绝，已保存的版本不变，也不留下半成品。
        await _storage.SaveReadingsAsync([new MagnetometerReading
        {
            SessionId = id, Timestamp = T0.AddSeconds(1), SensorType = SensorType.Generic,
            ChannelValues = [599, 20, 30], IsOrthogonalityCorrected = true
        }]);
        await _storage.EndSessionAsync(id);
        var withMissing = await _storage.GetReadingsAsync(id);
        Assert.True(OrthogonalityCorrector.IsMissingOriginal(withMissing[^1]));
        var error = await Assert.ThrowsAsync<ArgumentException>(async () => await _storage.SaveCorrectedReadingsAsync(
            await snapshot.ApplyBatchAsync(new OrthogonalityCorrector(), withMissing)));
        Assert.Contains("缺少原始值", error.Message);
        Assert.Equal([snapshot.VersionId], await _storage.GetCorrectionVersionIdsAsync(id));
        Assert.Equal(before, await SavedAsync());
        Assert.Equal(600, await CountAsync("corrected_readings"));
        Assert.Equal(0, await CountAsync("correction_generations WHERE state <> 'ready'"));
    }

    private Task InterruptAfterAsync(long originalId) => ExecuteAsync($"""
        CREATE TRIGGER interrupt_insert BEFORE INSERT ON corrected_readings WHEN NEW.original_reading_id = {originalId} BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
        CREATE TRIGGER interrupt_cleanup BEFORE DELETE ON corrected_readings BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
        """);

    private Task RemoveInterruptAsync() => ExecuteAsync("DROP TRIGGER interrupt_insert; DROP TRIGGER interrupt_cleanup;");

    /// <summary>逐条追加并等待提交，直到批量任务结束。返回总条数和批量任务未结束时已提交的条数。</summary>
    private async Task<(int Total, int DuringBatch)> SaveLiveUntilAsync(string live, int next, Task batch)
    {
        int during = 0;
        while (!batch.IsCompleted)
        {
            await SaveAsync(live, next++, 1);
            if (!batch.IsCompleted) during++;
        }
        return (next, during);
    }

    private async Task<IReadOnlyList<MagnetometerReading>> CreateHistoryAsync(int count)
    {
        var id = await StartAsync();
        await SaveAsync(id, 0, count);
        await _storage.EndSessionAsync(id);
        return await _storage.GetReadingsAsync(id);
    }

    private static IReadOnlyList<CorrectedReading> Correct(IReadOnlyList<MagnetometerReading> readings, string version, double offset) =>
        readings.Select(r => CorrectedReading.FromOriginal(r, [r.ChannelValues[0] + offset], version)).ToArray();

    private async Task AssertLiveCompleteAsync(string id, int count)
    {
        Assert.Equal(0, _storage.WriteStatus.PendingReadings);
        Assert.Equal(Enumerable.Range(0, count).Select(i => (double)i), (await _storage.GetReadingsAsync(id)).Select(r => r.ChannelValues[0]));
    }

    private async Task AssertVersionCompleteAsync(IReadOnlyList<MagnetometerReading> history, string version, double offset)
    {
        var stored = await _storage.GetCorrectedReadingsAsync(history[0].SessionId, version);
        Assert.Equal(history.Select(r => r.Id), stored.Select(r => r.OriginalReadingId).Order());
        Assert.All(stored, r => Assert.Equal(version, r.CorrectionProfileId));
        var values = stored.ToDictionary(r => r.OriginalReadingId, r => r.CorrectedValues[0]);
        Assert.All(history, r => Assert.Equal(r.ChannelValues[0] + offset, values[r.Id]));
    }

    private async Task<string[]> ExportAsync(IReadOnlyList<MagnetometerReading> history, string version)
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".csv");
        await new CsvExporter(_storage).ExportAsync(history[0].SessionId, path,
            new ExportOptions { Source = ExportDataSource.Corrected, CorrectionProfileId = version });
        return await File.ReadAllLinesAsync(path);
    }

    private static readonly SensorConfig Config = new()
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
    };
    private Task<string> StartAsync() => _storage.StartSessionAsync("会话", Config, new ConnectionConfig());

    private static readonly DateTime T0 = new(2026, 10, 7, 8, 0, 0, DateTimeKind.Utc);
    private Task SaveAsync(string id, int first, int count) =>
        _storage.SaveReadingsAsync(Enumerable.Range(first, count).Select(i => new MagnetometerReading
        {
            SessionId = id, Timestamp = T0.AddMilliseconds(i), SensorType = SensorType.Generic, ChannelValues = [i]
        }));

    private async Task ExecuteAsync(string sql)
    {
        using var connection = SqliteConnections.Open(_database.ConnectionString); // 与被测代码并发打开，走同一入口
        await connection.ExecuteAsync(sql);
    }

    private async Task<long> CountAsync(string table)
    {
        using var connection = SqliteConnections.Open(_database.ConnectionString); // 与被测代码并发打开，走同一入口
        return await connection.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table}");
    }
}
