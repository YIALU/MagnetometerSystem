using System.Collections.Concurrent;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>临时取证，不保留：不清理任何连接池，只让几个线程同时打开连接，看同一个底层连接会不会交给两个线程。</summary>
[Collection(ExclusiveTests.Name)]
public class PoolRaceProbeTests
{
    [Fact]
    public async Task ConcurrentOpensWithoutClearingPools_NeverShareAHandle()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pool-race-{Guid.NewGuid():N}.db");
        await new DatabaseInitializer(path).InitializeAsync();
        int shared = 0, failed = 0, rounds = 0;
        string? firstError = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (; clock.Elapsed < TimeSpan.FromSeconds(60) && shared + failed < 5; rounds++)
        {
            // 每轮换一个连接串，从空的连接池开始；8 个线程同时打开，全部打开后才关闭。
            var text = $"Data Source={path};Foreign Keys=True;Default Timeout={rounds + 10}";
            var handles = new ConcurrentDictionary<object, int>(ReferenceEqualityComparer.Instance);
            using var start = new Barrier(8);
            using var opened = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            {
                using var connection = new SqliteConnection(text);
                start.SignalAndWait();
                try
                {
                    connection.Open();
                    if (!handles.TryAdd(connection.Handle!, 0)) Interlocked.Increment(ref shared);
                }
                catch (Exception ex) { Interlocked.Increment(ref failed); firstError ??= ex.ToString(); }
                opened.SignalAndWait();
            })).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
            using var own = new SqliteConnection(text);
            SqliteConnection.ClearPool(own); // 此时没有线程在打开连接
        }
        Assert.True(shared + failed == 0, $"共 {rounds} 轮：{shared} 次拿到正在使用的连接，{failed} 次打开失败。{firstError}");
    }
}
