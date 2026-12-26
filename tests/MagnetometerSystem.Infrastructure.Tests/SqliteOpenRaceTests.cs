using System.Diagnostics;
using System.Text.RegularExpressions;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>
/// Microsoft.Data.Sqlite 10.0.5：连接从池里取出到登记使用者之间，另一个线程打开连接时会把它当成泄漏的回收，
/// 两个线程就拿到同一个底层连接。产品代码必须经过统一入口打开，避免两个线程同时处于这一步。
/// </summary>
[Collection(ExclusiveTests.Name)]
public class SqliteOpenRaceTests
{
    [Fact]
    public void ConcurrentOpens_NeverShareAHandle()
    {
        // 去掉入口里的锁时，这个写法在 CI 上 4 秒约 1.6 万轮出现 3 次共用；次数不稳定，所以这里只断言加锁后没有。
        var (rounds, shared, failed) = Race(SqliteConnections.Open, threads: 4, TimeSpan.FromSeconds(10));
        Assert.True((shared, failed) == (0, 0), $"共 {rounds} 轮：{shared} 次共用底层连接，{failed} 次打开失败");
    }

    [Fact]
    public void ProductCode_OpensConnectionsOnlyThroughTheSharedEntry()
    {
        // 反馈服务器是单独部署的程序，不引用 Infrastructure。
        var direct = new Regex(@"new\s+SqliteConnection\s*\(|SqliteConnection\??\s+\w+\s*=\s*new\s*\(|SqliteFactory|ClearAllPools|ClearPool\b");
        var source = Path.Combine(FindRepositoryRoot(), "src");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(source, f).Replace('\\', '/'))
            .Where(f => !f.Contains("/obj/") && !f.Contains("/bin/") && !f.StartsWith("MagnetometerSystem.Feedback.Server/"))
            .Where(f => direct.IsMatch(File.ReadAllText(Path.Combine(source, f))));

        Assert.Equal(["MagnetometerSystem.Infrastructure/Database/SqliteConnections.cs"], files);
    }

    /// <summary>
    /// 每轮从空的连接池开始，几个线程同时打开，全部打开后才关闭：一个线程新建连接、还没登记使用者时，
    /// 下一个线程发现池空，会先检查有没有“泄漏”的连接。返回轮数、共用底层连接的次数和打开失败的次数。
    /// </summary>
    private static (int Rounds, int Shared, int Failed) Race(Func<string, SqliteConnection> open, int threads, TimeSpan duration)
    {
        int rounds = 0, shared = 0, failed = 0, started = 0, finished = 0;
        bool stop = false;
        string text = "";
        var opened = new SqliteConnection?[threads];

        void OpenOne(int index)
        {
            try { opened[index] = open(text); }
            catch (Exception ex) when (ex is SqliteException or ObjectDisposedException) { opened[index] = null; }
            Interlocked.Increment(ref finished);
        }

        var racers = Enumerable.Range(1, threads - 1).Select(index => new Thread(() =>
        {
            for (int seen = 0; ;)
            {
                var wait = new SpinWait();
                int next;
                while ((next = Volatile.Read(ref started)) == seen) wait.SpinOnce(-1);
                if (Volatile.Read(ref stop)) return;
                seen = next;
                OpenOne(index);
            }
        }) { IsBackground = true }).ToArray();
        foreach (var racer in racers) racer.Start();

        var clock = Stopwatch.StartNew();
        for (; clock.Elapsed < duration; rounds++)
        {
            // 内存库新建更快，每秒能跑更多轮；这种写法仍经过连接池。
            text = $"Data Source=file:race?mode=memory;Foreign Keys=True;Default Timeout={10 + rounds}";
            Volatile.Write(ref finished, 0);
            Volatile.Write(ref started, started + 1);
            OpenOne(0);
            var wait = new SpinWait();
            while (Volatile.Read(ref finished) != threads) wait.SpinOnce(-1);

            failed += opened.Count(c => c == null);
            var handles = opened.Where(c => c != null).Select(c => (object)c!.Handle!).ToArray();
            shared += handles.Length - handles.Distinct(ReferenceEqualityComparer.Instance).Count();
            foreach (var connection in opened) connection?.Dispose();
            using var own = new SqliteConnection(text);
            SqliteConnection.ClearPool(own); // 此时没有线程在打开连接
        }
        Volatile.Write(ref stop, true);
        Volatile.Write(ref started, started + 1);
        foreach (var racer in racers) racer.Join();
        return (rounds, shared, failed);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "build.ps1"))) return directory.FullName;
        throw new FileNotFoundException("找不到 build.ps1");
    }
}
