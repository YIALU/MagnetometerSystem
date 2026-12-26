using Dapper;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Tests;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>采集途中电脑时钟被调过的记录：真实 SQLite 上的写入时机、异常退出后的恢复、删除、旧库升级和写入失败。</summary>
public sealed class ClockJumpRecordTests : IAsyncLifetime
{
    private static readonly TimeSpan Hours8 = TimeSpan.FromHours(8);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "clock-jump-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _system = new();
    private string DbPath => Path.Combine(_directory, "readings.db");
    private DataBus _bus = null!;
    private SqliteStorageService _storage = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        await OpenAsync();
    }

    public Task DisposeAsync()
    {
        _storage.Dispose();
        TestPools.Clear(DbPath);
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>重新打开软件；上一个存储服务没有结束的会话等价于异常退出留下的。</summary>
    private async Task OpenAsync()
    {
        _storage?.Dispose();
        var database = new DatabaseInitializer(DbPath);
        await database.InitializeAsync();
        _bus = new DataBus { Clock = new AcquisitionClock(_system) };
        _storage = new SqliteStorageService(database, _bus, StorageBusyLimits.Default);
    }

    private Task<string> StartAsync() => _storage.StartSessionAsync("会话", new SensorConfig
    { Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"] }, new ConnectionConfig());

    /// <summary>保存一条由采集时钟打时间的读数，返回它的时间。</summary>
    private async Task<DateTime> SaveAsync(string session)
    {
        var at = _bus.Clock.Now;
        await _storage.SaveReadingsAsync([new MagnetometerReading { SessionId = session, Timestamp = at, SensorType = SensorType.Generic, ChannelValues = [1] }]);
        return at.ToUniversalTime();
    }

    private async Task<T> QueryAsync<T>(string sql, object? parameters = null)
    {
        await using var connection = new SqliteConnection($"Data Source={DbPath}");
        return (await connection.ExecuteScalarAsync<T>(sql, parameters))!;
    }

    private Task<long> CountEventsAsync() => QueryAsync<long>("SELECT COUNT(*) FROM session_clock_events");

    private async Task WaitForEventsAsync(long expected)
    {
        for (int i = 0; i < 300 && await CountEventsAsync() != expected; i++) await Task.Delay(10);
        Assert.Equal(expected, await CountEventsAsync());
    }

    private async Task<SessionInfo> SessionAsync(string id) => (await _storage.GetSessionsAsync()).Single(s => s.Id == id);

    [Fact]
    public async Task AJumpIsWrittenWhenItHappensAndListedWithTheSession()
    {
        var session = await StartAsync();
        await SaveAsync(session);
        _system.Advance(TimeSpan.FromMinutes(10));
        var at = _system.UtcNow;
        _system.Jump(-Hours8);
        await SaveAsync(session);
        await WaitForEventsAsync(1); // 会话还在进行，记录已经在数据库里

        _system.Advance(TimeSpan.FromMinutes(10));
        _system.Jump(Hours8);
        var last = await SaveAsync(session);
        await _storage.EndSessionAsync(session);

        var info = await SessionAsync(session);
        Assert.Equal([new ClockJump(at, -Hours8), new ClockJump(at.AddMinutes(10), Hours8)], info.ClockJumps);
        Assert.Equal(TimeSpan.FromMinutes(20), info.Duration);
        Assert.Equal(last, info.EndedAtUtc);
        Assert.Equal(3, info.TotalReadings);
    }

    [Fact]
    public async Task WithoutJumps_NothingIsRecorded()
    {
        var session = await StartAsync();
        foreach (var sync in new[] { -1, 1, -1 })
        {
            _system.Advance(Hours8);
            _system.Jump(TimeSpan.FromSeconds(sync));
            await SaveAsync(session);
        }
        await _storage.EndSessionAsync(session);
        Assert.Empty((await SessionAsync(session)).ClockJumps);
        Assert.Equal(0, await CountEventsAsync());
        Assert.Equal(_system.UtcNow, (await SessionAsync(session)).EndedAtUtc);
    }

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.SmallSync)]
    [InlineData(ClockJumps.Back)]
    [InlineData(ClockJumps.Forward)]
    public async Task ASessionLeftByACrashAfterAJumpStillEndsAtItsLastReading(int jumpSeconds)
    {
        var session = await StartAsync();
        await SaveAsync(session);
        // 会话比往回调的量更长：恢复时电脑时间晚于会话开始，但早于最后一条读数。
        _system.Advance(TimeSpan.FromHours(9));
        _system.Jump(TimeSpan.FromSeconds(jumpSeconds));
        await SaveAsync(session);
        if (Math.Abs(jumpSeconds) > 10) await WaitForEventsAsync(1);
        _system.Advance(TimeSpan.FromMinutes(1));
        var last = await SaveAsync(session);
        await OpenAsync();
        _system.Advance(TimeSpan.FromMinutes(1));

        await _storage.RecoverSessionAsync(session);
        var info = await SessionAsync(session);
        Assert.Equal(last, info.EndedAtUtc);
        Assert.Equal(TimeSpan.FromHours(9) + TimeSpan.FromMinutes(1) + (jumpSeconds == ClockJumps.SmallSync ? TimeSpan.FromSeconds(-1) : TimeSpan.Zero), info.Duration);
        Assert.Equal(3, info.TotalReadings);
    }

    [Fact]
    public async Task ReadingsFromADeviceAheadOfTheComputerAreStillLimitedWhenNothingWasMovedBack()
    {
        var session = await StartAsync();
        _system.Advance(TimeSpan.FromMinutes(10));
        await _storage.SaveReadingsAsync([new MagnetometerReading
            { SessionId = session, Timestamp = _system.UtcNow.AddDays(1), SensorType = SensorType.Generic, ChannelValues = [1] }]);
        await OpenAsync();
        await _storage.RecoverSessionAsync(session);
        Assert.Equal(_system.UtcNow, (await SessionAsync(session)).EndedAtUtc);
    }

    [Fact]
    public async Task ANewSessionStartsFromTheSystemTimeEvenIfTheLastOneWasMoved()
    {
        var first = await StartAsync();
        await SaveAsync(first);
        _system.Advance(TimeSpan.FromMinutes(1));
        _system.Jump(Hours8); // 把慢 8 小时的时钟改对
        await SaveAsync(first);
        await _storage.EndSessionAsync(first);

        var second = await StartAsync();
        Assert.Equal(_system.UtcNow, (await SessionAsync(second)).StartedAtUtc);
        Assert.Equal(_system.UtcNow, await SaveAsync(second));
        await _storage.EndSessionAsync(second);
        Assert.Empty((await SessionAsync(second)).ClockJumps);
        Assert.Single((await SessionAsync(first)).ClockJumps);
    }

    [Fact]
    public async Task AChangeAfterRecordingStoppedIsNotShownAsDuringRecording()
    {
        var session = await StartAsync();
        await SaveAsync(session);
        _system.Advance(TimeSpan.FromMinutes(1));
        var stopped = _bus.Clock.UtcNow;
        _system.Advance(TimeSpan.FromMinutes(1));
        _system.Jump(-Hours8);
        await _storage.EndSessionAsync(session, stopped);
        var info = await SessionAsync(session);
        Assert.Equal(stopped, info.EndedAtUtc);
        Assert.Empty(info.ClockJumps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 旧版本程序：一条级联语句，不认识这张表
    public async Task DeletingASessionRemovesItsRecordsOnly(bool byOldVersion)
    {
        var sessions = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            sessions.Add(await StartAsync());
            await SaveAsync(sessions[i]);
            _system.Jump(-Hours8);
            await SaveAsync(sessions[i]);
            await _storage.EndSessionAsync(sessions[i]);
        }
        Assert.Equal(2, await CountEventsAsync());

        if (byOldVersion)
            await QueryAsync<object>("PRAGMA foreign_keys=ON; DELETE FROM sessions WHERE id=@id", new { id = sessions[0] });
        else
            await _storage.DeleteSessionAsync(sessions[0], 2);
        Assert.Equal(sessions[1], await QueryAsync<string>("SELECT session_id FROM session_clock_events"));
        Assert.Equal(1, await CountEventsAsync());
        Assert.Single((await SessionAsync(sessions[1])).ClockJumps);
    }

    [Fact]
    public async Task AnOlderDatabaseGetsTheTableAndKeepsItsSessions()
    {
        var old = await StartAsync();
        var at = await SaveAsync(old);
        await _storage.EndSessionAsync(old);
        _storage.Dispose();
        await QueryAsync<object>("DROP TABLE session_clock_events"); // 0.6.41 及以前的数据库
        await OpenAsync();

        var info = await SessionAsync(old);
        Assert.Empty(info.ClockJumps);
        Assert.Equal((at, 1L), (info.EndedAtUtc!.Value, info.TotalReadings));
        var session = await StartAsync();
        _system.Jump(-Hours8);
        await SaveAsync(session);
        await WaitForEventsAsync(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailingToWriteTheRecordNeverAffectsTheReadings(bool recovers)
    {
        var faults = 0;
        _bus.AcquisitionFaulted += _ => faults++;
        await QueryAsync<object>("CREATE TRIGGER fail_event BEFORE INSERT ON session_clock_events BEGIN SELECT RAISE(ABORT, '测试'); END");
        var session = await StartAsync();
        await SaveAsync(session);
        _system.Advance(TimeSpan.FromMinutes(1));
        _system.Jump(-Hours8);
        for (int i = 0; i < 20; i++)
        {
            await SaveAsync(session);
            _system.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Null(_storage.WriteStatus.LastError);
        Assert.Equal(0, _storage.WriteStatus.PendingReadings);
        Assert.Equal(0, await CountEventsAsync());

        if (recovers) await QueryAsync<object>("DROP TRIGGER fail_event");
        await _storage.EndSessionAsync(session);
        var info = await SessionAsync(session);
        Assert.Equal(21, info.TotalReadings);
        Assert.Equal(TimeSpan.FromSeconds(80), info.Duration);
        Assert.Equal(recovers ? 1 : 0, info.ClockJumps.Count); // 停止时补写
        Assert.Equal(0, faults);
    }
}
