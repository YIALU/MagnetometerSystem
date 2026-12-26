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

    /// <summary>重新打开软件，采集时钟也是新的；上一个存储服务没有结束的会话等价于异常退出留下的。</summary>
    private async Task OpenAsync()
    {
        _storage?.Dispose();
        var database = new DatabaseInitializer(DbPath);
        await database.InitializeAsync();
        _bus = new DataBus { Clock = new AcquisitionClock(_system) };
        _storage = new SqliteStorageService(database, _bus, StorageBusyLimits.Default);
    }

    /// <param name="deviceTime">CTM 协议的会话，读数时间由设备给出。</param>
    private Task<string> StartAsync(bool deviceTime = false)
    {
        var ctm = ProtocolConfig.CreateCtmbs3X2000();
        return _storage.StartSessionAsync("会话", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = deviceTime ? 4 : 1,
            ChannelNamesOverride = deviceTime ? [.. ctm.DerivedChannelNames] : ["A"],
            ChannelUnitsOverride = deviceTime ? [.. ctm.DerivedChannelUnits] : ["nT"],
        }, new ConnectionConfig());
    }

    /// <summary>保存一条由采集时钟打时间的读数，返回它的时间；<paramref name="ahead"/> 是设备时间超前多少。</summary>
    private async Task<DateTime> SaveAsync(string session, bool deviceTime = false, TimeSpan ahead = default)
    {
        var at = _bus.Clock.UtcNow + ahead;
        await _storage.SaveReadingsAsync([new MagnetometerReading
            { SessionId = session, Timestamp = at, SensorType = SensorType.Generic, ChannelValues = deviceTime ? [1, 2, 3, 4] : [1] }]);
        return at;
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

    /// <summary>立即写的那次一直失败；跳变之后的读数已经存盘时，记录也必须在，随后异常退出仍能正确恢复。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadingsSavedAfterAJumpAreNeverWithoutItsRecord(bool deviceTime)
    {
        var session = await StartAsync(deviceTime);
        await SaveAsync(session, deviceTime);
        // 只有随第二条读数一起写才会成功。
        await QueryAsync<object>("CREATE TRIGGER only_with_readings BEFORE INSERT ON session_clock_events WHEN (SELECT COUNT(*) FROM readings) < 2 BEGIN SELECT RAISE(ABORT, '测试'); END");
        _system.Advance(TimeSpan.FromHours(9));
        _system.Jump(-Hours8);
        var last = await SaveAsync(session, deviceTime);
        Assert.Equal(1, await CountEventsAsync()); // 不等待

        await OpenAsync();
        _system.Advance(TimeSpan.FromMinutes(1));
        await _storage.RecoverSessionAsync(session);
        var info = await SessionAsync(session);
        Assert.Equal((last, 2L), (info.EndedAtUtc!.Value, info.TotalReadings));
        Assert.Equal(new ClockJump(last, -Hours8), Assert.Single(info.ClockJumps));
    }

    [Fact]
    public async Task AJumpAfterTheLastReadingIsCommittedWithTheEndOfTheSession()
    {
        var session = await StartAsync();
        await SaveAsync(session);
        await QueryAsync<object>("CREATE TRIGGER only_at_the_end BEFORE INSERT ON session_clock_events WHEN (SELECT ended_at FROM sessions WHERE id = NEW.session_id) IS NULL BEGIN SELECT RAISE(ABORT, '测试'); END");
        _system.Advance(TimeSpan.FromMinutes(1));
        _system.Jump(-Hours8);
        _bus.Clock.Check();
        _system.Advance(TimeSpan.FromMinutes(1));
        await _storage.EndSessionAsync(session);
        var info = await SessionAsync(session);
        Assert.Single(info.ClockJumps);
        Assert.Equal(TimeSpan.FromMinutes(2), info.Duration);
    }

    /// <summary>电脑打时间的会话取最后一条读数，记录丢了也不会截短。</summary>
    [Fact]
    public async Task AComputerTimedSessionDoesNotNeedTheRecordToRecover()
    {
        var session = await StartAsync();
        await SaveAsync(session);
        _system.Advance(TimeSpan.FromHours(9));
        _system.Jump(-Hours8);
        var last = await SaveAsync(session);
        await OpenAsync();
        await QueryAsync<object>("DELETE FROM session_clock_events");
        _system.Advance(TimeSpan.FromMinutes(1));
        await _storage.RecoverSessionAsync(session);
        Assert.Equal(last, (await SessionAsync(session)).EndedAtUtc);
    }

    /// <summary>设备时间不超前时取最后一条读数；超前 5 小时则到恢复时为止，与采集途中怎样调整过无关。</summary>
    [Theory]
    [InlineData(new int[0])]
    [InlineData(new[] { -5 })]
    [InlineData(new[] { -10, 10 })]
    [InlineData(new[] { ClockJumps.Back })]
    [InlineData(new[] { ClockJumps.Forward })]
    [InlineData(new[] { ClockJumps.Back, ClockJumps.Forward })]
    public async Task ADeviceAheadOfTheComputerNeverExtendsARecoveredSession(int[] changes)
    {
        foreach (var ahead in new[] { TimeSpan.Zero, TimeSpan.FromHours(5) })
        {
            var begun = _system.UtcNow;
            var session = await StartAsync(deviceTime: true);
            _system.Advance(TimeSpan.FromHours(9));
            var last = await SaveAsync(session, true, ahead);
            foreach (var change in changes)
            {
                _system.Jump(TimeSpan.FromSeconds(change));
                last = await SaveAsync(session, true, ahead);
                _system.Advance(TimeSpan.FromMinutes(1));
            }
            await OpenAsync();
            _system.Advance(TimeSpan.FromMinutes(1));
            await _storage.RecoverSessionAsync(session);
            var elapsed = TimeSpan.FromHours(9) + TimeSpan.FromMinutes(changes.Length + 1);
            Assert.Equal(ahead == TimeSpan.Zero ? last : begun + elapsed, (await SessionAsync(session)).EndedAtUtc);
        }
    }

    [Fact]
    public async Task AClockNowBeforeTheSessionStartedIsNotUsedToLimitIt()
    {
        var session = await StartAsync(deviceTime: true);
        _system.Advance(TimeSpan.FromMinutes(10));
        var last = await SaveAsync(session, true);
        await OpenAsync();
        _system.Jump(-Hours8); // 异常退出之后才调，没有记录
        await _storage.RecoverSessionAsync(session);
        Assert.Equal(last, (await SessionAsync(session)).EndedAtUtc);
    }

    /// <summary>正在进行的另一个会话有偏移，不影响恢复旧会话。</summary>
    [Theory]
    [InlineData(false, 3600)]
    [InlineData(true, 3600)]
    [InlineData(false, -3600)]
    [InlineData(true, -3600)]
    public async Task RecoveringWhileAnotherSessionHasAShiftGivesTheSameResult(bool deviceTime, int change)
    {
        var old = await StartAsync(deviceTime);
        _system.Advance(TimeSpan.FromMinutes(59));
        var last = await SaveAsync(old, deviceTime, deviceTime ? TimeSpan.FromHours(5) : default);
        await OpenAsync();
        _system.Advance(TimeSpan.FromHours(2));
        var current = await StartAsync();
        await SaveAsync(current);
        _system.Jump(TimeSpan.FromSeconds(change));
        await SaveAsync(current);
        Assert.NotEqual(_system.UtcNow, _bus.Clock.UtcNow);

        await _storage.RecoverSessionAsync(old);
        Assert.Equal(deviceTime ? _system.UtcNow : last, (await SessionAsync(old)).EndedAtUtc);
    }

    /// <summary>没有建成或没有结束的会话不能让之后的会话带着旧偏移。</summary>
    [Theory]
    [InlineData("写入会话行失败")]
    [InlineData("参数错误")]
    [InlineData("开始通知的订阅者抛出异常")]
    [InlineData("没有结束就释放")]
    public async Task ASessionThatNeverEndedDoesNotLeaveItsShiftBehind(string failure)
    {
        Action<string> fail = _ => throw new InvalidOperationException("测试");
        if (failure == "没有结束就释放") await StartAsync();
        else if (failure == "参数错误")
            await Assert.ThrowsAnyAsync<Exception>(() => _storage.StartSessionAsync("会话", new SensorConfig
                { Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"] }, null!));
        else
        {
            if (failure == "写入会话行失败") await QueryAsync<object>("CREATE TRIGGER fail_session BEFORE INSERT ON sessions BEGIN SELECT RAISE(ABORT, '测试'); END");
            else _bus.SessionStarted += fail;
            await Assert.ThrowsAnyAsync<Exception>(() => StartAsync());
            await QueryAsync<object>("DROP TRIGGER IF EXISTS fail_session");
            _bus.SessionStarted -= fail;
        }
        _system.Jump(-Hours8);
        if (failure == "没有结束就释放")
        {
            Assert.NotEqual(_system.UtcNow, _bus.Clock.UtcNow);
            _storage.Dispose();
            var database = new DatabaseInitializer(DbPath);
            await database.InitializeAsync();
            _storage = new SqliteStorageService(database, _bus, StorageBusyLimits.Default); // 同一个 DataBus
        }
        Assert.Equal(_system.UtcNow, _bus.Clock.UtcNow);

        var next = await StartAsync();
        Assert.Equal(_system.UtcNow, (await SessionAsync(next)).StartedAtUtc);
        Assert.Equal(_system.UtcNow, await SaveAsync(next));
        await _storage.EndSessionAsync(next);
        Assert.Empty((await SessionAsync(next)).ClockJumps);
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
        await SaveAsync(session);
        Assert.Equal(recovers ? 1 : 0, await CountEventsAsync()); // 随下一批读数补写
        await _storage.EndSessionAsync(session);
        var info = await SessionAsync(session);
        Assert.Equal(22, info.TotalReadings);
        Assert.Equal(TimeSpan.FromSeconds(80), info.Duration);
        Assert.Equal(recovers ? 1 : 0, info.ClockJumps.Count);
        Assert.Equal(0, faults);
    }
}
