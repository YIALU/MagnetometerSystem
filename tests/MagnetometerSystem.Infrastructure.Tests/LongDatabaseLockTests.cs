using System.Diagnostics;
using Dapper;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>另一个程序长时间占着数据库写锁时的实时保存。</summary>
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
        await UseStorageAsync(new SqliteStorageService(_database, _bus));
    }

    private async Task UseStorageAsync(SqliteStorageService storage)
    {
        _storage?.Dispose();
        _storage = storage;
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
