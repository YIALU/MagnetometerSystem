using System.Diagnostics;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>60 万条会话分页读完：每条一次、按 UTC 排列，期间另一个会话照常保存。用时写入测试输出，不作断言。</summary>
[Collection(ExclusiveTests.Name)]
public sealed class LargeSessionPagingTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("当前格式", "Z", "Z")]
    [InlineData("旧库，夏令时结束前后两种偏移", "-04:00", "-05:00")]
    public async Task EveryPageIsInOrderWhileLiveSavingContinues(string label, string firstOffset, string secondOffset)
    {
        const int count = 600_000, limit = 20_000;
        var directory = Directory.CreateTempSubdirectory("large-paging-").FullName;
        var database = new DatabaseInitializer(Path.Combine(directory, "readings.db"));
        await database.InitializeAsync();
        var storage = new SqliteStorageService(database, new DataBus());
        try
        {
            var config = new SensorConfig
            {
                Type = SensorType.Generic, ChannelCountOverride = 3, ChannelNamesOverride = ["X", "Y", "Z"], ChannelUnitsOverride = ["nT", "nT", "nT"]
            };
            var id = await storage.StartSessionAsync("大会话", config, new ConnectionConfig());
            Fill(database.ConnectionString, id, count, firstOffset, secondOffset);
            await storage.EndSessionAsync(id);

            var live = await storage.StartSessionAsync("采集中", config, new ConnectionConfig());
            using var stop = new CancellationTokenSource();
            var slowest = TimeSpan.Zero;
            int saved = 0, savedBefore, savedWhileReading;
            var saving = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var save = Stopwatch.StartNew();
                    await storage.SaveReadingsAsync([new MagnetometerReading { SessionId = live, Timestamp = DateTime.UtcNow, SensorType = SensorType.Generic, ChannelValues = [saved, 0, 0] }]);
                    if (save.Elapsed > slowest) slowest = save.Elapsed;
                    Interlocked.Increment(ref saved); // 上面返回时已提交
                    await Task.Delay(20);
                }
            });

            var times = new List<DateTime>(count);
            var values = new List<int>(count);
            var pageTimes = new List<double>();
            ReadingPageCursor? cursor = null;
            var total = new Stopwatch();
            try
            {
                savedBefore = Volatile.Read(ref saved);
                total.Start();
                do
                {
                    var clock = Stopwatch.StartNew();
                    var page = await storage.GetReadingsPageAsync(id, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc),
                        DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc), cursor, limit);
                    pageTimes.Add(clock.Elapsed.TotalMilliseconds);
                    times.AddRange(page.UtcTimestamps);
                    values.AddRange(page.Readings.Select(r => (int)r.ChannelValues[0]));
                    cursor = page.Next;
                } while (cursor != null);
                total.Stop();
                savedWhileReading = Volatile.Read(ref saved) - savedBefore;
            }
            finally
            {
                stop.Cancel(); // 读取或断言出错时后台保存也要停下
                await saving;
            }
            output.WriteLine($"{label}：{count:N0} 条、{pageTimes.Count} 页共 {total.Elapsed.TotalMilliseconds:F0} ms；首页 {pageTimes[0]:F0} ms，"
                + $"其余每页中位 {pageTimes.Skip(1).Order().ElementAt(pageTimes.Count / 2):F0} ms、最长 {pageTimes.Skip(1).Max():F0} ms；期间保存 {savedWhileReading} 次，最长 {slowest.TotalMilliseconds:F0} ms");

            Assert.Equal(count, values.Count);
            Assert.True(values.Select((v, i) => v == i).All(ok => ok), "顺序或内容不对");
            Assert.True(times.Zip(times.Skip(1), (a, b) => a < b).All(ok => ok), "时间没有递增");
            // 读取期间确实有提交，而且一条不少、内容正确。
            Assert.True(savedWhileReading > 0, "读取期间没有保存提交");
            Assert.Equal(0, storage.WriteStatus.PendingReadings);
            Assert.Equal(Enumerable.Range(0, saved).Select(i => (double)i), (await storage.GetReadingsAsync(live)).Select(r => r.ChannelValues[0]));
        }
        finally
        {
            storage.Dispose();
            TestPools.Clear(database.DatabasePath);
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>每 10 ms 一条，跨过 2025-11-02 06:00 UTC（纽约夏令时结束）；第 i 条的值是 i。</summary>
    private static void Fill(string connectionString, string session, int count, string firstOffset, string secondOffset)
    {
        var start = new DateTime(2025, 11, 2, 5, 10, 0, DateTimeKind.Utc);
        var change = new DateTime(2025, 11, 2, 6, 0, 0, DateTimeKind.Utc);
        static double Hours(string offset) => offset == "Z" ? 0 : double.Parse(offset[..3], System.Globalization.CultureInfo.InvariantCulture);
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO readings (session_id, timestamp, data) VALUES ($s, $t, $d)";
        command.Parameters.AddWithValue("$s", session);
        var time = command.Parameters.Add("$t", SqliteType.Text);
        var data = command.Parameters.Add("$d", SqliteType.Text);
        for (int i = 0; i < count; i++)
        {
            var utc = start.AddMilliseconds(i * 10);
            var offset = utc < change ? firstOffset : secondOffset;
            time.Value = utc.AddHours(Hours(offset)).ToString("yyyy-MM-ddTHH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture) + offset;
            data.Value = $$"""{"values":[{{i}},20123.5,-30456.25],"original":null,"isCalibrated":0,"isOrthoCorrected":0}""";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
