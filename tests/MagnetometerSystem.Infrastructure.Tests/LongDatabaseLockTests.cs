using System.Diagnostics;
using Dapper;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>另一个程序长时间占着数据库写锁或写入跟不上采集时的实时保存。</summary>
// 结束会话的总时限包含排队时间。保留本组并发写入和真实锁竞争，避免其他测试库的磁盘排队干扰计时。
[Collection(ExclusiveTests.Name)]
public sealed class LongDatabaseLockTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "long-lock-" + Guid.NewGuid().ToString("N"));
    private readonly DataBus _bus = new();
    private readonly List<Exception> _faults = [];
    private DatabaseInitializer _database = null!;
    private SqliteStorageService _storage = null!;
    private string _session = "";
    private int _next;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _database = new DatabaseInitializer(Path.Combine(_directory, "readings.db"));
        await _database.InitializeAsync();
        _bus.AcquisitionFaulted += error => { lock (_faults) _faults.Add(error); };
    }

    /// <param name="limits">不指定时用产品的上限。</param>
    private async Task StartAsync(StorageBusyLimits? limits = null)
    {
        _storage = limits is null ? new SqliteStorageService(_database, _bus) : new SqliteStorageService(_database, _bus, limits);
        _session = await _storage.StartSessionAsync("会话", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
        }, new ConnectionConfig());
    }

    public async Task DisposeAsync()
    {
        if (_storage.WriteStatus.LastError != null) await _storage.RetryPendingWritesAsync();
        _storage.Dispose();
        TestPools.Clear(_database.DatabasePath);
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task LockHeldLongerThanTheOldLimit_DoesNotStopRecording_AndEveryReadingIsSavedInOrder()
    {
        await StartAsync();
        var saves = new List<Task>();
        using (Occupy())
        {
            // 以前最多等 3 次、共约 6.6 秒就停止采集。
            for (var held = Stopwatch.StartNew(); held.Elapsed < TimeSpan.FromSeconds(8); await Task.Delay(50))
                saves.Add(SaveNext(2));
            lock (_faults) Assert.Empty(_faults);
        }
        await Task.WhenAll(saves).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Empty(_faults);
        await AssertAllSavedInOrderAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReachingEitherLimit_StopsRecording_KeepsEverything_AndRetrySavesInOrder(bool timeLimit)
    {
        await StartAsync(timeLimit
            ? new StorageBusyLimits(TimeSpan.FromMilliseconds(500), long.MaxValue)
            : new StorageBusyLimits(TimeSpan.FromHours(1), 1_000));
        // 停止采集的通知发出时，排在后面的批次还没有转入保留列表；此时提交的尾批不能插到它们前面。
        _bus.AcquisitionFaulted += _ => Observe(SaveNext(3));
        using (Occupy())
        {
            Observe(SaveNext(2));
            // 内存上限也在交接批次时检查。先让 SQLite 确实报告占用，再追加到上限，核对原占用错误。
            if (!timeLimit) await WaitUntilAsync(() => _storage.WriteStatus.IsDatabaseBusy);
            for (int i = 1; i < 20; i++) Observe(SaveNext(2));
            await WaitUntilAsync(() => _storage.WriteStatus.LastError != null);
            await WaitUntilAsync(() => _storage.WriteStatus.PendingReadings == 43);
            Assert.False(_storage.WriteStatus.IsDatabaseBusy);
            Assert.Equal(5, Assert.IsType<SqliteException>(Assert.Single(_faults)).SqliteErrorCode);
            Assert.Equal(0, _storage.WriteStatus.SavedReadings);
        }
        await _storage.RetryPendingWritesAsync();
        await _storage.EndSessionAsync(_session);

        await AssertAllSavedInOrderAsync();
        var session = Assert.Single(await _storage.GetSessionsAsync());
        Assert.Equal(43, session.TotalReadings);
        Assert.NotNull(session.EndedAt);
    }

    [Theory]
    [InlineData(1)] // 正好达到上限
    [InlineData(2)] // 跨过上限，整批都要保留
    public async Task SlowWriterWithoutBusy_StopsAtTheByteLimitAndRetriesOnlyUncommittedRows(int arriving)
    {
        long one = StorageBusyLimits.EstimateBytes(new MagnetometerReading { ChannelValues = [0] });
        await StartAsync(new StorageBusyLimits(TimeSpan.Zero, 3 * one));
        // 没有被占用，即便占用等待上限为零也允许继续写；已提交的读数不再占用待写额度。
        await SaveNext(2);
        await SaveNext(2);
        Task queued;
        var turn = _database.WriteTurns.Turn;
        await turn.WaitAsync(); // 卡住下一次写入，不持有 SQLite 写锁。
        try
        {
            queued = SaveNext(2);
            Assert.False(queued.IsCompleted);
            Assert.True(_bus.TryPublishAcquisitionReading(new MagnetometerReading()));
            Assert.Null(_storage.WriteStatus.LastError);
            Assert.Equal(2, _storage.WriteStatus.PendingReadings);

            var reachingLimit = SaveNext(arriving);
            Assert.False(_bus.TryPublishAcquisitionReading(new MagnetometerReading()));
            var error = Assert.IsType<IOException>(Assert.Single(_faults));
            Assert.Contains("内存上限", error.Message);
            Assert.False(_storage.WriteStatus.IsDatabaseBusy);
            Assert.Equal(error.Message, _storage.WriteStatus.LastError);
            Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => reachingLimit.WaitAsync(TimeSpan.FromSeconds(3))));
            // 在故障前已接纳、此时才交来的尾批也必须重试，不能再次通知停收。
            await Assert.ThrowsAsync<IOException>(() => SaveNext(1).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Single(_faults);
            Assert.Equal(4, _storage.WriteStatus.SavedReadings);
            Assert.Equal(3 + arriving, _storage.WriteStatus.PendingReadings);
            await Assert.ThrowsAsync<IOException>(() => _storage.WaitForPendingWritesAsync());
        }
        finally { turn.Release(); }

        await Assert.ThrowsAsync<IOException>(() => queued.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(4, (await _storage.GetReadingsAsync(_session)).Count);
        await _storage.RetryPendingWritesAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await _storage.EndSessionAsync(_session);
        Assert.Single(_faults);
        Assert.Null(_storage.WriteStatus.LastError);
        Assert.Equal(_next, _storage.WriteStatus.SavedReadings);
        Assert.Equal(_next, Assert.Single(await _storage.GetSessionsAsync()).TotalReadings);
        await AssertAllSavedInOrderAsync();
    }

    [Fact]
    public async Task StoppingWhileWaiting_GivesUpSoon_AndRetryBehavesAsBefore()
    {
        await StartAsync(new StorageBusyLimits(TimeSpan.FromHours(1), long.MaxValue));
        using (Occupy())
        {
            Observe(SaveNext(2));
            await WaitUntilAsync(() => _storage.WriteStatus.IsDatabaseBusy);
            // 约 5 秒，不是采集中的上限；等待方先到时报超时，写入方先到时报保存失败。
            var error = await Assert.ThrowsAnyAsync<Exception>(() => _storage.EndSessionAsync(_session)).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(error is TimeoutException or IOException, error.ToString());
            await WaitUntilAsync(() => _storage.WriteStatus.LastError != null);
            // 仍被占用时点重试：再次报告失败，不会按采集中的上限一直等。
            await Assert.ThrowsAnyAsync<Exception>(() => _storage.RetryPendingWritesAsync()).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(2, _storage.WriteStatus.PendingReadings);
            Assert.Null(Assert.Single(await _storage.GetSessionsAsync()).EndedAt);
            Assert.True(DatabaseLocks.IsSessionHeld(_database.DatabasePath, _session)); // 其他窗口仍不能删除
        }
        await _storage.RetryPendingWritesAsync();
        await _storage.EndSessionAsync(_session);
        await AssertAllSavedInOrderAsync();
        Assert.Equal(2, Assert.Single(await _storage.GetSessionsAsync()).TotalReadings);
        Assert.False(DatabaseLocks.IsSessionHeld(_database.DatabasePath, _session));
    }

    [Fact]
    public async Task EndingASession_WaitsLikeOtherShortWrites_AndKeepsTheSessionLockUntilItIsWritten()
    {
        await StartAsync();
        await SaveNext(2);
        Task ending;
        using (Occupy())
        {
            // 读数都已保存，只有结束会话这一步碰上占用。
            ending = _storage.EndSessionAsync(_session);
            await Task.Delay(3000); // 以前最多等 2 秒
            Assert.False(ending.IsCompleted, "没有等占用解除就放弃了");
            Assert.True(DatabaseLocks.IsSessionHeld(_database.DatabasePath, _session));
        }
        await ending.WaitAsync(TimeSpan.FromSeconds(10));
        var session = Assert.Single(await _storage.GetSessionsAsync());
        Assert.NotNull(session.EndedAt);
        Assert.Equal(2, session.TotalReadings);
        Assert.False(DatabaseLocks.IsSessionHeld(_database.DatabasePath, _session));
    }

    [Fact]
    public async Task EndingASession_GivesUpInTime_AndCanBeRepeated()
    {
        await StartAsync();
        await SaveNext(2);
        Task[] queued;
        using (Occupy())
        {
            // 前面排着很多设置写入时也不多等。
            var settings = new AppConfigService(_database);
            queued = Enumerable.Range(0, 10).Select(i => settings.SetAsync($"queued.{i}", i)).ToArray();
            var clock = Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<SqliteException>(() => _storage.EndSessionAsync(_session));
            Assert.Equal(5, error.SqliteErrorCode);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"用了 {clock.Elapsed.TotalSeconds:F1} 秒"); // 预计最多约 7 秒；余量留给繁忙的机器
            Assert.Null(Assert.Single(await _storage.GetSessionsAsync()).EndedAt);
            Assert.True(DatabaseLocks.IsSessionHeld(_database.DatabasePath, _session));
        }
        await _storage.EndSessionAsync(_session);
        Assert.NotNull(Assert.Single(await _storage.GetSessionsAsync()).EndedAt);
        Assert.False(DatabaseLocks.IsSessionHeld(_database.DatabasePath, _session));
        // 设置有没有写入不是这里要核对的；等它们结束再删除临时数据库。
        foreach (var setting in queued) try { await setting; } catch (SqliteException) { }
    }

    [Theory]
    [InlineData(-10, -60, -10)] // 停收后过了一阵才保存成功：记停收的时间
    [InlineData(-60, -10, -10)] // 不早于最后一条读数
    [InlineData(-10, 3600, 0)]  // 设备时间超前：不晚于现在
    [InlineData(null, -60, 0)]  // 没有给出停收时间：现在，与以前相同
    public async Task EndedAt_IsWhenAcquisitionStopped(int? stopped, int reading, int expected)
    {
        await StartAsync();
        var now = DateTime.UtcNow;
        await ExecuteAsync("UPDATE sessions SET started_at = '2026-01-01T00:00:00.0000000Z'"); // 结束时间不早于开始，让会话早就开始
        await _storage.SaveReadingsAsync([new MagnetometerReading
            { SessionId = _session, Timestamp = now.AddSeconds(reading), SensorType = SensorType.Generic, ChannelValues = [0] }]);
        await _storage.EndSessionAsync(_session, stopped is { } s ? now.AddSeconds(s) : null);

        var ended = Assert.Single(await _storage.GetSessionsAsync()).EndedAtUtc!.Value;
        if (expected == 0) Assert.InRange(ended, now, DateTime.UtcNow);
        else Assert.InRange(ended, now.AddSeconds(expected).AddMilliseconds(-2), now.AddSeconds(expected).AddMilliseconds(2));
    }

    [Fact]
    public async Task ShortWrites_GetTheirTurnWhileTheLiveSaveIsWaiting()
    {
        await StartAsync();
        var settings = new AppConfigService(_database);
        Task live, setting;
        using (Occupy())
        {
            live = SaveNext(1);
            await WaitUntilAsync(() => _storage.WriteStatus.IsDatabaseBusy);
            // 实时保存等待期间会让出轮次，不是占着等到底。
            Assert.True(await _database.WriteTurns.Turn.WaitAsync(TimeSpan.FromSeconds(10)));
            _database.WriteTurns.Turn.Release();
            setting = settings.SetAsync("while.busy", 7);
            Assert.False(setting.IsCompleted);
        }
        await Task.WhenAll(live, setting).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(7, await settings.GetAsync<int>("while.busy"));
        Assert.Empty(_faults);
        await AssertAllSavedInOrderAsync();
    }

    [Fact]
    public async Task OtherErrors_StillStopRecordingWithoutWaiting()
    {
        await StartAsync(new StorageBusyLimits(TimeSpan.FromHours(1), long.MaxValue));
        await ExecuteAsync("CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;");
        var error = await Assert.ThrowsAsync<SqliteException>(() => SaveNext(1).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("disk failure", error.Message);
        Assert.Single(_faults);
        Assert.Equal(1, _storage.WriteStatus.PendingReadings);
        Assert.False(_storage.WriteStatus.IsDatabaseBusy);
        await ExecuteAsync("DROP TRIGGER refuse;");
        await _storage.RetryPendingWritesAsync();
        await AssertAllSavedInOrderAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        using var connection = SqliteConnections.Open(_database.ConnectionString);
        await connection.ExecuteAsync(sql);
    }

    /// <summary>不等这次保存；它的失败由各用例从存储状态核对。</summary>
    private static void Observe(Task save) => _ = save.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var clock = Stopwatch.StartNew(); !condition(); await Task.Delay(15))
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "等待存储状态超时");
    }

    /// <summary>接着上次的序号再保存几条，通道值就是序号。</summary>
    private Task SaveNext(int count) => _storage.SaveReadingsAsync(Enumerable.Range(0, count).Select(_ => new MagnetometerReading
    {
        SessionId = _session, Timestamp = DateTime.UtcNow, SensorType = SensorType.Generic, ChannelValues = [_next++]
    }).ToArray());

    /// <summary>按写入数据库的先后（自增 ID）核对序号：无缺漏、无重复、顺序不变。</summary>
    private async Task AssertAllSavedInOrderAsync()
    {
        using var connection = SqliteConnections.Open(_database.ConnectionString);
        var values = await connection.QueryAsync<double>("SELECT CAST(json_extract(data, '$.values[0]') AS REAL) FROM readings ORDER BY id");
        Assert.Equal(Enumerable.Range(0, _next).Select(i => (double)i), values);
        Assert.Equal(0, _storage.WriteStatus.PendingReadings);
    }

    /// <summary>另一个程序占着数据库写锁，释放时回滚。</summary>
    private IDisposable Occupy()
    {
        var connection = SqliteConnections.Open($"Data Source={_database.DatabasePath}");
        connection.BeginTransaction();
        return connection;
    }
}
