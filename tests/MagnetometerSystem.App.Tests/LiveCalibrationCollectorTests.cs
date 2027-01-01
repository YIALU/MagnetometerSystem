using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Recording;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.IO;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.App.Tests;

/// <summary>
/// 实时拟合采集：样本与原始 CSV 的行一起写入；界面只经排队的通知更新；停止或换了一批之后，
/// 在途的回调与排队中的通知都不能再改样本、原始 CSV 或链路条状态。
/// </summary>
public class LiveCalibrationCollectorTests : IDisposable
{
    private readonly string _rawDir = Path.Combine(Path.GetTempPath(), $"collector_raw_{Guid.NewGuid():N}");
    private readonly DataBus _bus = new();
    private readonly CalibrationSampleSet _samples = new();
    private readonly CalibrationRawCsvRecorder _recorder;
    private readonly ConcurrentQueue<Action> _ui = new();   // 排队的界面通知，测试决定何时执行
    private readonly LiveCalibrationCollector _collector;
    private readonly List<(double[][] Added, int Count)> _added = new();
    private readonly List<string> _layoutChanges = new();
    private readonly List<string> _liveValues = new();

    public LiveCalibrationCollectorTests()
    {
        _recorder = new CalibrationRawCsvRecorder(_rawDir);
        _collector = new LiveCalibrationCollector(_bus, _samples, _recorder, _ui.Enqueue);
        _collector.SamplesAdded += (added, count) => _added.Add((added.ToArray(), count));
        _collector.LayoutChanged += _layoutChanges.Add;
        _collector.LiveValuesChanged += _liveValues.Add;
    }

    public void Dispose()
    {
        _collector.Dispose();
        _recorder.Close();
        if (Directory.Exists(_rawDir)) Directory.Delete(_rawDir, recursive: true);
    }

    private void RunUi()
    {
        while (_ui.TryDequeue(out var action)) action();
    }

