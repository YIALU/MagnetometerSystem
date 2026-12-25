using System.Diagnostics;
using Dapper;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>删除大会话：不长时间占用写锁；中途失败不留下看起来完整的会话，再次删除能继续。</summary>
[Collection(ExclusiveTests.Name)]
public sealed class LargeSessionDeletionTests : IAsyncLifetime
{
    private const string PendingMark = "删除未完成";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "large-delete-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_directory, "readings.db");
    private SqliteStorageService _live = null!;
    private SqliteStorageService _other = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _live = await OpenAsync();
        _other = await OpenAsync();
    }

    public Task DisposeAsync()
    {
        _live.Dispose();
        _other.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task SlowDeletion_DoesNotDelayAnotherInstancesLiveSaves()
    {
        const int rows = 6_000;
        var history = await CreateEndedSessionAsync(rows);
        await SlowDownDeletesAsync(TimeSpan.FromSeconds(4), rows);
        var live = await StartAsync(_live);
        await SaveAsync(_live, live, 0, 1);

        var deletion = _other.DeleteSessionAsync(history, rows);
        var longest = TimeSpan.Zero;
        var sent = 1;
        var sawLock = false;
        while (!deletion.IsCompleted)
        {
            var wait = Stopwatch.StartNew();
            await SaveAsync(_live, live, sent++, 1);
            if (wait.Elapsed > longest) longest = wait.Elapsed;
            // 确认已经删掉一部分再查看占用：查看会短暂取得会话锁，不能抢在删除开始之前。
            if (!sawLock && await CountAsync("readings", history) is > 0 and < rows)
                sawLock = (await _live.GetSessionDeletionInfoAsync(history)).Activity == SessionActivity.InUse;
            await Task.Delay(10);
        }
        await deletion;

        // 单次写入最多等 2 秒、共试 3 次；等待超过一次的上限就已接近停收。
        Assert.True(longest < TimeSpan.FromSeconds(2), $"实时保存最长等待 {longest.TotalSeconds:F2} 秒");
        Assert.True(sawLock, "删除期间没有持有会话锁");
        Assert.Equal(0, await CountAsync("readings", history));
        Assert.DoesNotContain(await _live.GetSessionsAsync(), s => s.Id == history);
        await _live.EndSessionAsync(live);
        Assert.Equal(Enumerable.Range(0, sent).Select(i => (double)i),
            (await _live.GetReadingsAsync(live)).Select(r => r.ChannelValues[0]).Order());
    }

    [Fact]
    public async Task Progress_CoversCorrectedResultsAndReadings_WithoutFlooding()
    {
        const int rows = 6_000;
        var id = await CreateEndedSessionAsync(rows, corrected: true);
        await SlowDownDeletesAsync(TimeSpan.FromSeconds(3), rows);
        var progress = new RecordingProgress();

        var elapsed = Stopwatch.StartNew();
        var deletion = _other.DeleteSessionAsync(id, rows, progress);
        var sawDeleting = false;
        while (!deletion.IsCompleted)
        {
            // 已删掉一部分、会话锁仍被持有：说明正在删除，不能让用户“再次删除”。
            if (!sawDeleting && progress.Reports.Any(p => p is { CorrectedResults: false, Deleted: > 0 and < rows }))
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _live.GetReadingsAsync(id));
                var text = (await _live.GetSessionsAsync()).Single(s => s.Id == id).ReadingsText;
                if (deletion.IsCompleted) break;
                Assert.Contains("正在删除", error.Message);
                Assert.DoesNotContain("再次删除", error.Message);
                Assert.Equal("正在删除", text);
                sawDeleting = true;
            }
            await Task.Delay(10);
        }
        await deletion;

        Assert.True(sawDeleting, "删除中途没有收到进度");
        var reports = progress.Reports.ToArray();
        Assert.Equal(reports.OrderByDescending(p => p.CorrectedResults).ThenBy(p => p.Deleted), reports);
        foreach (var stage in reports.GroupBy(p => p.CorrectedResults))
        {
            Assert.All(stage, p => Assert.Equal(rows, p.Total));
            Assert.Equal((0L, (long)rows), (stage.First().Deleted, stage.Last().Deleted));
            Assert.Equal(stage.Count(), stage.Distinct().Count());
        }
        Assert.Equal(2, reports.GroupBy(p => p.CorrectedResults).Count());
        Assert.True(reports.Length <= elapsed.ElapsedMilliseconds / 200 + 4, $"{elapsed.ElapsedMilliseconds} ms 内报告了 {reports.Length} 次");
    }

    /// <summary>在报告线程上直接记录，保留顺序。</summary>
    private sealed class RecordingProgress : IProgress<SessionDeletionProgress>
    {
        public System.Collections.Concurrent.ConcurrentQueue<SessionDeletionProgress> Reports { get; } = new();
        public void Report(SessionDeletionProgress value) => Reports.Enqueue(value);
    }

    [Fact]
    public async Task InterruptedDeletion_IsMarkedUnreadable_AndResumesInAnotherInstance()
    {
        var id = await CreateEndedSessionAsync(3_000, corrected: true);
        var untouched = await CreateEndedSessionAsync(5);
        await FailWhenDeletingReadingAsync(id, 2_500);

        await Assert.ThrowsAnyAsync<Exception>(() => _other.DeleteSessionAsync(id, 3_000));

        Assert.InRange(await CountAsync("readings", id), 1, 2_999);
        var session = (await _live.GetSessionsAsync()).Single(s => s.Id == id);
        Assert.Contains(PendingMark, session.Name); // 旧版本软件只能从名称看出来
        Assert.Contains(PendingMark, session.ReadingsText);
        await AssertPendingAsync(() => _live.GetReadingsAsync(id));
        await AssertPendingAsync(() => _live.GetReadingsPageAsync(id, DateTime.UnixEpoch, DateTime.UtcNow.AddDays(1), null, 10));
        await AssertPendingAsync(() => _live.GetCorrectedReadingsAsync(id));
        await AssertPendingAsync(() => _live.GetCorrectionVersionIdsAsync(id));
        await AssertPendingAsync(() => new CsvExporter(_live).ExportAsync(id, Path.Combine(_directory, "x.csv"), new ExportOptions()));

        // 重新打开软件后再次删除：条数以剩余的为准，从中断处继续。
        await ExecuteAsync("DROP TRIGGER fail_delete");
        using var restarted = await OpenAsync();
        var info = await restarted.GetSessionDeletionInfoAsync(id);
        Assert.Equal(SessionActivity.Ended, info.Activity);
        await restarted.DeleteSessionAsync(id, info.ActualReadings);

        Assert.Equal(untouched, Assert.Single(await _live.GetSessionsAsync()).Id);
        Assert.Equal(0, await CountAsync("readings", id));
        Assert.Equal(0, await CountAsync("corrected_readings", id));
        Assert.Equal(5, (await _live.GetReadingsAsync(untouched)).Count);
        Assert.False(File.Exists(DatabaseLocks.SessionPath(DbPath, id)));
    }

    [Fact]
    public async Task SessionBeingDeleted_RejectsNewRowsFromAnyVersion()
    {
        var id = await CreateEndedSessionAsync(3_000);
        await FailWhenDeletingReadingAsync(id, 2_500);
        await Assert.ThrowsAnyAsync<Exception>(() => _other.DeleteSessionAsync(id));

        // 旧版本程序不认识删除标记：写入必须失败并留在它的待写队列里，不能写进去再被删掉。
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(
            "INSERT INTO readings (session_id, timestamp, data) VALUES (@id, '2026-10-07T08:00:00.0000000Z', '{\"values\":[1]}')", new { id }));
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync("""
            INSERT INTO corrected_readings (original_reading_id, session_id, timestamp, correction_profile_id, data, corrected_at)
            VALUES (1, @id, '2026-10-07T08:00:00.0000000Z', 'v', '{"values":[1]}', '2026-10-07T08:00:00.0000000Z')
            """, new { id }));

        // 旧版本自己的删除（一条级联语句）仍能清理干净，不留下标记。
        await ExecuteAsync("DROP TRIGGER fail_delete");
        await ExecuteAsync("PRAGMA foreign_keys=ON; DELETE FROM sessions WHERE id=@id", new { id });
        Assert.Equal(0, await CountAsync("readings", id));
        Assert.Equal(0, await CountAsync("session_deletions", id));
    }

    /// <summary>名称里的说明是旧版本软件唯一能看到的标记，改名和改备注都不能把它盖掉。</summary>
    [Fact]
    public async Task SessionBeingDeleted_CannotBeRenamed()
    {
        var id = await CreateEndedSessionAsync(3_000);
        await FailWhenDeletingReadingAsync(id, 2_500);
        await Assert.ThrowsAnyAsync<Exception>(() => _other.DeleteSessionAsync(id));

        await AssertPendingAsync(() => _live.UpdateSessionAsync(id, "新名称", "新备注"));

        var stored = Assert.Single(await _live.GetSessionsAsync());
        Assert.Equal($"历史（{PendingMark}）", stored.Name);
        Assert.Null(stored.Notes);
    }

    [Fact]
    public async Task ChangedCount_LeavesSessionUnmarkedAndComplete()
    {
        var id = await CreateEndedSessionAsync(3);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _other.DeleteSessionAsync(id, 2));
        Assert.Equal("历史", Assert.Single(await _live.GetSessionsAsync()).Name);
        Assert.Equal(3, (await _live.GetReadingsAsync(id)).Count);
    }

    [Fact]
    public async Task SessionList_DistinguishesUnfinishedSessionsFromEmptyOnes()
    {
        var ended = await CreateEndedSessionAsync(1_234);
        var crashed = await OpenAsync();
        var interrupted = await StartAsync(crashed);
        await SaveAsync(crashed, interrupted, 0, 5);
        crashed.Dispose();
        var collecting = await StartAsync(_live);

        foreach (var storage in new[] { _live, _other })
        {
            var text = (await storage.GetSessionsAsync()).ToDictionary(s => s.Id, s => s.ReadingsText);
            Assert.Equal("1,234 条", text[ended]);
            Assert.Equal("未正常结束", text[interrupted]);
            Assert.Equal("采集中", text[collecting]);
        }
        // 查看列表不影响之后的判断。
        Assert.Equal(new SessionDeletionInfo(SessionActivity.Interrupted, 5), await _other.GetSessionDeletionInfoAsync(interrupted));
        await _live.EndSessionAsync(collecting);
        Assert.Equal("0 条", (await _other.GetSessionsAsync()).Single(s => s.Id == collecting).ReadingsText);
    }

    private static async Task AssertPendingAsync(Func<Task> read) =>
        Assert.Contains(PendingMark, (await Assert.ThrowsAsync<InvalidOperationException>(read)).Message);

    /// <summary>让每删除一条读数多花固定时间，等价于行数更多或磁盘更慢；按本机速度校准。</summary>
    private async Task SlowDownDeletesAsync(TimeSpan total, int rows)
    {
        await ExecuteAsync("CREATE TABLE slow (n INTEGER PRIMARY KEY)");
        await ExecuteAsync("INSERT INTO slow (n) WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM c WHERE n<2000) SELECT n FROM c");
        var sample = Stopwatch.StartNew();
        await ExecuteAsync("SELECT sum(a.n * b.n) FROM slow a, slow b");
        var perOuterRow = sample.Elapsed.TotalMilliseconds / 2000;
        var count = Math.Clamp((int)(total.TotalMilliseconds / rows / perOuterRow), 1, 2000);
        await ExecuteAsync($"CREATE TRIGGER slow_delete AFTER DELETE ON readings BEGIN SELECT sum(a.n * b.n) FROM slow a, slow b WHERE a.n <= {count}; END");
    }

    private Task FailWhenDeletingReadingAsync(string sessionId, int value) => ExecuteAsync($$"""
        CREATE TRIGGER fail_delete BEFORE DELETE ON readings WHEN OLD.session_id = '{{sessionId}}' AND OLD.data LIKE '%[{{value}}]%'
        BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END
        """);

    private async Task<string> CreateEndedSessionAsync(int count, bool corrected = false)
    {
        var id = await StartAsync(_other, "历史");
        await SaveAsync(_other, id, 0, count);
        if (corrected)
            await _other.SaveCorrectedReadingsAsync((await _other.GetReadingsAsync(id)).Select(r => CorrectedReading.FromOriginal(r, [r.ChannelValues[0] + 1], "v")));
        await _other.EndSessionAsync(id);
        return id;
    }

    private async Task ExecuteAsync(string sql, object? parameters = null)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath}");
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<long> CountAsync(string table, string id)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath}");
        return await connection.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table} WHERE session_id=@id", new { id });
    }

    private async Task<SqliteStorageService> OpenAsync()
    {
        var database = new DatabaseInitializer(DbPath);
        await database.InitializeAsync();
        return new SqliteStorageService(database, new DataBus());
    }

    private static Task<string> StartAsync(SqliteStorageService storage, string name = "采集") => storage.StartSessionAsync(name, new SensorConfig
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
    }, new ConnectionConfig());

    private static Task SaveAsync(SqliteStorageService storage, string id, int first, int count) =>
        storage.SaveReadingsAsync(Enumerable.Range(first, count).Select(i => new MagnetometerReading
        {
            SessionId = id, Timestamp = DateTime.UtcNow.AddMilliseconds(i), SensorType = SensorType.Generic, ChannelValues = [i]
        }));
}
