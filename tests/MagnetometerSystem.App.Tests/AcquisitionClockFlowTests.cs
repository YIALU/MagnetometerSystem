using MagnetometerSystem.Core.Acquisition;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Processing;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Tests;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace MagnetometerSystem.App.Tests;

/// <summary>
/// 采集途中调电脑时钟的完整链路：收到字节 → 解析 → 保存到真实 SQLite → 曲线、十字准线、统计和分析 → 会话详情。
/// 只有连接和时间源是测试替身。
/// </summary>
public class AcquisitionClockFlowTests(ITestOutputHelper output)
{
    private const int ReadingsPerStep = 40;

    [Fact]
    public Task CommandObserversRunAfterTheBlockHasBeenTimestamped() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await Workspace.OpenAsync();
        app.Bus.ConnectionChanged += device =>
        {
            if (device != null)
                device.DataReceived += (_, _) => app.Computer.Advance(TimeSpan.FromMilliseconds(100));
        };
        await app.ConnectAsync();
        var delivered = app.Computer.UtcNow;
        app.Transport.Send("10,20,30\n");
        await app.Connection.StopAcquisitionAsync();
        var session = Assert.Single(await app.Storage.GetSessionsAsync());
        Assert.Equal(delivered, Assert.Single(await app.Storage.GetReadingsAsync(session.Id)).TimestampUtc);
    });

    [Fact]
    public Task ReadingTimesRelativeToDeliveryWithASlowObserver() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await Workspace.OpenAsync();
        await app.ConnectAsync();
        // 同一块三帧。每次通知订阅者耗时 100 ms，接收、解析和存储都用同一可控时钟。
        app.Bus.ReadingReceived += _ => app.Computer.Advance(TimeSpan.FromMilliseconds(100));
        var delivered = app.Computer.UtcNow;
        app.Transport.Send("1,2,3\n4,5,6\n7,8,9\n");
        await app.Connection.StopAcquisitionAsync();
        var session = Assert.Single(await app.Storage.GetSessionsAsync());
        var rows = (await app.Storage.GetReadingsAsync(session.Id)).OrderBy(r => r.Id).ToArray();
        Assert.Equal([1d, 4, 7], rows.Select(r => r.ChannelValues[0]));
        var offsets = rows.Select(r => (r.TimestampUtc - delivered).Ticks).ToArray();
        output.WriteLine($"各条读数与整块送达时刻相差 {string.Join(", ", offsets)} ticks");
        Assert.Equal([0L, 1L, 2L], offsets);
    });

    [Theory]
    [InlineData(new int[0])]
    [InlineData(new[] { -1, 1, -1 })] // 小幅对时
    [InlineData(new[] { ClockJumps.Back })]
    [InlineData(new[] { ClockJumps.Forward })]
    [InlineData(new[] { ClockJumps.Back, ClockJumps.Forward })] // 调走再调回
    [InlineData(new[] { ClockJumps.Back, -3600 })]              // 连续两次
    public Task AChangedClockAffectsNeitherTheSavedSessionNorTheChart(int[] changes) => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await Workspace.OpenAsync();
        var curve = new ChartSampleBuffer();
        app.Bus.ProcessedReadingReceived += reading => curve.Append(reading);
        var started = app.Computer.UtcNow;
        await app.ConnectAsync();
        int sent = 0;
        int displayed = 0;
        app.Bus.ProcessedReadingReceived += _ => Interlocked.Increment(ref displayed);
        async Task StepAsync()
        {
            for (int i = 0; i < ReadingsPerStep; i++) app.Receive(sent++);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Volatile.Read(ref displayed) < sent) await Task.Delay(1, timeout.Token);
        }
        await StepAsync();
        var jumpTimes = new List<DateTime>();
        foreach (var change in changes)
        {
            jumpTimes.Add(started.AddSeconds(sent));
            app.Computer.Jump(TimeSpan.FromSeconds(change));
            app.Chart.RefreshPlot();
            var statistics = app.Chart.StatisticsText;
            await StepAsync();

            app.Chart.RefreshPlot();
            Assert.NotEqual(statistics, app.Chart.StatisticsText);
            app.Chart.SetHoverTime(sent - 5);
            Assert.Contains("X", app.Chart.CrosshairText(null));
        }
        await app.Connection.StopAcquisitionAsync();

        var small = changes.All(c => Math.Abs(c) < 2);
        var seconds = sent + (small ? changes.Sum() : 0);
        var session = Assert.Single(await app.Storage.GetSessionsAsync());
        Assert.Equal(started, session.StartedAtUtc);
        Assert.Equal(TimeSpan.FromSeconds(seconds), session.Duration);
        Assert.Equal(sent, session.TotalReadings);

        var saved = (await app.Storage.GetReadingsAsync(session.Id)).OrderBy(r => r.Id).ToArray();
        Assert.Equal(Enumerable.Range(0, sent).Select(i => (double)i), saved.Select(r => r.ChannelValues[0]));
        var times = saved.Select(r => r.TimestampUtc).ToArray();
        Assert.Equal(times.Order(), times);
        Assert.Equal(times.Select(t => (t - times[0]).TotalSeconds), curve.Capture(0).Times);
        if (!small || changes.Length == 0)
        {
            Assert.Equal(Enumerable.Range(0, sent).Select(i => started.AddSeconds(i)), times);
            var analysis = DriftNoiseAnalyzer.Analyze(times, saved.Select(r => r.ChannelValues[0]).ToArray());
            Assert.Equal(0, analysis.Quality.GapCount);
            Assert.Equal(1, analysis.Quality.ActualRateHz, 1e-9);
            Assert.Equal(3600, analysis.DriftPerHour, 1e-6); // 每秒加 1

            var csv = Path.Combine(Path.GetTempPath(), $"clock-flow-{Guid.NewGuid():N}.csv");
            try
            {
                await new CsvExporter(app.Storage).ExportAsync(session.Id, csv, new ExportOptions());
                Assert.Equal(Enumerable.Range(0, sent).Select(i => string.Create(CultureInfo.InvariantCulture, $"{started.AddSeconds(i).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff},{i},1,2")),
                    File.ReadAllLines(csv).Skip(1));
            }
            finally { File.Delete(csv); }
        }

        Assert.Equal(small ? [] : changes.Select((c, i) => new ClockJump(jumpTimes[i], TimeSpan.FromSeconds(c))), session.ClockJumps);
        await app.Sessions.RefreshSessionsCommand.ExecuteAsync(null);
        app.Sessions.SelectedSession = app.Sessions.Sessions.Single();
        Assert.Equal(small ? "" : $"采集途中电脑时间调整过 {changes.Length} 次：", string.Concat(app.Page.SelectedClockJumpText.TakeWhile(c => c != '：')) + (small ? "" : "："));
    });

    [Fact]
    public Task ReconnectingContinuesTheSessionAndAStoppedOneStartsAfresh() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await Workspace.OpenAsync();
        var started = app.Computer.UtcNow;
        await app.ConnectAsync();
        app.Receive(0);
        app.Transport.SetConnected(false); // TCP 断线，等待自动重连
        app.Computer.Advance(TimeSpan.FromMinutes(1));
        app.Computer.Jump(TimeSpan.FromHours(-8));
        app.Computer.Advance(TimeSpan.FromMinutes(1));
        app.Transport.SetConnected(true);
        app.Receive(1);
        await app.Connection.StopAcquisitionAsync();
        var first = Assert.Single(await app.Storage.GetSessionsAsync());
        var saved = await app.Storage.GetReadingsAsync(first.Id);
        Assert.Equal([started, started.AddSeconds(121)], saved.Select(r => r.TimestampUtc));
        Assert.Equal(TimeSpan.FromHours(-8), Assert.Single(first.ClockJumps).Change);

        // 停止之后把时钟改对，再开始：新会话用新的系统时间。
        app.Computer.Advance(TimeSpan.FromMinutes(1));
        app.Computer.Jump(TimeSpan.FromHours(8));
        var restarted = app.Computer.UtcNow;
        await app.ConnectAsync();
        app.Receive(0);
        await app.Connection.StopAcquisitionAsync();
        var second = (await app.Storage.GetSessionsAsync()).Single(s => s.Id != first.Id);
        Assert.Equal(restarted, second.StartedAtUtc);
        Assert.Equal(restarted, Assert.Single(await app.Storage.GetReadingsAsync(second.Id)).TimestampUtc);
        Assert.Empty(second.ClockJumps);
    });

    [Fact]
    public Task AJumpWithNoReadingsArrivingIsStillRecordedByTheTimer() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await Workspace.OpenAsync();
        await app.ConnectAsync();
        app.Receive(0);
        app.Computer.Jump(TimeSpan.FromHours(-8));
        var watch = Stopwatch.StartNew();
        while (Assert.Single(await app.Storage.GetSessionsAsync()).ClockJumps.Count == 0)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "没有及时记录");
            await Task.Delay(20);
        }
        await app.Connection.StopAcquisitionAsync();
    });

    [Fact]
    public Task HighRateAcquisitionStillKeepsUp() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await Workspace.OpenAsync(realTime: true);
        await app.ConnectAsync();
        const int blocks = 2000, perBlock = 10;
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int displayed = 0;
        app.Bus.ProcessedReadingReceived += _ =>
        {
            if (Interlocked.Increment(ref displayed) == blocks * perBlock) complete.TrySetResult();
        };
        var watch = Stopwatch.StartNew();
        for (int b = 0; b < blocks; b++)
            app.Transport.Send(string.Concat(Enumerable.Range(b * perBlock, perBlock).Select(i => i.ToString(CultureInfo.InvariantCulture) + ",1,2\n")));
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var received = watch.Elapsed;
        await app.Connection.StopAcquisitionAsync();
        output.WriteLine($"{blocks * perBlock} 条：接收、解析和接纳 {received.TotalMilliseconds:F0} 毫秒（{blocks * perBlock / received.TotalSeconds:F0} 条/秒），含保存共 {watch.ElapsedMilliseconds} 毫秒");
        var session = Assert.Single(await app.Storage.GetSessionsAsync());
        Assert.Equal(blocks * perBlock, session.TotalReadings);
        Assert.Empty(session.ClockJumps);
        // 1000 条/秒的设备留出 5 倍余量。
        Assert.True(received < TimeSpan.FromSeconds(4), $"{received.TotalSeconds:F1} 秒");
    });

    public static IEnumerable<object[]> Descriptions()
    {
        object[] Case(string expected, params (int Hours, int Minutes, int Seconds, double Change)[] jumps) => [expected, jumps];
        yield return Case("");
        yield return Case("采集途中电脑时间调整过 1 次：12:00:03 往回调 8 小时，读数时间已保持连续", (12, 0, 3, -28800));
        yield return Case("采集途中电脑时间调整过 2 次：12:00:03 往回调 7 小时 59 分 48 秒；13:00:00 往前调 1 天 3 秒，读数时间已保持连续",
            (12, 0, 3, -28788.2), (13, 0, 0, 86403.4));
        yield return Case("采集途中电脑时间调整过 4 次：12:00:00 往前调 5 分；12:10:00 往前调 5 分；01-02 01:00:00 往回调 10 分……，读数时间已保持连续",
            (12, 0, 0, 300), (12, 10, 0, 300), (25, 0, 0, -600), (26, 0, 0, 300));
    }

    [Theory]
    [MemberData(nameof(Descriptions))]
    public void TheDetailLineSaysWhenAndHowMuch(string expected, (int Hours, int Minutes, int Seconds, double Change)[] jumps)
    {
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);
        Assert.Equal(expected, ClockJumpText.Describe(new SessionInfo
        {
            StartedAt = day.AddHours(11),
            ClockJumps = jumps.Select(j => new ClockJump(day.Add(new TimeSpan(j.Hours, j.Minutes, j.Seconds)).ToUniversalTime(), TimeSpan.FromSeconds(j.Change))).ToArray(),
        }));
    }

    [Fact]
    public Task TheDetailLineIsOnlyShownForSessionsWithAJump() => WpfTestHost.RunAsync(async () =>
    {
        await using var app = await Workspace.OpenAsync();
        foreach (var jump in new[] { ClockJumps.None, ClockJumps.Back })
        {
            await app.ConnectAsync();
            app.Receive(0);
            app.Computer.Jump(TimeSpan.FromSeconds(jump));
            app.Receive(1);
            await app.Connection.StopAcquisitionAsync();
        }
        await app.Sessions.RefreshSessionsCommand.ExecuteAsync(null);
        var view = new DataPageView { DataContext = app.Page };
        var window = new Window { Content = view, Width = 1200, Height = 800, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var line = (TextBlock)view.FindName("ClockJumpLine");
            foreach (var session in app.Sessions.Sessions.OrderBy(s => s.ClockJumps.Count).ToArray())
            {
                app.Sessions.SelectedSession = session;
                await WpfTestHost.PumpAsync();
                window.UpdateLayout();
                Assert.Equal(session.ClockJumps.Count > 0, line.IsVisible);
                if (session.ClockJumps.Count > 0) Assert.EndsWith("往回调 8 小时，读数时间已保持连续", line.Text);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void CalibrationFileNotesStayInOrderWithItsRows()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"clock_raw_{Guid.NewGuid():N}");
        var system = new ManualClock();
        var clock = new AcquisitionClock(system);
        clock.BeginSession();
        var recorder = new CalibrationRawCsvRecorder(directory, clock);
        try
        {
            recorder.Open(new CalibrationRawCsvHeader("a", "TriaxialFluxgate", "nT", "Continuous", ["X", "Y", "Z"]));
            recorder.AppendComment("前");
            system.Advance(TimeSpan.FromSeconds(10));
            system.Jump(TimeSpan.FromHours(-8));
            recorder.AppendPoint(clock.Now, [1, 2, 3]);
            system.Advance(TimeSpan.FromSeconds(10));
            recorder.AppendComment("后");
            recorder.Close();
            var stamps = File.ReadAllLines(recorder.FilePath!).Where(l => l.EndsWith(" 前") || l.EndsWith(" 后") || l.StartsWith("1,"))
                .Select(l => DateTime.ParseExact(l[2..25], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal([10d, 20], stamps.Select(s => (s - stamps[0]).TotalSeconds).Skip(1));
        }
        finally { recorder.Close(); Directory.Delete(directory, recursive: true); }
    }

    private sealed class Workspace : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"clock-flow-{Guid.NewGuid():N}.db");
        public ManualClock Computer { get; } = new();
        public DataBus Bus { get; private set; } = null!;
        public SqliteStorageService Storage { get; private set; } = null!;
        public SessionListViewModel Sessions { get; private set; } = null!;
        public ConnectionViewModel Connection { get; private set; } = null!;
        public RealtimeChartViewModel Chart { get; private set; } = null!;
        public HistoryPlaybackViewModel History { get; private set; } = null!;
        public DataPageViewModel Page { get; private set; } = null!;
        public FakeConnection Transport { get; } = new();

        public static async Task<Workspace> OpenAsync(bool realTime = false)
        {
            var app = new Workspace();
            var database = new DatabaseInitializer(app._path);
            await database.InitializeAsync();
            app.Bus = new DataBus { Clock = new AcquisitionClock(realTime ? TimeProvider.System : app.Computer) };
            app.Storage = new SqliteStorageService(database, app.Bus);
            var corrector = new OrthogonalityCorrector();
            var profiles = new SqliteCalibrationRepository(database);
            var engine = new AcquisitionEngine(app.Bus, app.Storage);
            app.Sessions = new SessionListViewModel(app.Storage, new CsvExporter(app.Storage), engine, corrector, profiles);
            app.Chart = new RealtimeChartViewModel(app.Bus);
            app.History = new HistoryPlaybackViewModel(app.Storage, app.Bus, corrector, profiles);
            app.Page = new DataPageViewModel(app.Sessions, app.History, app.Bus);
            app.Connection = new ConnectionViewModel(new Factory(app.Transport), engine, profiles)
            {
                SelectedConnectionType = ConnectionType.Tcp,
                ProtocolConfig = new ProtocolConfig
                {
                    FieldMappings = new[] { "X", "Y", "Z" }.Select((name, i) => new FieldMapping { Name = name, Unit = "nT", ChannelIndex = i, ByteOffset = i }).ToList(),
                },
            };
            return app;
        }

        public async Task ConnectAsync()
        {
            await Connection.ConnectCommand.ExecuteAsync(null);
            Assert.True(Connection.IsConnected, Connection.LastError);
            await WpfTestHost.PumpAsync();
            Chart.StopRenderTimer();
        }

        /// <summary>收到一条读数，随后过去 1 秒。</summary>
        public void Receive(int value)
        {
            Transport.Send($"{value},1,2\n");
            Computer.Advance(TimeSpan.FromSeconds(1));
        }

        public async ValueTask DisposeAsync()
        {
            await Connection.StopAcquisitionAsync();
            Chart.Dispose();
            History.Dispose();
            Storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
        }
    }

    private sealed class Factory(FakeConnection connection) : IConnectionFactory
    {
        public IDeviceConnection Create(ConnectionConfig config) => connection;
    }

    private sealed class FakeConnection : IDeviceConnection
    {
        public event EventHandler<byte[]>? DataReceived;
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged;
        public bool IsConnected { get; private set; }
        public ConnectionConfig Config { get; } = new() { Type = ConnectionType.Tcp };

        public void SetConnected(bool connected) { IsConnected = connected; ConnectionStateChanged?.Invoke(this, connected); }
        public void Send(string text) => DataReceived?.Invoke(this, Encoding.ASCII.GetBytes(text));
        public Task ConnectAsync(CancellationToken ct = default) { SetConnected(true); return Task.CompletedTask; }
        public Task DisconnectAsync() { SetConnected(false); return Task.CompletedTask; }
        public Task SendAsync(byte[] data, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