    private async Task<LiveCalibrationPlan> StartAsync(int[] map, bool manual, int channels, string unit = "nT")
    {
        var names = Enumerable.Range(0, channels).Select(i => $"B{i}").ToArray();
        await _bus.PublishAcquisitionStartingAsync(new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = channels,
            ChannelNamesOverride = names, ChannelUnitsOverride = Enumerable.Repeat(unit, channels).ToArray(),
        });
        var generation = _samples.Replace([], [], unit, map.Length, "live", map);
        var plan = new LiveCalibrationPlan(map, map.Select(i => names[i]).ToArray(),
            _bus.AcquisitionChannelNames, _bus.AcquisitionChannelUnits, manual, generation);
        _recorder.Close();
        _recorder.Open(new CalibrationRawCsvHeader("collector", "TriaxialFluxgate", unit, manual ? "Manual48" : "Continuous", plan.Labels));
        _collector.Start(plan);
        return plan;
    }

    private void Publish(params double[] values) =>
        _bus.PublishReading(new MagnetometerReading { Timestamp = new DateTime(2026, 1, 1, 8, 0, 0), ChannelValues = values });

    private string[] RawDataRows()
    {
        _recorder.Close();
        return File.ReadAllLines(Assert.IsType<string>(_recorder.FilePath))
            .SkipWhile(l => !l.StartsWith("point_index,")).Skip(1).ToArray();
    }

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.SmallSync)]
    [InlineData(ClockJumps.Back)]
    [InlineData(ClockJumps.Forward)]
    public async Task LiveValuesKeepTheirPaceWhenTheClockIsChanged(int jumpSeconds)
    {
        var clock = new ManualClock();
        _collector.Time = clock;
        await StartAsync([0, 1, 2], manual: false, channels: 3);
        Publish(1, 1, 1);
        clock.Jump(TimeSpan.FromSeconds(jumpSeconds));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Publish(2, 2, 2);
        RunUi();
        Assert.Contains("1.0", Assert.Single(_liveValues)); // 不到 0.2 秒
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Publish(3, 3, 3);
        RunUi();
        Assert.Equal(2, _liveValues.Count);
        Assert.Contains("3.0", _liveValues[1]);
    }

    [Fact]
    public async Task ContinuousReadingsAddSamplesAndRawRowsTogetherAndReachTheUiOnlyThroughThePost()
    {
        await StartAsync([3, 1, 2], manual: false, channels: 4);
        for (int i = 0; i < 3; i++) Publish(i, 10 + i, 20 + i, 30 + i);

        // 接收线程已加入样本并写了对应的行，界面还没有收到通知。
        Assert.Equal(3, _samples.Count);
        Assert.Equal(3, _recorder.Status.Rows);
        Assert.Empty(_added);

        RunUi();
        var (added, count) = Assert.Single(_added);   // 一批读数只排一次界面更新
        Assert.Equal(3, count);
        Assert.Equal([[30d, 10, 20], [31d, 11, 21], [32d, 12, 22]], added);
        Assert.Equal($"B3 {30d:0.0}   B1 {10d:0.0}   B2 {20d:0.0}", _liveValues[0]);   // 约 5 次/秒，只显示第一条

        _collector.Stop();
        Assert.Equal(["1,2026-01-01 08:00:00.000,30,10,20", "2,2026-01-01 08:00:00.000,31,11,21", "3,2026-01-01 08:00:00.000,32,12,22"],
            RawDataRows());
    }

    [Fact]
    public async Task StopDeliversPendingSamplesOnceAndLateCallbacksAddNothing()
    {
        await StartAsync([0, 1, 2], manual: false, channels: 3);
        Publish(1, 2, 3);

        _collector.Stop();   // 停止时交出还没显示的样本，不必等排队的通知
        Assert.Equal(1, Assert.Single(_added).Count);
        RunUi();   // 排队的刷新与实时值到达时已停止：不再通知
        Assert.Single(_added);
        Assert.Empty(_liveValues);

        // 退订前已经开始、停止之后才执行完的回调：不加入样本，不写行，也不排通知。
        _collector.OnReadingReceived(new MagnetometerReading { Timestamp = DateTime.Now, ChannelValues = [4, 5, 6] });
        Assert.Equal(1, _samples.Count);
        Assert.Equal(1, _recorder.Status.Rows);
        Assert.True(_ui.IsEmpty);
        Assert.False(_collector.IsCollecting);
    }

    [Fact]
    public async Task ManualStateIsPublishedOnlyWhileManualCollectionRuns()
    {
        await StartAsync([0, 1, 2], manual: true, channels: 3);
        var state = _bus.ManualOrthoState;
        Assert.True(state.IsActive);
        Assert.Equal(_recorder.FilePath, state.RawFilePath);
        Assert.Equal("等待数据缓冲...", state.StatusMessage);

        Publish(1, 2, 3);
        Assert.Equal("缓冲中 (1/10)", state.StatusMessage);
        Assert.Equal(0, _samples.Count);   // 手动模式只缓冲，记录点时才加入样本

        _collector.Stop();
        Assert.False(state.IsActive);
        RunUi();
        Assert.Empty(_liveValues);   // 停止前排队的实时值被丢弃

        // 停止之后，在途的回调、记录 / 撤销 / 清空和状态发布都不能把链路条改回“采集中”。
        _collector.OnReadingReceived(new MagnetometerReading { Timestamp = DateTime.Now, ChannelValues = [1, 2, 3] });
        _collector.PublishManualStatus("可以记录");
        Assert.Null(_collector.RecordPoint());
        Assert.Null(_collector.UndoLastPoint());
        Assert.Null(_collector.ClearPoints());
        Assert.False(_collector.SelectPoint(3));
        Assert.False(_collector.SkipPoint());
        Assert.Null(_collector.CurrentPoint);
        Assert.Null(_collector.GuideInput(null));
        Assert.False(state.IsActive);
    }

    [Fact]
    public async Task ManualPointsAverageTheLastTenReadingsAndKeepRawRowsInStep()
    {
        await StartAsync([0, 1, 2, 3, 4, 5], manual: true, channels: 6);
        Assert.Contains("还没有收到读数", _collector.RecordPoint()!.Error);
        for (int i = 0; i < 5; i++) Publish(1, 2, 3, 4, 5, 6);
        var early = _collector.RecordPoint()!;
        Assert.Contains("5/10", early.Error);
        Assert.Equal(0, _samples.Count);
        Assert.False(_bus.ManualOrthoState.HasEnoughBuffer);

        // 共 12 条读数，只取最近 10 条（i = 2..11）的均值；第二组与第一组逐点对应。
        for (int i = 0; i < 12; i++) Publish(i, i, i, 10 + i, 10 + i, 10 + i);
        Assert.True(_bus.ManualOrthoState.HasEnoughBuffer);
        // 只满足 10 条还不能说“可以记录”：是否到位、停稳由指导提示判断。
        Assert.DoesNotContain("可以记录", _bus.ManualOrthoState.StatusMessage);
        var point = _collector.RecordPoint()!;
        Assert.Null(point.Error);
        Assert.Equal([6.5, 6.5, 6.5], point.Sample);
        Assert.Equal((1, 10, 10), (point.Count, point.Buffered, point.Averaged));
        Assert.Equal((0, 0, false), (point.Point, point.Index, point.Replaced));
        Assert.Equal([[16.5, 16.5, 16.5]], _samples.Snapshot().Second);
        Assert.False(_bus.ManualOrthoState.HasEnoughBuffer);   // 上一姿态的读数不再计入下一点

        void Fill(double v) { for (int i = 0; i < 10; i++) Publish(v, v, v, 10 + v, 10 + v, 10 + v); }
        Fill(20);
        Assert.Equal(2, _collector.RecordPoint()!.Count);
        Assert.Equal(new ManualPointChange(1, 1, 1, false), _collector.UndoLastPoint());
        Assert.Equal(1, _collector.ClearPoints());
        Assert.Null(_collector.UndoLastPoint());   // 没有点可撤销
        Fill(30);
        Assert.Equal(1, _collector.RecordPoint()!.Count);
        Assert.Empty(_added);   // 手动点由调用方直接显示，不经过“新增样本”通知

        _collector.Stop();
        var rows = RawDataRows();
        Assert.Equal(5, rows.Length);
        Assert.StartsWith("1,", rows[0]);
        Assert.EndsWith(",6.5,6.5,6.5,16.5,16.5,16.5", rows[0]);
        Assert.StartsWith("2,", rows[1]);
        Assert.EndsWith("已撤销第 2 点", rows[2]);
        Assert.EndsWith("已清空之前的 1 点，重新记录", rows[3]);
        Assert.StartsWith("3,", rows[4]);
    }

    /// <summary>方向互相抵消时指导不提示“可以记录”，但只作提示，用户仍可以手动记录。</summary>
    [Fact]
    public async Task ManualPointCanStillBeRecordedWhenTheGuideSeesOppositeDirections()
    {
        await StartAsync([0, 1, 2], manual: true, channels: 3);
        for (int i = 0; i < 10; i++) Publish(0, i < 5 ? -100 : 101, 0);
        Assert.True(_bus.ManualOrthoState.HasEnoughBuffer);

        var point = _collector.RecordPoint()!;

        Assert.Null(point.Error);
        Assert.Equal([0d, .5, 0], point.Sample);
        Assert.Equal(1, _samples.Count);
    }

    [Fact]
    public async Task JointRetake_IgnoresAnInFlightCallbackFromTheSameBatch()
    {
        var previous = await StartAsync([0, 1, 2, 3, 4, 5], manual: true, channels: 6);
        _collector.Stop();
        _collector.Start(previous with { RetakePoint = 3 });
        _collector.OnReadingReceived(new MagnetometerReading { ChannelValues = [99, 99, 99, 99, 99, 99] }, previous);
        Assert.Equal(0, _collector.BufferedCount);
        for (int i = 0; i < 9; i++) Publish(1, 2, 3, 4, 5, 6);
        Assert.Contains("9/10", _collector.RecordPoint()!.Error);
        Publish(1, 2, 3, 4, 5, 6);
        Assert.Null(_collector.RecordPoint()!.Error);
        var data = _samples.Snapshot();
        Assert.Equal([1d, 2, 3], Assert.Single(data.First));
        Assert.Equal([4d, 5, 6], Assert.Single(data.Second));
    }

    [Fact]
    public async Task ManualPointNeverMixesReadingsFromThePreviousPose()
    {
        await StartAsync([0, 1, 2], manual: true, channels: 3);
        for (int i = 0; i < 10; i++) Publish(100, 0, 0);
        Assert.Null(_collector.RecordPoint()!.Error);
        // 转到新姿态后只来了 5 条：旧写法会取 5 条旧读数 + 5 条新读数的均值。
        for (int i = 0; i < 5; i++) Publish(0, 100, 0);
        Assert.Contains("5/10", _collector.RecordPoint()!.Error);
        Assert.Equal(1, _samples.Count);
        for (int i = 0; i < 5; i++) Publish(0, 100, 0);
        Assert.Equal([0d, 100, 0], _collector.RecordPoint()!.Sample);

        // 换点、跳过、撤销后同样重新收集。
        foreach (var change in new Action[] { () => _collector.SelectPoint(10), () => _collector.SkipPoint(), () => _collector.UndoLastPoint() })
        {
            for (int i = 0; i < 10; i++) Publish(1, 2, 3);
            Assert.True(_bus.ManualOrthoState.HasEnoughBuffer);
            change();
            Assert.False(_bus.ManualOrthoState.HasEnoughBuffer);
            Assert.Equal(0, _collector.BufferedCount);
        }
    }

    [Fact]
    public async Task SkippingSelectingAndReRecordingAreTraceableInTheRawFile()
    {
        await StartAsync([0, 1, 2], manual: true, channels: 3);
        void Record(double v)
        {
            for (int i = 0; i < 10; i++) Publish(v, v, v);
            Assert.Null(_collector.RecordPoint()!.Error);
        }
        Record(1);
        Assert.True(_collector.SkipPoint());           // 跳过第 2 点
        Assert.Equal(2, _collector.CurrentPoint);
        Record(3);
        Assert.True(_collector.SelectPoint(0));
        Record(10);                                    // 重录第 1 点
        Assert.Equal(1, _collector.CurrentPoint);      // 回到最前面的未记录点
        Record(2);
        Assert.Equal(3, _collector.CurrentPoint);
        Assert.False(_collector.SelectPoint(48));

        Assert.Equal([[10d, 10, 10], [3d, 3, 3], [2d, 2, 2]], _samples.Snapshot().First);
        Assert.Equal([0, 2, 1], _samples.ManualPointRecords(out _).Select(r => r.Point));
        _collector.Stop();
        // 数据行格式不变；行号与点号不一致时用注释说明。
        var rows = RawDataRows();
        Assert.Equal(["1,…1,1,1", "下一行是第 3 点", "2,…3,3,3", "重录第 1 点：下一行替换该点之前的样本", "3,…10,10,10", "4,…2,2,2"],
            rows.Select(r => r[0] == '#' ? r.Split(' ', 4)[3] : r[..2] + "…" + r[(r.IndexOf(',', 2) + 1)..]));
    }

    [Fact]
    public async Task LayoutChangesAreReportedOnceAndOnlyForTheRunningCollection()
    {
        var first = await StartAsync([0, 1, 2], manual: false, channels: 3);
        Publish(1, 2, 3, 4);   // 读数通道数与协议不符
        Publish(1, 2, 3, 4);
        Assert.Equal(0, _samples.Count);
        _collector.LayoutChanged += _ => _collector.Stop();   // 与校正页一致：收到通知即停止

        RunUi();
        Assert.Equal("读数的通道数与协议不一致，已停止拟合数据采集。", Assert.Single(_layoutChanges));
        Assert.Equal(0, _recorder.Status.Rows);

        // 上一次采集排队的通知在新一次采集开始之后才到达：属于已经停止的那次采集，丢弃。
        _layoutChanges.Clear();
        var second = await StartAsync([0, 1, 2], manual: false, channels: 3);
        Assert.NotSame(first, second);
        Publish(1, 2, 3);      // 排一次实时值
        Publish(1, 2, 3, 4);   // 排一次通道数不符的通知
        _collector.Stop();
        await StartAsync([0, 1, 2], manual: false, channels: 3);
        RunUi();
        Assert.Empty(_layoutChanges);
        Assert.Empty(_liveValues);
        Assert.True(_collector.IsCollecting);

        // 换了协议：通道名称或单位与开始时不同。
        await _bus.PublishAcquisitionStartingAsync(new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 3,
            ChannelNamesOverride = ["Bz", "By", "Bx"], ChannelUnitsOverride = ["nT", "nT", "nT"],
        });
        Publish(1, 2, 3);
        RunUi();
        Assert.Equal("连接的通道布局已改变，已停止拟合数据采集，请重新选择拟合通道后开始。", Assert.Single(_layoutChanges));
        Assert.Equal(0, _samples.Count);
    }

    [Fact]
    public async Task ReadingsForAReplacedBatchAreNotAddedAndWriteNoRow()
    {
        await StartAsync([0, 1, 2], manual: false, channels: 3);
        Publish(1, 2, 3);
        // 样本换成了另一批（例如导入）：带旧代号的读数不能混入，也不写原始行，行号仍与样本对应。
        _samples.Replace([[7, 8, 9]], [], "nT", 3);
        Publish(4, 5, 6);

        Assert.Equal([[7d, 8, 9]], _samples.Snapshot().First);
        Assert.Equal(1, _recorder.Status.Rows);
        RunUi();
        Assert.Single(Assert.Single(_added).Added);
    }

    [Fact]
    public async Task TheReceiveThreadNeverWaitsForTheUi()
    {
        await StartAsync([0, 1, 2], manual: false, channels: 3);
        const int count = 1000;
        // 界面线程一直不处理排队的通知：接收线程照样把全部读数收完。
        await Task.Run(() => { for (int i = 0; i < count; i++) Publish(i, i + 1, i + 2); }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(count, _samples.Count);
        Assert.Equal(count, _recorder.Status.Rows);
        RunUi();
        Assert.Equal(count, _added.Sum(a => a.Added.Length));
        Assert.Equal(count, _added[^1].Count);
        Assert.Equal(Enumerable.Range(0, count).Select(i => (double)i), _added.SelectMany(a => a.Added).Select(s => s[0]));
    }

    [Fact]
    public async Task StartingTwiceIsRejectedAndDisposeDropsPendingSamples()
    {
        var plan = await StartAsync([0, 1, 2], manual: true, channels: 3);
        Assert.Throws<InvalidOperationException>(() => _collector.Start(plan));
        _collector.Stop();

        var generation = _samples.Replace([], [], "nT", 3, "live", [0, 1, 2]);
        _collector.Start(plan with { Manual = false, Generation = generation });
        Publish(1, 2, 3);
        _collector.Dispose();
        RunUi();
        Assert.Empty(_added);
        Assert.False(_bus.ManualOrthoState.IsActive);
        Publish(4, 5, 6);   // 已退订
        Assert.Equal(1, _samples.Count);
    }

    // ---- 断开重连（Issue #35-09）----

    /// <summary>只提供连接状态的假连接：测试直接触发状态事件。</summary>
    private sealed class FakeConnection(string port) : MagnetometerSystem.Core.Communication.IDeviceConnection
    {
        public event EventHandler<byte[]>? DataReceived { add { } remove { } }
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged;
        public bool IsConnected { get; private set; } = true;
        public ConnectionConfig Config { get; } = new() { Type = ConnectionType.Serial, PortName = port };
        public void Raise(bool connected) { IsConnected = connected; ConnectionStateChanged?.Invoke(this, connected); }
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task SendAsync(byte[] data, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private void PublishMany(int count, double value) { for (int i = 0; i < count; i++) Publish(value, value, value); }

    [Fact]
    public async Task ANewConnectionClearsTheLastValuesUntilItsFirstReading_ButAnAutomaticReconnectDoesNot()
    {
        var first = new FakeConnection("COM3");
        _bus.PublishConnectionChanged(first);
        await StartAsync([0, 1, 2], manual: true, channels: 3);
        Publish(50, 50, 50);
        first.Raise(false);
        first.Raise(true); // 同一次采集内自动重连：连接对象不变
        RunUi();
        Assert.Contains("50.0", Assert.Single(_liveValues));

        _bus.PublishConnectionChanged(null);
        _bus.PublishConnectionChanged(new FakeConnection("COM8"));
        RunUi();
        Assert.Equal("—", _liveValues[^1]);
        _collector.Stop();
    }

    [Fact]
    public async Task DisconnectDropsBufferedReadingsKeepsPointsAndTheNextDeviceStartsFresh()
    {
        _bus.PublishConnectionChanged(new FakeConnection("COM3"));
        var plan = await StartAsync([0, 1, 2], manual: true, channels: 3);
        PublishMany(10, 50);
        Assert.Null(_collector.RecordPoint()!.Error);
        PublishMany(10, 100);
        Assert.True(_bus.ManualOrthoState.HasEnoughBuffer);

        _bus.PublishConnectionChanged(null);
        _bus.PublishAcquisitionStopped();
        Assert.False(_bus.ManualOrthoState.HasEnoughBuffer);
        Assert.Contains("断开", _bus.ManualOrthoState.StatusMessage);
        Assert.NotNull(_collector.RecordPoint()!.Error);
        Assert.Equal([[50d, 50, 50]], _samples.Snapshot().First);   // 已记录的点保留

        // 同样的通道布局重新连接（可能是另一台设备）：不足 10 条不能记录，满 10 条只用新读数。
        await _bus.PublishAcquisitionStartingAsync(new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 3,
            ChannelNamesOverride = plan.LayoutNames.ToArray(), ChannelUnitsOverride = plan.LayoutUnits.ToArray(),
        });
        _bus.PublishConnectionChanged(new FakeConnection("COM8"));
        PublishMany(9, 200);
        Assert.False(_bus.ManualOrthoState.HasEnoughBuffer);
        Assert.Contains("9/10", _collector.RecordPoint()!.Error);
        PublishMany(1, 200);
        Assert.True(_bus.ManualOrthoState.HasEnoughBuffer);
        var point = _collector.RecordPoint()!;
        Assert.Equal([200d, 200, 200], point.Sample);
        Assert.Equal((2, 1), (point.Count, point.Point));

        // 归属可追溯：两次连接各自的数据行由注释分开，数据行格式不变。
        _collector.Stop();
        var rows = RawDataRows();
        Assert.Equal(4, rows.Length);
        Assert.StartsWith("1,", rows[0]);
        Assert.Contains("COM3", rows[1]);
        Assert.StartsWith("#", rows[1]);
        Assert.Contains("COM8", rows[2]);
        Assert.StartsWith("#", rows[2]);
        Assert.StartsWith("2,", rows[3]);
    }

    [Theory]
    [InlineData(false, ClockJumps.Back)]
    [InlineData(true, ClockJumps.Forward)]
    public async Task JointRetake_UsesOnlyFramesWhoseFirstByteArrivedAfterStart(bool recordRaw, int jump)
    {
        Directory.CreateDirectory(_rawDir);
        var database = new DatabaseInitializer(Path.Combine(_rawDir, "retake.db"));
        await database.InitializeAsync();
        var time = new ManualClock();
        var bus = new DataBus { Clock = new AcquisitionClock(time) };
        using var storage = new SqliteStorageService(database, bus);
        using var collector = new LiveCalibrationCollector(bus, _samples, _recorder, _ui.Enqueue);
        var engine = new AcquisitionEngine(bus, storage);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var limit = TimeSpan.FromSeconds(10);
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.ReadingReceived += _ =>
        {
            if (blocked.TrySetResult()) release.Wait(limit + limit);
        };
        var processed = Channel.CreateUnbounded<MagnetometerReading>();
        bus.ProcessedReadingReceived += r => processed.Writer.TryWrite(r);
        async Task<MagnetometerReading> ReadAsync() => await processed.Reader.ReadAsync().AsTask().WaitAsync(limit);
        const string fresh = "1,2,3,4,5,6\n";
        static byte[] Repeat(string row, int count) => Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(row, count)));
        try
        {
            var accept = listener.AcceptTcpClientAsync();
            await engine.StartAsync(new ConnectionFactory(), new ConnectionConfig
            {
                Type = ConnectionType.Tcp, IpAddress = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                AutoReconnect = true, ReconnectDelayMs = 50
            }, ProtocolConfig.CreateDefaultAsciiDualTriaxial(), 100, recordRaw ? new RawRecordingCatalog(database).Create() : null);
            using var peer = await accept.WaitAsync(limit);
            var stream = peer.GetStream();
            // 第一帧阻塞解析分发，后面的十帧和半帧都已被同一连接段接收。
            var queued = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("80,81,82,83,84,85\n", 11)) + "90,91,92,");
            await stream.WriteAsync(queued);
            await blocked.Task.WaitAsync(limit);
            using var timeout = new CancellationTokenSource(limit);
            while (engine.ReceivedBytes < queued.Length) await Task.Delay(5, timeout.Token);
            int[] map = [0, 1, 2, 3, 4, 5];
            var generation = _samples.Replace([], [], "nT", 6, "live", map, manualPoints: true);
            _samples.TryRecordPoint(generation, 3, [11, 12, 13], [14, 15, 16]);
            var plan = new LiveCalibrationPlan(map, bus.AcquisitionChannelNames.ToArray(),
                bus.AcquisitionChannelNames, bus.AcquisitionChannelUnits, true, generation, RetakePoint: 3);
            _recorder.Open(new CalibrationRawCsvHeader("collector", "DualTriaxialFluxgate", "nT", "Manual48", plan.Labels));
            collector.Start(plan);
            time.Jump(TimeSpan.FromSeconds(jump));
            release.Set();
            var stale = await ReadAsync();
            for (int i = 0; i < 10; i++) await ReadAsync();
            Assert.Equal(0, collector.BufferedCount);
            Assert.NotNull(collector.RecordPoint()!.Error);

            // 分包横跨重采起点，收到后半帧也不能计入。模拟旧回调交织在新帧中间。
            await stream.WriteAsync("93,94,95\n"u8.ToArray());
            Assert.Equal(90, (await ReadAsync()).ChannelValues[0]);
            Assert.Equal(0, collector.BufferedCount);
            await stream.WriteAsync(Repeat(fresh, 9));
            for (int i = 0; i < 8; i++) await ReadAsync();
            var cancelled = await ReadAsync();
            collector.OnReadingReceived(stale, plan);
            Assert.Contains("9/10", collector.RecordPoint()!.Error);
            collector.Stop();
            Assert.Equal([11d, 12, 13], Assert.Single(_samples.Snapshot().First));
            Assert.Equal(0, _recorder.Status.Rows);

            // 取消再重采后，同段旧读数和重连前的新读数都不能凑足十帧。
            collector.Start(plan with { });
            collector.OnReadingReceived(cancelled);
            Assert.Equal(0, collector.BufferedCount);
            await stream.WriteAsync(Repeat("20,21,22,23,24,25\n", 9));
            for (int i = 0; i < 9; i++) await ReadAsync();
            Assert.Equal(9, collector.BufferedCount);
            peer.Close();
            using var next = await listener.AcceptTcpClientAsync().WaitAsync(limit);
            await next.GetStream().WriteAsync(Repeat(fresh, 9));
            for (int i = 0; i < 9; i++) await ReadAsync();
            Assert.Contains("9/10", collector.RecordPoint()!.Error);
            await next.GetStream().WriteAsync("11,12,13,14,15,16\n"u8.ToArray());
            await ReadAsync();
            Assert.Null(collector.RecordPoint()!.Error);
            Assert.Equal([2d, 3, 4], Assert.Single(_samples.Snapshot().First));
            Assert.Equal([5d, 6, 7], Assert.Single(_samples.Snapshot().Second));
            Assert.Equal(1, _recorder.Status.Rows);
            await engine.StopAsync().WaitAsync(limit);
            var session = Assert.Single(await storage.GetSessionsAsync());
            var raw = (await storage.GetReadingsAsync(session.Id)).OrderBy(r => r.Id).ToArray();
            Assert.Equal(40, raw.Length);
            Assert.Equal([80d, 81, 82, 83, 84, 85], raw[0].ChannelValues);
            Assert.Equal([90d, 91, 92, 93, 94, 95], raw[11].ChannelValues);
            Assert.Equal([11d, 12, 13, 14, 15, 16], raw[^1].ChannelValues);
        }
        finally
        {
            release.Set();
            await engine.StopAsync();
            storage.Dispose();
            using var connection = new SqliteConnection(database.ConnectionString);
            SqliteConnection.ClearPool(connection);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedReadingsStayOnTheirSideOfATcpReconnect(bool manual)
    {
        Directory.CreateDirectory(_rawDir);
        var database = new DatabaseInitializer(Path.Combine(_rawDir, "samples.db"));
        await database.InitializeAsync();
        using var storage = new SqliteStorageService(database, _bus);
        var engine = new AcquisitionEngine(_bus, storage);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var limit = TimeSpan.FromSeconds(5);
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bus.ReadingReceived += _ =>
        {
            if (blocked.TrySetResult()) release.Wait(limit + limit);
        };
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bus.ProcessedReadingReceived += r => { if (r.ChannelValues[0] == 20) processed.TrySetResult(); };
        try
        {
            var accept = listener.AcceptTcpClientAsync();
            await engine.StartAsync(new ConnectionFactory(), new ConnectionConfig
            {
                Type = ConnectionType.Tcp, IpAddress = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                AutoReconnect = true, ReconnectDelayMs = 50
            }, ProtocolConfig.CreateDefaultAsciiTriaxial(), 100);
            int[] map = [0, 1, 2];
            var generation = _samples.Replace([], [], "nT", 3, "live", map);
            var plan = new LiveCalibrationPlan(map, ["X", "Y", "Z"], _bus.AcquisitionChannelNames, _bus.AcquisitionChannelUnits, manual, generation);
            _recorder.Open(new CalibrationRawCsvHeader("collector", "TriaxialFluxgate", "nT", manual ? "Manual48" : "Continuous", plan.Labels));
            _collector.Start(plan);
            using (var first = await accept.WaitAsync(limit))
            {
                await first.GetStream().WriteAsync("10,1,1\n11,1,1\n"u8.ToArray());
                await blocked.Task.WaitAsync(limit);
            }
            using var second = await listener.AcceptTcpClientAsync().WaitAsync(limit);
            await second.GetStream().WriteAsync("20,2,2\n"u8.ToArray());
            using var timeout = new CancellationTokenSource(limit);
            while (engine.ReceivedBytes < 21) await Task.Delay(5, timeout.Token);
            release.Set();
            await processed.Task.WaitAsync(limit);
            Assert.Equal(1, _collector.BufferedCount);
            if (manual) Assert.Contains("1/10", _collector.RecordPoint()!.Error);
            await engine.StopAsync().WaitAsync(limit);
            _collector.Stop();
            if (!manual)
            {
                Assert.Equal([10d, 11, 20], _samples.Snapshot().First.Select(r => r[0]));
                var rows = RawDataRows();
                Assert.StartsWith("1,", rows[0]);
                Assert.StartsWith("2,", rows[1]);
                Assert.Contains("连接已断开", rows[2]);
                Assert.Contains("已重新连接", rows[3]);
                Assert.StartsWith("3,", rows[4]);
            }
        }
        finally
        {
            release.Set();
            await engine.StopAsync();
            storage.Dispose();
            using var connection = new SqliteConnection(database.ConnectionString);
            SqliteConnection.ClearPool(connection);
        }
    }

    [Fact]
    public async Task LinkLossOnTheSameConnectionAlsoDropsBufferedReadings()
    {
        // TCP 自动重连：连接对象不变，只有状态事件。
        var connection = new FakeConnection("COM3");
        _bus.PublishConnectionChanged(connection);
        await StartAsync([0, 1, 2], manual: true, channels: 3);
        PublishMany(9, 100);
        connection.Raise(false);
        connection.Raise(true);
        PublishMany(1, 200);
        Assert.Contains("1/10", _collector.RecordPoint()!.Error);
        PublishMany(9, 200);
        Assert.Equal([200d, 200, 200], _collector.RecordPoint()!.Sample);
    }
}
