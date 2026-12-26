using System.Diagnostics;
using System.Text.RegularExpressions;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>
/// Microsoft.Data.Sqlite 10.0.5：连接从池里取出到登记使用者之间，另一个线程打开连接时会把它当成泄漏的回收，
/// 两个线程就拿到同一个底层连接。产品代码必须经过统一入口打开，避免两个线程同时处于这一步。
/// </summary>
[Collection(ExclusiveTests.Name)]
public class SqliteOpenRaceTests(ITestOutputHelper output)
{
    [Fact]
    public void ConcurrentOpens_NeverShareAHandle()
    {
        var direct = Race(text =>
        {
            var connection = new SqliteConnection(text);
            connection.Open();
            return connection;
        }, TimeSpan.FromSeconds(5));
        output.WriteLine($"直接打开：{direct}");

        var entry = Race(SqliteConnections.Open, TimeSpan.FromSeconds(5));
        output.WriteLine($"统一入口：{entry}");
        Assert.True(entry.Trials > 1000, $"只运行了 {entry.Trials} 轮");
        Assert.Equal((0, 0), (entry.Shared, entry.Failed));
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
    /// 池里只留一个空闲连接，连接总数为偶数，两个线程反复同时打开：一个取走空闲连接，另一个发现池空，
    /// 会先检查有没有“泄漏”的连接，没有才新建。数据库目录此时指向不存在的位置，新建立即失败，连接总数不变，
    /// 每一轮都从同样的状态开始。返回轮数、两个线程共用一个底层连接的次数，和两个线程都打不开的次数。
    /// </summary>
    private static (int Trials, int Shared, int Failed) Race(Func<string, SqliteConnection> open, TimeSpan duration)
    {
        int trials = 0, shared = 0, failed = 0, pools = 0, started = 0, finished = 0;
        bool stop = false;
        string text = "";
        SqliteConnection? second = null;
        var directory = Path.Combine(Path.GetTempPath(), $"open-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        SqliteConnection? TryOpen()
        {
            try { return open(text); }
            catch (Exception ex) when (ex is SqliteException or ObjectDisposedException) { return null; }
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

        try
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < duration)
            {
                // 每次复现后换一个连接串，从空的连接池重新开始。相对路径由 DataDirectory 决定位置。
                text = $"Data Source=race.db;Foreign Keys=True;Default Timeout={10 + pools++}";
                AppDomain.CurrentDomain.SetData("DataDirectory", directory);
                using (var held = open(text))
                {
                    open(text).Dispose();
                    AppDomain.CurrentDomain.SetData("DataDirectory", Path.Combine(directory, "missing"));
                    for (bool broken = false; !broken && clock.Elapsed < duration; trials++)
                    {
                        Volatile.Write(ref started, started + 1);
                        using var first = TryOpen();
                        while (Volatile.Read(ref finished) != started) Thread.SpinWait(1);
                        using var other = second;
                        if (first == null && other == null) { failed++; broken = true; }
                        else if (first != null && other != null)
                        {
                            Assert.Same(first.Handle, other.Handle); // 新建一定失败，两个都打开只能是共用
                            shared++;
                            broken = true;
                        }
                    }
                }
                using var own = new SqliteConnection(text);
                SqliteConnection.ClearPool(own); // 此时没有线程在打开连接
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            Volatile.Write(ref started, started + 1);
            racer.Join();
            AppDomain.CurrentDomain.SetData("DataDirectory", null);
        }
        Directory.Delete(directory, recursive: true);
        return (trials, shared, failed);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "build.ps1"))) return directory.FullName;
        throw new FileNotFoundException("找不到 build.ps1");
    }
}
