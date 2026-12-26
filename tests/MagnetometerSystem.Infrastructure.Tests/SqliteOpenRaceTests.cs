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
    public async Task ConcurrentOpens_NeverShareAHandle()
    {
        var path = Path.Combine(Path.GetTempPath(), $"open-race-{Guid.NewGuid():N}.db");
        await new DatabaseInitializer(path).InitializeAsync();
        var gate = new object();
        SqliteConnection Direct(string text)
        {
            var connection = new SqliteConnection(text);
            connection.Open();
            return connection;
        }
        SqliteConnection Locked(string text) { lock (gate) return Direct(text); }

        var direct = Enumerable.Range(0, 6).Select(_ => Race(path, Direct, TimeSpan.FromSeconds(2))).ToArray();
        var locked = Race(path, Locked, TimeSpan.FromSeconds(10));
        Assert.Fail($"取证（轮数, 共用, 打开失败）：不加锁 {string.Join(" ", direct)}；加锁 {locked}");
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
    /// 每轮先让池里恰好有一个空闲连接、连接总数为偶数，再让两个线程同时打开：一个取走空闲连接，
    /// 另一个发现池空，就会检查有没有“泄漏”的连接。返回轮数、两个线程拿到同一底层连接的次数和打开失败的次数。
    /// </summary>
    private static (int Trials, int Shared, int Failed) Race(string path, Func<string, SqliteConnection> open, TimeSpan duration)
    {
        int trials = 0, shared = 0, failed = 0, pools = 0, started = 0, finished = 0;
        bool stop = false;
        string text = "";
        SqliteConnection? second = null;

        SqliteConnection? TryOpen()
        {
            try { return open(text); }
            catch (Exception) { return null; }
        }

        var racer = new Thread(() =>
        {
            var random = new Random(1);
            for (int seen = 0; ;)
            {
                int next;
                while ((next = Volatile.Read(ref started)) == seen) Thread.SpinWait(1);
                if (Volatile.Read(ref stop)) return;
                seen = next;
                Thread.SpinWait(random.Next(30)); // 错开一点，覆盖不同的先后
                second = TryOpen();
                Volatile.Write(ref finished, seen);
            }
        }) { IsBackground = true };
        racer.Start();

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < duration)
        {
            // 每组换一个连接串，从空的连接池开始。
            text = $"Data Source={path};Foreign Keys=True;Default Timeout={10 + pools++}";
            var held = new List<SqliteConnection>();
            int count = 0, idle = 0;
            for (int i = 0; i < 20; i++)
            {
                for (; idle > 0; idle--) held.Add(open(text));
                do { held.Add(open(text)); count++; } while (count % 2 != 0);
                held[^1].Dispose();
                held.RemoveAt(held.Count - 1);

                Volatile.Write(ref started, started + 1);
                using var first = TryOpen();
                while (Volatile.Read(ref finished) != started) Thread.SpinWait(1);
                using var other = second;
                trials++;
                if (first == null || other == null) { failed++; break; }
                if (ReferenceEquals(first.Handle, other.Handle)) { shared++; break; }
                count++;
                idle = 2;
            }
            foreach (var connection in held) connection.Dispose();
            using var own = new SqliteConnection(text);
            SqliteConnection.ClearPool(own); // 此时没有线程在打开连接
        }
        Volatile.Write(ref stop, true);
        Volatile.Write(ref started, started + 1);
        racer.Join();
        return (trials, shared, failed);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "build.ps1"))) return directory.FullName;
        throw new FileNotFoundException("找不到 build.ps1");
    }
}
