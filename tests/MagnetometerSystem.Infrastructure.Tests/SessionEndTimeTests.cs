using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>电脑时钟在采集期间被调过时的会话结束时间；没有调过时与以前相同。</summary>
public sealed class SessionEndTimeTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "session-end-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new();
    private string DbPath => Path.Combine(_directory, "readings.db");
    private DataBus _bus = null!;
    private SqliteStorageService _storage = null!;
    private string _session = "";
    private DateTime _started;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _storage = await OpenAsync();
        _started = _clock.UtcNow;
        _session = await _storage.StartSessionAsync("会话", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
        }, new ConnectionConfig());
    }

    public Task DisposeAsync()
    {
        _storage.Dispose();
        TestPools.Clear(DbPath);
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    private async Task<SqliteStorageService> OpenAsync()
    {
        var database = new DatabaseInitializer(DbPath);
        await database.InitializeAsync();
        _bus = new DataBus { Clock = new AcquisitionClock(_clock) };
        return new SqliteStorageService(database, _bus, StorageBusyLimits.Default);
    }

    private Task SaveAsync(DateTime timestamp) => _storage.SaveReadingsAsync([new MagnetometerReading
        { SessionId = _session, Timestamp = timestamp, SensorType = SensorType.Generic, ChannelValues = [1] }]);

    private static async Task<SessionInfo> OnlySessionAsync(IDataStorageService storage) => Assert.Single(await storage.GetSessionsAsync());

    [Theory]
    [InlineData(ClockJumps.None, 1200)]
    [InlineData(ClockJumps.SmallSync, 1199)] // 小幅对时：仍用电脑时间
    [InlineData(ClockJumps.Back, 1200)]
    [InlineData(ClockJumps.Forward, 1200)]
    public async Task DurationIsTheTimeActuallyElapsed(int jumpSeconds, int expectedSeconds)
    {
        await SaveAsync(_clock.UtcNow);
        _clock.Advance(TimeSpan.FromMinutes(10));
        _clock.Jump(TimeSpan.FromSeconds(jumpSeconds));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _storage.EndSessionAsync(_session);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), (await OnlySessionAsync(_storage)).Duration);
    }

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.SmallSync)]
    [InlineData(ClockJumps.Back)]
    [InlineData(ClockJumps.Forward)]
    public async Task ReadingsSavedOnBothSidesOfTheChange_AreNeverAfterTheEnd(int jumpSeconds)
    {
        _clock.Advance(TimeSpan.FromMinutes(10));
        var before = _clock.UtcNow;
        await SaveAsync(before);
        _clock.Jump(TimeSpan.FromSeconds(jumpSeconds));
        var after = _bus.Clock.UtcNow; // 解析器打时间用的时钟
        await SaveAsync(after);
        await _storage.EndSessionAsync(_session);

        var session = await OnlySessionAsync(_storage);
        Assert.Equal(before > after ? before : after, session.EndedAtUtc);
        // 读数时间戳照原样保存。
        Assert.Equal([before, after], (await _storage.GetReadingsAsync(_session)).OrderBy(r => r.Id).Select(r => r.Timestamp.ToUniversalTime()));
    }

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.SmallSync)]
    [InlineData(ClockJumps.Back)]
    [InlineData(ClockJumps.Forward)]
    public async Task ChangeAfterRecordingStopped_KeepsTheStopTime(int jumpSeconds)
    {
        await SaveAsync(_clock.UtcNow);
        _clock.Advance(TimeSpan.FromMinutes(10));
        var stopped = _clock.UtcNow;
        _clock.Jump(TimeSpan.FromSeconds(jumpSeconds));
        await _storage.EndSessionAsync(_session, stopped);
        Assert.Equal(stopped, (await OnlySessionAsync(_storage)).EndedAtUtc);
    }

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.SmallSync)]
    [InlineData(ClockJumps.Back)]
    [InlineData(ClockJumps.Forward)]
    public async Task EmptySession_NeverEndsBeforeItStarted(int jumpSeconds)
    {
        _clock.Jump(TimeSpan.FromSeconds(jumpSeconds));
        await _storage.EndSessionAsync(_session);
        Assert.Equal(TimeSpan.Zero, (await OnlySessionAsync(_storage)).Duration);
    }

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.Back)]
    public async Task ReadingFromADeviceClockAheadOfTheComputer_StillDoesNotExtendTheSession(int jumpSeconds)
    {
        _clock.Advance(TimeSpan.FromMinutes(10));
        await SaveAsync(_clock.UtcNow.AddDays(1));
        _clock.Jump(TimeSpan.FromSeconds(jumpSeconds));
        await _storage.EndSessionAsync(_session);
        Assert.Equal(TimeSpan.FromMinutes(10), (await OnlySessionAsync(_storage)).Duration);
    }

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.SmallSync)]
    [InlineData(ClockJumps.Back)]
    [InlineData(ClockJumps.Forward)]
    public async Task RecoveredSession_EndsAtTheLastReading(int jumpSeconds)
    {
        _clock.Advance(TimeSpan.FromMinutes(10));
        var last = _clock.UtcNow;
        await SaveAsync(last);
        _storage.Dispose(); // 没有结束会话，等价于异常退出
        _clock.Advance(TimeSpan.FromMinutes(1));
        _clock.Jump(TimeSpan.FromSeconds(jumpSeconds));

        using var next = await OpenAsync();
        await next.RecoverSessionAsync(_session);
        Assert.Equal(last, (await OnlySessionAsync(next)).EndedAtUtc);

        // 已经结束的会话不再改写。
        _clock.Jump(TimeSpan.FromDays(1));
        await next.RecoverSessionAsync(_session);
        Assert.Equal(last, (await OnlySessionAsync(next)).EndedAtUtc);
    }
}
