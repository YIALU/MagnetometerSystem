using System.Diagnostics;
using System.Runtime.ExceptionServices;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace MagnetometerSystem.Infrastructure.Tests;

// 临时取证，取得结果后删除：重复原用例统计失败次数；探测写锁的空闲比例和最长连续占用时间。
public abstract class RepeatTarget
{
    public static IEnumerable<object[]> Runs => Enumerable.Range(0, 15).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(Runs))]
    public async Task Evidence_Target(int run)
    {
        _ = run;
        var target = new CorrectionBatchSaveTests();
        await target.InitializeAsync();
        ExceptionDispatchInfo? error = null;
        try { await target.LiveSaving_Reading_CorrectionsAndSettings_AtTheSameTime_KeepEveryRowAndValue(); }
        catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        try { await target.DisposeAsync(); } catch when (error != null) { }
        error?.Throw();
    }
}
public sealed class RepeatTargetA : RepeatTarget;
public sealed class RepeatTargetB : RepeatTarget;
public sealed class RepeatTargetC : RepeatTarget;
public sealed class RepeatTargetD : RepeatTarget;

public sealed class LockProbe(ITestOutputHelper output)
{
    public static IEnumerable<object[]> Runs => Enumerable.Range(0, 8).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(Runs))]
    public async Task Evidence_Probe(int run)
    {
        var directory = Path.Combine(Path.GetTempPath(), "probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = new DatabaseInitializer(Path.Combine(directory, "readings.db"));
        await database.InitializeAsync();
        var storage = new SqliteStorageService(database, new DataBus());
        var config = new SensorConfig { Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"] };
        MagnetometerReading Reading(string id, int i) => new()
            { SessionId = id, Timestamp = DateTime.UtcNow, SensorType = SensorType.Generic, ChannelValues = [i] };
        var old = await storage.StartSessionAsync("历史", config, new ConnectionConfig());
        await storage.SaveReadingsAsync(Enumerable.Range(0, 12_000).Select(i => Reading(old, i)));
        await storage.EndSessionAsync(old);
        var history = await storage.GetReadingsAsync(old);
        var live = await storage.StartSessionAsync("实时", config, new ConnectionConfig());

        var clock = Stopwatch.StartNew();
        var correcting = Task.Run(() => storage.SaveCorrectedReadingsAsync(history.Select(r => CorrectedReading.FromOriginal(r, [1], "v")).ToArray()));
        int free = 0, busy = 0; double longest = 0;
        var probe = new Thread(() =>
        {
            using var connection = SqliteConnections.Open(database.ConnectionString);
            double? since = null;
            while (!correcting.IsCompleted)
            {
                // 直接调用 SQLite：立即返回，不经过组件的重试。
                if (SQLitePCL.raw.sqlite3_exec(connection.Handle, "BEGIN IMMEDIATE") == SQLitePCL.raw.SQLITE_OK)
                {
                    SQLitePCL.raw.sqlite3_exec(connection.Handle, "ROLLBACK");
                    free++; since = null;
                }
                else
                {
                    busy++; since ??= clock.Elapsed.TotalMilliseconds;
                    longest = Math.Max(longest, clock.Elapsed.TotalMilliseconds - since.Value);
                }
                Thread.Sleep(1);
            }
        });
        probe.Start();
        var times = new List<double>(); var failed = 0;
        var saving = Task.Run(async () =>
        {
            var settings = new AppConfigService(database);
            for (var i = 0; !correcting.IsCompleted; i++)
            {
                var one = Stopwatch.StartNew();
                try { await settings.SetAsync($"probe.{i}", i); }
                catch (SqliteException) { failed++; }
                times.Add(one.Elapsed.TotalMilliseconds);
            }
        });
        var lives = 0; double longestLive = 0;
        while (!correcting.IsCompleted)
        {
            var one = Stopwatch.StartNew();
            await storage.SaveReadingsAsync([Reading(live, lives++)]);
            longestLive = Math.Max(longestLive, one.Elapsed.TotalMilliseconds);
        }
        await correcting; await saving; probe.Join();
        output.WriteLine($"第 {run} 次，{clock.Elapsed.TotalSeconds:F1} 秒：写锁空闲 {100.0 * free / (free + busy):F0}%（探测 {free + busy} 次），" +
            $"最长连续占用 {longest:F0} ms；设置写入 {times.Count} 次，最长 {times.Max():F0} ms，超过 1 秒 {times.Count(t => t > 1000)} 次，失败 {failed} 次；" +
            $"实时保存 {lives} 次，最长 {longestLive:F0} ms");
        storage.Dispose();
        TestPools.Clear(database.DatabasePath);
        Directory.Delete(directory, recursive: true);
    }
}
