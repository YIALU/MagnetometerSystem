using System.Diagnostics;
using Dapper;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>多个存储对象访问同一数据库，等价于多个程序实例。</summary>
public sealed class SessionDeletionSafetyTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "session-delete-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_directory, "readings.db");
    private SqliteStorageService _collecting = null!;
    private SqliteStorageService _other = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _collecting = await OpenAsync();
        _other = await OpenAsync();
    }

    public Task DisposeAsync()
    {
        _collecting.Dispose();
        _other.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AnotherInstanceCannotDeleteSessionBeingCollected_AndCollectionContinues()
    {
        var id = await StartAsync(_collecting);
        await SaveAsync(_collecting, id, 0, 3);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => _other.DeleteSessionAsync(id));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => _collecting.DeleteSessionAsync(id));

        await SaveAsync(_collecting, id, 3, 1);
        await _collecting.EndSessionAsync(id);
        Assert.Equal([0, 1, 2, 3], (await _other.GetReadingsAsync(id)).Select(r => r.ChannelValues[0]));
        Assert.Equal(0, _collecting.WriteStatus.PendingReadings);
    }

    [Fact]
    public async Task DeletionInfo_CountsStoredRowsWhileTotalIsStillZero()
    {
        var id = await StartAsync(_collecting);
        await SaveAsync(_collecting, id, 0, 3);
        Assert.Equal(0, (await _other.GetSessionsAsync()).Single().TotalReadings);
        Assert.Equal(new SessionDeletionInfo(SessionActivity.InUse, 3), await _other.GetSessionDeletionInfoAsync(id));

        await _collecting.EndSessionAsync(id);
        Assert.Equal(new SessionDeletionInfo(SessionActivity.Ended, 3), await _other.GetSessionDeletionInfoAsync(id));
        await _other.DeleteSessionAsync(id, 3);
        Assert.Empty(await _other.GetSessionsAsync());
        Assert.Equal(0, await CountReadingsAsync(id));
    }

    [Fact]
    public async Task CrashedSession_MustBeRecoveredBeforeDeletion()
    {
        var crashed = await OpenAsync();
        var id = await StartAsync(crashed);
        await SaveAsync(crashed, id, 0, 5);
        crashed.Dispose(); // 没有结束会话就释放，等价于进程退出后系统释放锁

        Assert.Equal(new SessionDeletionInfo(SessionActivity.Interrupted, 5), await _other.GetSessionDeletionInfoAsync(id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _other.DeleteSessionAsync(id, 5));
        Assert.Equal(5, await CountReadingsAsync(id));

        Assert.Equal(new SessionDeletionInfo(SessionActivity.Ended, 5), await _other.RecoverSessionAsync(id));
        var session = (await _other.GetSessionsAsync()).Single(s => s.Id == id);
        Assert.Equal(5, session.TotalReadings);
        Assert.True(session.Duration >= TimeSpan.Zero);
        Assert.Equal([0, 1, 2, 3, 4], (await _other.GetReadingsAsync(id)).Select(r => r.ChannelValues[0]));

        await _other.DeleteSessionAsync(id, 5);
        Assert.Equal(0, await CountReadingsAsync(id));
    }

    [Fact]
    public async Task ActiveSession_CannotBeRecoveredByAnotherInstance()
    {
        var id = await StartAsync(_collecting);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _other.RecoverSessionAsync(id));
        Assert.Null((await _other.GetSessionsAsync()).Single().EndedAt);
        await _collecting.EndSessionAsync(id);
    }

    [Fact]
    public async Task UnfinishedSessionWithoutLockRecord_StaysUnverifiedAfterInspection()
    {
        // 旧版本创建的会话：没有结束信息，也没有锁文件。
        var id = await InsertSessionFromOldVersionAsync();
        for (var i = 0; i < 2; i++)
            Assert.Equal(new SessionDeletionInfo(SessionActivity.Unverified, 1), await _other.GetSessionDeletionInfoAsync(id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _other.DeleteSessionAsync(id));

        await _other.RecoverSessionAsync(id);
        // 确认框打开期间旧版本仍在写入：条数对不上，不能删除。
        await ExecuteAsync("INSERT INTO readings (session_id, timestamp, data) VALUES (@id, '2026-10-07T08:00:01.0000000Z', '{\"values\":[2]}')", new { id });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _other.DeleteSessionAsync(id, 1));
        Assert.Equal(2, await CountReadingsAsync(id));
        await _other.DeleteSessionAsync(id, 2);
        Assert.Equal(0, await CountReadingsAsync(id));
    }

    [Fact]
    public async Task UndeterminableLock_IsTreatedAsInUse()
    {
        var id = await InsertSessionFromOldVersionAsync();
        Directory.CreateDirectory(DatabaseLocks.SessionPath(DbPath, id)); // 锁文件位置打不开
        Assert.Equal(SessionActivity.InUse, (await _other.GetSessionDeletionInfoAsync(id)).Activity);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _other.RecoverSessionAsync(id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _other.DeleteSessionAsync(id));
        Assert.Equal(1, await CountReadingsAsync(id));
    }

    [Fact]
    public async Task LockThatCannotBeRegistered_AbortsStartWithoutCreatingSession()
    {
        await File.WriteAllTextAsync(DbPath + ".locks", "占住目录名");
        await Assert.ThrowsAsync<IOException>(() => StartAsync(_collecting));
        Assert.Empty(await _other.GetSessionsAsync());
        File.Delete(DbPath + ".locks");
    }

    [Fact]
    public async Task LockHeldByRealProcess_BlocksDeletionUntilThatProcessIsKilled()
    {
        var crashed = await OpenAsync();
        var id = await StartAsync(crashed);
        await SaveAsync(crashed, id, 0, 2);
        crashed.Dispose();

        using var holder = await StartLockHolderAsync(DatabaseLocks.SessionPath(DbPath, id));
        try
        {
            Assert.Equal(SessionActivity.InUse, (await _other.GetSessionDeletionInfoAsync(id)).Activity);
            await Assert.ThrowsAsync<InvalidOperationException>(() => _other.DeleteSessionAsync(id));
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
            await holder.WaitForExitAsync();
        }
        // Windows 可能在进程退出后稍晚才放开文件；此前按正在使用处理。等待条件成立，超时仍未释放则失败。
        var released = Stopwatch.StartNew();
        SessionDeletionInfo info;
        while ((info = await _other.GetSessionDeletionInfoAsync(id)).Activity == SessionActivity.InUse && released.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(20);
        Assert.Equal(new SessionDeletionInfo(SessionActivity.Interrupted, 2), info);
    }

    /// <summary>启动独立进程独占锁文件，返回时已持有。</summary>
    private static async Task<Process> StartLockHolderAsync(string path)
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe")
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                    $"$f=[IO.File]::Open('{path}','Open','ReadWrite','None'); [Console]::Out.WriteLine('ready'); Start-Sleep 120" }
            }
            : new ProcessStartInfo("sh") { ArgumentList = { "-c", $"exec 9<>'{path}'; flock -x 9; echo ready; exec sleep 120" } };
        start.RedirectStandardOutput = true;
        start.UseShellExecute = false;
        var process = Process.Start(start)!;
        Assert.Equal("ready", (await process.StandardOutput.ReadLineAsync())?.Trim());
        return process;
    }

    private async Task<string> InsertSessionFromOldVersionAsync()
    {
        var id = Guid.NewGuid().ToString();
        await ExecuteAsync("""
            INSERT INTO sessions (id, name, started_at, sensor_type, sample_rate, channel_count, channel_names)
            VALUES (@id, 'old', '2026-10-07T08:00:00.0000000Z', 'Generic', 1, 1, '["A"]');
            INSERT INTO readings (session_id, timestamp, data) VALUES (@id, '2026-10-07T08:00:00.5000000Z', '{"values":[1]}');
            """, new { id });
        return id;
    }

    private async Task ExecuteAsync(string sql, object parameters)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath}");
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<long> CountReadingsAsync(string id)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath}");
        return await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM readings WHERE session_id=@id", new { id });
    }

    private async Task<SqliteStorageService> OpenAsync()
    {
        var database = new DatabaseInitializer(DbPath);
        await database.InitializeAsync();
        return new SqliteStorageService(database, new DataBus());
    }

    private static Task<string> StartAsync(SqliteStorageService storage) => storage.StartSessionAsync("采集", new SensorConfig
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
    }, new ConnectionConfig());

    private static Task SaveAsync(SqliteStorageService storage, string id, int first, int count) =>
        storage.SaveReadingsAsync(Enumerable.Range(first, count).Select(i => new MagnetometerReading
        {
            SessionId = id, Timestamp = DateTime.UtcNow.AddMilliseconds(i), SensorType = SensorType.Generic, ChannelValues = [i]
        }));
}
