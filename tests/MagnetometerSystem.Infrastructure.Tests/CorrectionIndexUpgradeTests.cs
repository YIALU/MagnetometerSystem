using Dapper;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>旧库补建改正结果的三列索引：不丢数据、说明进度、避开正在进行的采集。</summary>
public sealed class CorrectionIndexUpgradeTests : IDisposable
{
    private const string Index = "idx_corrected_version_reading";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "correction-index-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_directory, "readings.db");

    public CorrectionIndexUpgradeTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task NewDatabase_HasIndexInTheRequiredColumnOrder_AndDeletesUseIt()
    {
        var database = await InitializeAsync();
        Assert.Null(database.UpgradeNotice);
        using var connection = new SqliteConnection(database.ConnectionString);
        Assert.Equal(["session_id", "correction_profile_id", "original_reading_id"],
            await connection.QueryAsync<string>($"SELECT name FROM pragma_index_info('{Index}') ORDER BY seqno"));
        // 旧版本软件使用的逐条删除语句也能用上三列。
        var plan = (await connection.QueryAsync(
            "EXPLAIN QUERY PLAN DELETE FROM corrected_readings WHERE original_reading_id=1 AND session_id='s' AND correction_profile_id='p'"))
            .Select(row => (string)row.detail);
        Assert.Contains(plan, detail => detail.Contains(Index) && detail.Contains("original_reading_id=?"));
    }

    [Fact]
    public async Task ExistingDatabase_BuildsIndexWithProgressAndKeepsData()
    {
        var id = await CreateOldDatabaseAsync();
        var messages = new List<string>();
        var database = new DatabaseInitializer(DbPath) { UpgradeStarting = messages.Add };
        await database.InitializeAsync();
        Assert.Single(messages);
        Assert.True(await HasIndexAsync());

        using var storage = new SqliteStorageService(database, new DataBus());
        Assert.Equal(["legacy"], await storage.GetCorrectionVersionIdsAsync(id));
        Assert.Equal([11, 12], (await storage.GetCorrectedReadingsAsync(id, "legacy")).Select(r => r.CorrectedValues[0]));

        messages.Clear();
        await new DatabaseInitializer(DbPath) { UpgradeStarting = messages.Add }.InitializeAsync();
        Assert.Empty(messages); // 只建一次
    }

    [Fact]
    public async Task UpgradeIsDeferred_WhileAnotherInstanceRunsOrCollects()
    {
        var id = await CreateOldDatabaseAsync();
        var second = new DatabaseInitializer(DbPath) { AnotherInstanceRunning = true };
        await second.InitializeAsync();
        Assert.True(second.IsInitialized);
        Assert.NotNull(second.UpgradeNotice);
        Assert.False(await HasIndexAsync());

        using (var collecting = new SqliteStorageService(second, new DataBus()))
        {
            var live = await StartAsync(collecting);
            await InitializeAsync(); // 未报告其他实例，但会话锁说明正在采集
            Assert.False(await HasIndexAsync());

            // 索引推迟期间批量保存照常可用。
            var readings = await collecting.GetReadingsAsync(id);
            await collecting.SaveCorrectedReadingsAsync(readings.Select(r => CorrectedReading.FromOriginal(r, [r.ChannelValues[0] + 5], "legacy")));
            Assert.Equal([6, 7], (await collecting.GetCorrectedReadingsAsync(id, "legacy")).Select(r => r.CorrectedValues[0]));
            await collecting.EndSessionAsync(live);
        }
        await InitializeAsync();
        Assert.True(await HasIndexAsync());
    }

    [Fact]
    public async Task CollectionCannotStartWhileUpgradeIsRunning()
    {
        var database = await InitializeAsync();
        using var storage = new SqliteStorageService(database, new DataBus());
        using (DatabaseLocks.TryHoldUpgrade(DbPath))
            await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(storage));
        Assert.Empty(await storage.GetSessionsAsync());
        await storage.EndSessionAsync(await StartAsync(storage));
    }

    private static Task<string> StartAsync(SqliteStorageService storage) => storage.StartSessionAsync("会话", new SensorConfig
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
    }, new ConnectionConfig());

    private async Task<DatabaseInitializer> InitializeAsync()
    {
        var database = new DatabaseInitializer(DbPath);
        await database.InitializeAsync();
        return database;
    }

    /// <summary>v0.6.21 结构的数据库：没有三列索引和分代登记表，已有一个改正版本。</summary>
    private async Task<string> CreateOldDatabaseAsync()
    {
        await InitializeAsync();
        var id = Guid.NewGuid().ToString();
        using var connection = new SqliteConnection($"Data Source={DbPath}");
        await connection.ExecuteAsync($$"""
            DROP INDEX {{Index}};
            DROP TABLE correction_generations;
            INSERT INTO sessions (id, name, started_at, ended_at, sensor_type, sample_rate, channel_count, channel_names)
            VALUES (@id, 'old', '2026-10-07T08:00:00.0000000Z', '2026-10-07T08:00:02.0000000Z', 'Generic', 1, 1, '["A"]');
            INSERT INTO readings (id, session_id, timestamp, data) VALUES
                (1, @id, '2026-10-07T08:00:00.0000000Z', '{"values":[1]}'), (2, @id, '2026-10-07T08:00:01.0000000Z', '{"values":[2]}');
            INSERT INTO corrected_readings (original_reading_id, session_id, timestamp, correction_profile_id, data, corrected_at) VALUES
                (1, @id, '2026-10-07T08:00:00.0000000Z', 'legacy', '{"values":[11]}', '2026-10-07T09:00:00.0000000Z'),
                (2, @id, '2026-10-07T08:00:01.0000000Z', 'legacy', '{"values":[12]}', '2026-10-07T09:00:00.0000000Z');
            """, new { id });
        return id;
    }

    private async Task<bool> HasIndexAsync()
    {
        using var connection = new SqliteConnection($"Data Source={DbPath}");
        return await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name=@Index", new { Index }) == 1;
    }
}
