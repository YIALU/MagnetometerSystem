using MagnetometerSystem.Core.Acquisition;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace MagnetometerSystem.App.Tests;

/// <summary>已保存会话的分析、批量改正和拟合：时间范围、界面线程、取消，以及只有处理值的旧读数。</summary>
public class HistoryReadTests(ITestOutputHelper output)
{
    private static readonly string[] Axes = ["Bx", "By", "Bz"];

    private sealed class Database : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"history_read_{Guid.NewGuid():N}.db");
        public DatabaseInitializer Initializer { get; private set; } = null!;
        public SqliteStorageService Storage { get; private set; } = null!;

        public static async Task<Database> CreateAsync()
        {
            var d = new Database();
            d.Initializer = new DatabaseInitializer(d._path);
            await d.Initializer.InitializeAsync();
            d.Storage = new SqliteStorageService(d.Initializer, new DataBus());
            return d;
        }

        /// <summary>保存一个会话；起止时间写成指定的主机时间（存储服务按当前时间记录）。</summary>
        public async Task<SessionInfo> SaveAsync(DateTime startUtc, DateTime endUtc, IEnumerable<MagnetometerReading> readings)
        {
            var id = await Storage.StartSessionAsync("session", new SensorConfig
            {
                Type = SensorType.Generic, ChannelCountOverride = 3, ChannelNamesOverride = Axes, ChannelUnitsOverride = ["nT", "nT", "nT"],
            }, new ConnectionConfig());
            await Storage.SaveReadingsAsync(readings.Select(r => { r.SessionId = id; return r; }).ToList());
            await Storage.WaitForPendingWritesAsync(60_000);
            await Storage.EndSessionAsync(id);
            using var conn = new SqliteConnection(Initializer.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE sessions SET started_at = $s, ended_at = $e WHERE id = $id";
            cmd.Parameters.AddWithValue("$s", startUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$e", endUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return (await Storage.GetSessionsAsync()).Single(s => s.Id == id);
        }

        public void Dispose()
        {
            Storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
        }
    }

    private static MagnetometerReading Reading(DateTime utc, double value) => new() { Timestamp = utc, ChannelValues = [value, 20, 30] };

    private static MagnetometerReading ProcessedOnly(DateTime utc, double value)
    {
        var reading = Reading(utc, value);
        reading.IsOrthogonalityCorrected = true;
        return reading;
    }

    private static async Task<AnalysisViewModel> AnalysisAsync(IDataStorageService storage)
    {
        var vm = new AnalysisViewModel(storage);
        await vm.EnsureLoadedAsync();
        return vm;
    }

    // ---- 时间留空 = 不设限 ----

    [Theory]
    [InlineData("2026-03-04T05:06:07.250Z", -5000, -4000, -3000)]                 // Issue 示例：早 5、4、3 秒
    [InlineData("2026-03-04T05:06:07.250Z", -250, 750, 1750)]                     // 设备只有整秒，首帧早于主机毫秒级起点
    [InlineData("2026-03-04T05:06:07.250Z", -28_800_000, -28_799_000, -28_798_000)] // 设备时钟差 8 小时
    [InlineData("2026-03-04T00:00:00.500Z", -1500, -500, 500)]                    // 跨午夜
    [InlineData("2026-03-04T05:06:07.250Z", 3_600_000, 3_601_000, 3_602_000)]     // 设备时钟偏晚，超过主机终点
    public Task BlankRangeReadsEveryRowRegardlessOfTheHostClock(string hostStart, int a, int b, int c) => WpfTestHost.RunAsync(async () =>
    {
        using var db = await Database.CreateAsync();
        var start = DateTime.Parse(hostStart, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        await db.SaveAsync(start, start.AddSeconds(10), new[] { a, b, c }.Select(ms => Reading(start.AddMilliseconds(ms), ms)));
        var vm = await AnalysisAsync(db.Storage);

        await vm.RunCommand.ExecuteAsync(null);

        Assert.False(vm.IsError, vm.StatusMessage);
        var row = Assert.Single(vm.Results);
        Assert.Equal([a, b, c], row.Values.Select(v => (int)v));
        // 结果中写明实际读到的时间，而不是主机会话的起止。
        Assert.Contains($"{start.AddMilliseconds(a).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}", vm.AnalysisSettingsText);
        Assert.Contains($"{start.AddMilliseconds(c).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}", vm.AnalysisSettingsText);
    });

    [Theory]
    [InlineData("0", "", new[] { 0, 1000, 2000 })]   // 填 0 仍从会话开始算起
    [InlineData("1", "", new[] { 1000, 2000 })]
    [InlineData("", "1", new[] { -1000, 0, 1000 })]  // 起点不限，终点仍按会话开始后的秒数
    [InlineData("0", "1", new[] { 0, 1000 })]
    [InlineData("", "", new[] { -1000, 0, 1000, 2000 })]
    public Task ExplicitSecondsStayRelativeToTheSessionStart(string from, string to, int[] expected) => WpfTestHost.RunAsync(async () =>
    {
        using var db = await Database.CreateAsync();
        var start = new DateTime(2026, 3, 4, 23, 59, 59, DateTimeKind.Utc);
        await db.SaveAsync(start, start.AddSeconds(1.5), new[] { -1000, 0, 1000, 2000 }.Select(ms => Reading(start.AddMilliseconds(ms), ms)));
        var vm = await AnalysisAsync(db.Storage);
        vm.RangeStartText = from; vm.RangeEndText = to;

        await vm.RunCommand.ExecuteAsync(null);

        Assert.False(vm.IsError, vm.StatusMessage);
        Assert.Equal(expected, Assert.Single(vm.Results).Values.Select(v => (int)v));
    });

    // ---- 界面线程与取消 ----

    private sealed class ObservedStorage(IDataStorageService inner) : StorageDecorator(inner)
    {
        public int Pages;
        public int ReadsOnUiThread;
        public TaskCompletionSource SecondPage { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private void Observe() { if (Application.Current!.Dispatcher.CheckAccess()) Interlocked.Increment(ref ReadsOnUiThread); }

        public override Task<ReadingPage> GetReadingsPageAsync(string sessionId, DateTime startTime, DateTime endTime, ReadingPageCursor? after, int limit, long maxReadings = long.MaxValue, CancellationToken ct = default)
        {
            Observe();
            if (Interlocked.Increment(ref Pages) == 2) SecondPage.TrySetResult();
            return base.GetReadingsPageAsync(sessionId, startTime, endTime, after, limit, maxReadings, ct);
        }

        public override Task<IReadOnlyList<MagnetometerReading>> GetReadingsAsync(string sessionId, DateTime? startTime = null, DateTime? endTime = null)
        {
            Observe();
            return base.GetReadingsAsync(sessionId, startTime, endTime);
        }
    }

    /// <summary>200,000 条的临时库，默认页大小（10 页）。数字写入测试输出；不等于真实大库或真实界面的实测。</summary>
    [Fact]
    public async Task ReadingALargeSessionLeavesTheUiResponsiveAndCancelsWithinAPage()
    {
        const int count = 200_000;
        using var db = await Database.CreateAsync();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.SaveAsync(start, start.AddSeconds(count * .01), Enumerable.Range(0, count).Select(i => Reading(start.AddMilliseconds(i * 10), i)));

        await WpfTestHost.RunAsync(async () =>
        {
            var storage = new ObservedStorage(db.Storage);
            var vm = await AnalysisAsync(storage);
            int beats = 0;
            double longestGap = 0;
            var beat = Stopwatch.StartNew();
            var heartbeat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(10) };
            heartbeat.Tick += (_, _) => { beats++; longestGap = Math.Max(longestGap, beat.Elapsed.TotalMilliseconds); beat.Restart(); };

            var clock = Stopwatch.StartNew();
            beat.Restart();
            heartbeat.Start();
            var run = vm.RunCommand.ExecuteAsync(null);
            var blocked = clock.Elapsed.TotalMilliseconds;
            await run;
            longestGap = Math.Max(longestGap, beat.Elapsed.TotalMilliseconds);
            output.WriteLine($"完整分析 {count:N0} 条、{storage.Pages} 页：{clock.Elapsed.TotalMilliseconds:F0} ms；点击后界面被占用 {blocked:F0} ms；心跳 {beats} 次，最长间隔 {longestGap:F0} ms");
            Assert.Equal(count, Assert.Single(vm.Results).Values.Length);

            storage = new ObservedStorage(db.Storage);
            vm = await AnalysisAsync(storage);
            run = vm.RunCommand.ExecuteAsync(null);
            await storage.SecondPage.Task;
            var latency = Stopwatch.StartNew();
            vm.CancelCommand.Execute(null);
            await run;
            heartbeat.Stop();
            output.WriteLine($"取消延时 {latency.Elapsed.TotalMilliseconds:F0} ms；取消前读了 {storage.Pages} 页（每页 {vm.ReadPageSize:N0} 条）");

            Assert.Equal(0, storage.ReadsOnUiThread);
            Assert.InRange(storage.Pages, 2, 9); // 没有读完全部页
            Assert.Empty(vm.Results);
            Assert.Null(vm.FocusedResult);
            Assert.False(vm.IsBusy);
            Assert.Contains("取消", vm.StatusMessage);
            await WpfTestHost.PumpAsync();
            Assert.Contains("取消", vm.StatusMessage); // 迟到的进度文字不能盖掉结果
        });
    }

    private sealed class ObservedExporter(IDataExporter inner) : IDataExporter
    {
        public int Calls, CallsOnUiThread;
        public string Format => inner.Format;
        public Task ExportAsync(string sessionId, string filePath, ExportOptions options, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Calls++;
            if (Application.Current!.Dispatcher.CheckAccess()) CallsOnUiThread++;
            return inner.ExportAsync(sessionId, filePath, options, progress, ct);
        }
    }

    [Fact]
    public Task BatchCorrectionAndExportReadAndWriteOffTheUiThread() => WpfTestHost.RunAsync(async () =>
    {
        using var db = await Database.CreateAsync();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var session = await db.SaveAsync(start, start.AddSeconds(2), Enumerable.Range(0, 3).Select(i => Reading(start.AddSeconds(i), 10 + i)));
        var storage = new ObservedStorage(db.Storage);
        var exporter = new ObservedExporter(new CsvExporter(db.Storage));
        var vm = new SessionListViewModel(storage, exporter, new AcquisitionEngine(new DataBus(), storage), new OrthogonalityCorrector(), new SqliteCalibrationRepository(db.Initializer));
        await vm.EnsureLoadedAsync();
        var dir = Directory.CreateTempSubdirectory("batch-export-");
        try
        {
            var snapshot = new OrthogonalityCorrectionSnapshot(new OrthogonalityParams { Unit = "nT", Offset = [1, 0, 0] }, null, [0, 1, 2], null);
            var corrected = Path.Combine(dir.FullName, "corrected.csv");
            Assert.Equal(3, await vm.CorrectAndExportAsync(session, snapshot, corrected));
            Assert.Contains(",9,20,30,", File.ReadAllLines(corrected)[1]);
            var raw = Path.Combine(dir.FullName, "raw.csv");
            await vm.ExportToFileAsync(session, raw);
            Assert.EndsWith(",10,20,30", File.ReadAllLines(raw)[1]);

            Assert.Equal(2, exporter.Calls);
            Assert.Equal(0, storage.ReadsOnUiThread);
            Assert.Equal(0, exporter.CallsOnUiThread);
        }
        finally { dir.Delete(recursive: true); }
    });

    // ---- 只有处理值、缺原始值 ----

    [Fact]
    public Task AnalysisMarksReadingsThatOnlyHaveProcessedValues() => WpfTestHost.RunAsync(async () =>
    {
        using var db = await Database.CreateAsync();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.SaveAsync(start, start.AddSeconds(3),
            [Reading(start, 1), ProcessedOnly(start.AddSeconds(1), 2), ProcessedOnly(start.AddSeconds(2), 3), Reading(start.AddSeconds(3), 4)]);
        var vm = await AnalysisAsync(db.Storage);

        await vm.RunCommand.ExecuteAsync(null);

        Assert.False(vm.IsError, vm.StatusMessage);
        var row = Assert.Single(vm.Results);
        Assert.Equal([1d, 2, 3, 4], row.Values);
        foreach (var text in new[] { vm.StatusMessage, vm.AnalysisSettingsText, row.WarningText, vm.BuildCsv() })
        {
            Assert.Contains("2 条" + OrthogonalityCorrector.MissingOriginalDescription, text);
        }

        vm.RangeStartText = "3"; vm.RangeEndText = "4"; // 只读到有原始值的一条，不再提示
        await vm.RunCommand.ExecuteAsync(null);
        Assert.DoesNotContain("缺少原始值", vm.StatusMessage + vm.AnalysisSettingsText + vm.BuildCsv());
    });

    [Fact]
    public Task FittingRefusesASessionThatOnlyHasProcessedValues() => WpfTestHost.RunAsync(async () =>
    {
        using var db = await Database.CreateAsync();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var good = await db.SaveAsync(start, start.AddSeconds(1), [Reading(start, 1), Reading(start.AddSeconds(1), 2)]);
        var processed = await db.SaveAsync(start, start.AddSeconds(2),
            [Reading(start, 1), ProcessedOnly(start.AddSeconds(1), 2), ProcessedOnly(start.AddSeconds(2), 3)]);
        var linked = ProcessedOnly(start, 9);
        linked.OriginalChannelValues = [5, 20, 30];
        var recoverable = await db.SaveAsync(start, start.AddSeconds(1), [linked]);
        var vm = new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(),
            new SqliteCalibrationRepository(db.Initializer), new DataBus(), db.Storage, new FakeDialogService());
        await vm.LoadSessionDataAsync(good);
        Assert.Equal(2, vm.CollectedSampleCount);

        await vm.LoadSessionDataAsync(processed);

        Assert.Equal(2, vm.CollectedSampleCount); // 没有换成处理值，原有样本保留
        Assert.Contains("2 条" + OrthogonalityCorrector.MissingOriginalDescription, vm.CollectionStatus);

        await vm.LoadSessionDataAsync(recoverable); // 有关联原始值的照常使用原始值
        Assert.Equal(1, vm.CollectedSampleCount);
    });
}
