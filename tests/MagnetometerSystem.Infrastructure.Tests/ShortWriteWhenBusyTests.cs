using System.Diagnostics;
using Dapper;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using AppSettings = MagnetometerSystem.Infrastructure.Configuration.AppSettings;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>设置、偏好、命令目录和会话名称备注：数据库正忙时等到写入为止，不占住调用线程，也不挤占实时保存。</summary>
public sealed class ShortWriteWhenBusyTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "short-write-" + Guid.NewGuid().ToString("N"));
    private readonly DataBus _bus = new();
    private DatabaseInitializer _database = null!;
    private SqliteStorageService _storage = null!;
    private AppConfigService _settings = null!;
    private UserPreferencesService _preferences = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _database = new DatabaseInitializer(Path.Combine(_directory, "readings.db"));
        await _database.InitializeAsync();
        _storage = new SqliteStorageService(_database, _bus);
        _settings = new AppConfigService(_database);
        _preferences = new UserPreferencesService(_database);
    }

    public Task DisposeAsync()
    {
        _storage.Dispose();
        TestPools.Clear(_database.DatabasePath);
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task EveryShortWrite_WaitsForAnotherProgramLongerThanTwoSeconds()
    {
        var session = await StartAsync();
        await _settings.SetAsync("cas", "old");
        Task<bool> changed, rejected;
        Task[] writes;
        using (Occupy())
        {
            changed = Task.Run(() => _settings.TrySetRawAsync("cas", "\"old\"", "\"new\""));
            rejected = Task.Run(() => _settings.TrySetRawAsync("cas", "\"不是库中的内容\"", "\"wrong\""));
            writes =
            [
                changed, rejected,
                Task.Run(() => _settings.SetAsync("single", 7)),
                Task.Run(() => _settings.SaveSettingsAsync(new AppSettings { ChartRefreshRate = 60, ThemeName = "Dark" })),
                Task.Run(() => _preferences.SetPreferenceAsync("order", new[] { 2, 1 })),
                Task.Run(() => _storage.UpdateSessionAsync(session, "新名称", "新备注")),
            ];
            await Task.Delay(3000); // 连接自带的等待上限是 2 秒
        }
        await Task.WhenAll(writes);

        Assert.True(await changed);
        Assert.False(await rejected); // 比较再写入的含义不变：内容不符就不写，也不重试
        Assert.Equal("new", await _settings.GetAsync<string>("cas"));
        Assert.Equal(7, await _settings.GetAsync<int>("single"));
        var settings = await _settings.LoadSettingsAsync();
        Assert.Equal((60, "Dark"), (settings.ChartRefreshRate, settings.ThemeName));
        Assert.Equal([2, 1], await _preferences.GetPreferenceAsync<int[]>("order"));
        var stored = Assert.Single(await _storage.GetSessionsAsync());
        Assert.Equal(("新名称", "新备注"), (stored.Name, stored.Notes));
    }

    [Fact]
    public async Task CalibrationWrites_WaitForAnotherProgramToo()
    {
        var calibration = new SqliteCalibrationRepository(_database);
        await calibration.SaveOrthogonalityProfileAsync(new OrthogonalityParams { Id = "old", Name = "旧", Unit = "nT" });
        await calibration.SaveCalibrationProfileAsync(new CalibrationParams { Id = "old", Name = "旧" });
        var record = new OrthogonalityCalibrationRecord { DeviceId = "探头", SessionId = "s", MatrixJson = "[]", CreatedAt = DateTime.UtcNow };
        var first = await calibration.SaveOrthogonalityCalibrationAsync(record);
        Task<int> second;
        Task[] writes;
        using (Occupy())
        {
            writes =
            [
                Task.Run(() => calibration.SaveOrthogonalityProfileAsync(new OrthogonalityParams { Id = "new", Name = "新", Unit = "nT" })),
                Task.Run(() => calibration.DeleteOrthogonalityProfileAsync("old")),
                Task.Run(() => calibration.SaveCalibrationProfileAsync(new CalibrationParams { Id = "new", Name = "新" })),
                Task.Run(() => calibration.DeleteCalibrationProfileAsync("old")),
                second = Task.Run(() => calibration.SaveOrthogonalityCalibrationAsync(record)),
            ];
            await Task.Delay(3000); // 连接自带的等待上限是 2 秒
        }
        await Task.WhenAll(writes);

        Assert.Equal("新", Assert.Single(await calibration.GetOrthogonalityProfilesAsync()).Name);
        Assert.Equal("新", Assert.Single(await calibration.GetCalibrationProfilesAsync()).Name);
        Assert.Equal(first + 1, await second);
        Assert.Equal(2, (await calibration.GetOrthogonalityHistoryAsync("探头")).Count);
    }

    [Fact]
    public async Task ShortWrites_ReturnToTheCallerWhileWaiting_AndKeepTheirOrder()
    {
        var session = await StartAsync();
        Task[] writes;
        Task exit;
        using (Occupy())
        {
            // 界面命令直接调用：等待期间不能占住界面线程；连续修改时最后一次必须最后写入。
            writes =
            [
                .. Enumerable.Range(1, 10).Select(i => _settings.SetAsync("last", i)),
                .. Enumerable.Range(1, 10).Select(i => _preferences.SetPreferenceAsync("last", i)),
                _storage.UpdateSessionAsync(session, "名称", null),
            ];
            exit = _settings.SaveSettingsAsync(new AppSettings());
            Assert.All([.. writes, exit], w => Assert.False(w.IsCompleted));
        }
        await exit; // 退出时最后保存设置：等到它完成，先前发出的修改都已写入，不会随进程退出丢失
        Assert.Equal(10, await _settings.GetAsync<int>("last"));
        Assert.Equal(10, await _preferences.GetPreferenceAsync<int>("last"));
        Assert.Equal("名称", Assert.Single(await _storage.GetSessionsAsync()).Name);
        await Task.WhenAll(writes);
    }

    [Fact]
    public async Task WriteGivesUpWithTheOriginalError_WhenTheDatabaseStaysLocked()
    {
        using var occupied = Occupy();
        var clock = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<SqliteException>(() => Task.Run(() => _settings.SetAsync("never", 1)));
        Assert.Equal(5, error.SqliteErrorCode);
        Assert.InRange(clock.Elapsed.TotalSeconds, 4, 20); // 有总时限，关闭程序时不会一直等
    }

    [Fact]
    public async Task OtherErrors_AreNotRetried_AndSettingsAreSavedAllOrNothing()
    {
        await _settings.SaveSettingsAsync(new AppSettings { ChartRefreshRate = 30, ThemeName = "Default" });
        using (var connection = SqliteConnections.Open(_database.ConnectionString))
            await connection.ExecuteAsync("CREATE TRIGGER refuse BEFORE UPDATE ON settings WHEN NEW.key = 'ui.theme' BEGIN SELECT RAISE(ABORT, 'disk'); END;");
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<SqliteException>(() => _settings.SaveSettingsAsync(new AppSettings { ChartRefreshRate = 60, ThemeName = "Dark" }));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), "不是数据库忙，却在重试");
        Assert.Equal(30, (await _settings.LoadSettingsAsync()).ChartRefreshRate);
    }

    [Fact]
    public async Task LiveSave_WaitsForAtMostOneQueuedShortWrite()
    {
        var session = await StartAsync();
        using (var connection = SqliteConnections.Open(_database.ConnectionString))
            await connection.ExecuteAsync("""
                CREATE TABLE write_order (id INTEGER PRIMARY KEY, kind TEXT);
                CREATE TRIGGER order_live AFTER INSERT ON readings BEGIN INSERT INTO write_order(kind) VALUES ('live'); END;
                CREATE TRIGGER order_setting AFTER INSERT ON settings BEGIN INSERT INTO write_order(kind) VALUES ('setting'); END;
                """);
        Task[] settings; Task live;
        await _database.WriteTurns.Turn.WaitAsync(); // 正在写一个批次
        try
        {
            settings = Enumerable.Range(0, 30).Select(i => _settings.SetAsync($"queued.{i}", i)).ToArray();
            live = _storage.SaveReadingsAsync([new MagnetometerReading
                { SessionId = session, Timestamp = DateTime.UtcNow, SensorType = SensorType.Generic, ChannelValues = [1] }]);
            await Task.Delay(1000); // 等后台的实时保存排上轮次
        }
        finally { _database.WriteTurns.Turn.Release(); }
        await Task.WhenAll([live, .. settings]);

        using var check = SqliteConnections.Open(_database.ConnectionString);
        var order = (await check.QueryAsync<string>("SELECT kind FROM write_order ORDER BY id")).ToList();
        Assert.Equal(31, order.Count);
        Assert.InRange(order.IndexOf("live"), 0, 1);
    }

    [Fact]
    public async Task SubscriberErrorAfterTheDatabaseIsWritableAgain_DoesNotFailCommittedWrites()
    {
        var session = await StartAsync();
        int notified = 0, faults = 0;
        _bus.AcquisitionFaulted += _ => Interlocked.Increment(ref faults);
        _database.WritableAgain += () => throw new InvalidOperationException("订阅方出错");
        _database.WritableAgain += () => Interlocked.Increment(ref notified);
        // 批次处理完（包括通知订阅方）之后才发布这个状态。
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.WriteStatusChanged += status => { if (status.SavedReadings > 0) processed.TrySetResult(); };

        await GiveUpAsync();
        await _storage.SaveReadingsAsync([new MagnetometerReading
            { SessionId = session, Timestamp = DateTime.UtcNow, SensorType = SensorType.Generic, ChannelValues = [1] }]);
        await processed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, notified); // 前一个订阅方出错，后一个仍收到
        Assert.Equal(0, faults);   // 没有停止采集
        Assert.Equal((1L, 0L, (string?)null), (_storage.WriteStatus.SavedReadings, _storage.WriteStatus.PendingReadings, _storage.WriteStatus.LastError));
        await _storage.RetryPendingWritesAsync(); // 没有保留已落库的批次，重试不会重复写入
        using (var check = SqliteConnections.Open(_database.ConnectionString))
            Assert.Equal(1, await check.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM readings"));

        await GiveUpAsync();
        await _settings.SetAsync("after", 7);
        Assert.Equal(2, notified);
        Assert.Equal(7, await _settings.GetAsync<int>("after"));

        async Task GiveUpAsync()
        {
            using var occupied = Occupy();
            await Assert.ThrowsAsync<SqliteException>(() => _settings.SetAsync("never", 1));
        }
    }

    /// <summary>另一个程序占着数据库写锁，释放时回滚。</summary>
    private IDisposable Occupy()
    {
        var connection = SqliteConnections.Open($"Data Source={_database.DatabasePath}");
        connection.BeginTransaction();
        return connection;
    }

    private Task<string> StartAsync() => _storage.StartSessionAsync("会话", new SensorConfig
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
    }, new ConnectionConfig());
}
