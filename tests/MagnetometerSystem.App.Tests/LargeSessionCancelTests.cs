using System.Diagnostics;
using System.Globalization;
using System.IO;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace MagnetometerSystem.App.Tests;

/// <summary>
/// 大会话的首页要先扫描索引，早期版本的会话还要排好全部编号：这段时间里取消和点数上限也要及时生效。用时写入测试输出。
/// 日常用 60 万条；设置 MAGNETOMETER_TEST_PERF=1 时用 600 万条（每种会话的临时库约 2 GB）。
/// </summary>
public class LargeSessionCancelTests(ITestOutputHelper output)
{
    private static readonly bool Full = Environment.GetEnvironmentVariable("MAGNETOMETER_TEST_PERF") == "1";
    private static readonly int Count = Full ? 6_000_000 : 600_000;

    public enum Stored { 早期版本两种偏移, 当前格式无接收记录, 当前格式有接收记录 }

    [Theory]
    [InlineData(Stored.早期版本两种偏移)]
    [InlineData(Stored.当前格式无接收记录)]
    [InlineData(Stored.当前格式有接收记录)]
    public async Task CancelAndTheLimitTakeEffectDuringTheFirstPage(Stored stored)
    {
        var directory = Directory.CreateTempSubdirectory("large-cancel-").FullName;
        var database = new DatabaseInitializer(Path.Combine(directory, "readings.db"));
        await database.InitializeAsync();
        var storage = new SqliteStorageService(database, new DataBus());
        try
        {
            var id = await storage.StartSessionAsync("大会话", new SensorConfig
            {
                Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["X"], ChannelUnitsOverride = ["nT"],
            }, new ConnectionConfig());
            await Task.Run(() => Fill(database.ConnectionString, id, stored));
            await storage.EndSessionAsync(id);

            var allocated = GC.GetTotalAllocatedBytes(true);
            for (int i = 0; i < 2; i++)
            {
                var clock = Stopwatch.StartNew();
                var page = await Task.Run(() => storage.GetReadingsPageAsync(id, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc),
                    DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc), null, 20_000));
                output.WriteLine($"{stored}，{Count:N0} 条：首页 {clock.ElapsedMilliseconds} ms");
                Assert.Equal(Enumerable.Range(0, 20_000), page.Readings.Select(r => (int)r.ChannelValues[0]));
            }
            output.WriteLine($"每次首页累计分配 {(GC.GetTotalAllocatedBytes(true) - allocated) / 2 / 1024 / 1024} MiB");

            var slowest = 0L;
            await WpfTestHost.RunAsync(async () =>
            {
                var vm = new AnalysisViewModel(storage);
                await vm.EnsureLoadedAsync();
                foreach (var delay in Full ? new[] { 80, 300, 1000, 2000, 3000 } : [0, 40, 80, 200])
                {
                    var run = vm.RunCommand.ExecuteAsync(null);
                    await Task.Delay(delay);
                    var clock = Stopwatch.StartNew();
                    vm.CancelCommand.Execute(null);
                    await run;
                    slowest = Math.Max(slowest, clock.ElapsedMilliseconds);
                    output.WriteLine($"开始 {delay} ms 后取消：{clock.ElapsedMilliseconds} ms 后停下，{vm.StatusMessage}");
                    Assert.Empty(vm.Results);
                    Assert.Contains("取消", vm.StatusMessage);
                }

                vm.MaxAnalysisValues = 2_000;
                var limit = Stopwatch.StartNew();
                await vm.RunCommand.ExecuteAsync(null);
                output.WriteLine($"超过点数上限：{limit.ElapsedMilliseconds} ms 后提示");
                Assert.Contains("超过 1,000 个时间点", vm.StatusMessage);
            });
            Assert.InRange(slowest, 0, 500);
        }
        finally
        {
            storage.Dispose();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>每 10 ms 一条，中点为 2025-11-02 06:00 UTC（纽约夏令时结束）；第 i 条的值是 i。</summary>
    private static void Fill(string connectionString, string session, Stored stored)
    {
        var change = new DateTime(2025, 11, 2, 6, 0, 0, DateTimeKind.Utc);
        var start = change.AddMilliseconds(-10.0 * (Count / 2));
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO readings (session_id, timestamp, data) VALUES ($s, $t, $d)";
            command.Parameters.AddWithValue("$s", session);
            var time = command.Parameters.Add("$t", SqliteType.Text);
            var data = command.Parameters.Add("$d", SqliteType.Text);
            command.Prepare();
            for (int i = 0; i < Count; i++)
            {
                var utc = start.AddMilliseconds(i * 10.0);
                var (hours, suffix) = stored != Stored.早期版本两种偏移 ? (0, "Z") : utc < change ? (-4, "-04:00") : (-5, "-05:00");
                time.Value = utc.AddHours(hours).ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + suffix;
                data.Value = $$"""{"values":[{{i}}],"original":null,"isCalibrated":0,"isOrthoCorrected":0}""";
                command.ExecuteNonQuery();
            }
        }
        if (stored == Stored.当前格式有接收记录)
        {
            using var receipt = connection.CreateCommand();
            receipt.CommandText = "INSERT INTO session_receipts (session_id, last_received_at) VALUES ($s, '2025-11-03T00:00:00.0000000Z')";
            receipt.Parameters.AddWithValue("$s", session);
            receipt.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
