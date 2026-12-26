using System.IO;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Processing;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.App.Tests;

/// <summary>区间统计与导出必须出自选择区间时的同一批原始行、名称和单位。</summary>
public class IntervalSourceTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static SensorConfig Config(string name, string unit) => new()
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = [name], ChannelUnitsOverride = [unit],
    };

    private static void Publish(DataBus bus, double seconds, double value) => bus.PublishProcessedReading(
        new MagnetometerReading { Timestamp = Start.AddSeconds(seconds), ChannelValues = [value] });

    private static async Task<string[]> ExportAsync(IntervalAnalysisViewModel vm)
    {
        var path = Path.Combine(Path.GetTempPath(), $"interval-source-{Guid.NewGuid():N}.csv");
        try
        {
            await vm.ExportToFileAsync(path);
            return File.Exists(path) ? File.ReadAllLines(path) : [];
        }
        finally { File.Delete(path); }
    }

    private static void Select(IntervalAnalysisViewModel vm, string start, string end)
    {
        vm.IntervalStartInput = start; vm.IntervalEndInput = end;
        vm.ApplyIntervalSelection();
    }

    /// <summary>设备补来一帧更早的数据：只有这一帧往回，后面的横轴、统计和导出不变。</summary>
    [Fact]
    public async Task AFrameArrivingLateDoesNotMoveTheRowsAfterIt()
    {
        var buffer = new ChartSampleBuffer();
        buffer.Reset(1, ["D"], ["nT"]);
        double[] seconds = [0, 1, 2, 1, 3, 4];
        for (int i = 0; i < seconds.Length; i++)
            buffer.Append(new MagnetometerReading { Timestamp = Start.AddSeconds(seconds[i]), ChannelValues = [i + 1] });
        var all = buffer.Capture(0);
        Assert.Equal(seconds, all.Times);

        var vm = new IntervalAnalysisViewModel(() => new ChartRawSnapshot(all.Times, all.Raw, ["D"], ["nT"]), new FakeDialogService());
        Select(vm, "3", "4");
        Assert.Equal((2, 5.5), (vm.IntervalStatistics!.SampleCount, vm.IntervalStatistics.ChannelStats[0].Mean));
        Assert.Equal(["ElapsedSeconds,\"D (nT)\"", "3,5", "4,6"], await ExportAsync(vm));
    }

    [Fact]
    public async Task ExportAfterTheSnapshotChangesUsesTheRowsBehindTheStatistics()
    {
        var current = new ChartRawSnapshot([0, 1], [[10, 10]], ["A"], ["uT"]);
        var vm = new IntervalAnalysisViewModel(() => current, new FakeDialogService());
        Select(vm, "0", "1");
        Assert.Equal(10, vm.IntervalStatistics!.ChannelStats[0].Mean);

        current = new ChartRawSnapshot([0, 1], [[80, 80]], ["B"], ["nT"]);

        Assert.Equal(["ElapsedSeconds,\"A (uT)\"", "0,10", "1,10"], await ExportAsync(vm));
        Assert.Equal(10, vm.IntervalStatistics!.ChannelStats[0].Mean);

        Select(vm, "0", "1"); // 重新选择后，两者一起换成新的一批。
        Assert.Equal("B", vm.IntervalStatistics!.ChannelStats[0].ChannelName);
        Assert.Equal(["ElapsedSeconds,\"B (nT)\"", "0,80", "1,80"], await ExportAsync(vm));
    }

    [Fact]
    public Task SwitchingTheChartSourceKeepsTheSelectedBatchAndHidesItsShadeOnTheNewCurve() => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus();
        using var chart = new RealtimeChartViewModel(bus);
        bus.PublishAcquisitionStarted(Config("A", "uT"));
        await WpfTestHost.PumpAsync();
        chart.StopRenderTimer();
        for (int i = 0; i < 3; i++) Publish(bus, i, 10);
        Select(chart.Interval, "0", "1");
        Assert.NotNull(chart.Overlay.Interval);

        bus.PublishAcquisitionStarted(Config("B", "nT"));
        await WpfTestHost.PumpAsync();
        chart.StopRenderTimer();
        for (int i = 0; i < 3; i++) Publish(bus, i, 80);

        Assert.Equal("A", chart.Interval.IntervalStatistics!.ChannelStats[0].ChannelName);
        Assert.Equal(["ElapsedSeconds,\"A (uT)\"", "0,10", "1,10"], await ExportAsync(chart.Interval));
        Assert.True(chart.Interval.IsFromPreviousSource);
        Assert.Null(chart.Overlay.Interval); // 阴影属于上一批数据，不能画在新曲线上。

        Select(chart.Interval, "0", "1");
        Assert.False(chart.Interval.IsFromPreviousSource);
        Assert.NotNull(chart.Overlay.Interval);
        Assert.Equal(["ElapsedSeconds,\"B (nT)\"", "0,80", "1,80"], await ExportAsync(chart.Interval));
        bus.PublishAcquisitionStopped(); await WpfTestHost.PumpAsync();
    });

    [Fact]
    public Task SelectionSurvivesBufferWrapAround() => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus();
        using var chart = new RealtimeChartViewModel(bus);
        bus.PublishAcquisitionStarted(Config("A", "nT"));
        await WpfTestHost.PumpAsync();
        chart.StopRenderTimer();
        for (int i = 0; i < 3; i++) Publish(bus, i, 10 + i);
        Select(chart.Interval, "0", "1");

        for (int i = 0; i < ChartSampleBuffer.DefaultCapacity; i++) Publish(bus, 3 + i, 500);

        Assert.Equal(10.5, chart.Interval.IntervalStatistics!.ChannelStats[0].Mean);
        Assert.Equal(["ElapsedSeconds,\"A (nT)\"", "0,10", "1,11"], await ExportAsync(chart.Interval));
        bus.PublishAcquisitionStopped(); await WpfTestHost.PumpAsync();
    });

    [Fact]
    public Task PausedSelectionUsesTheFrozenCurveWhileAcquisitionContinues() => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus();
        using var chart = new RealtimeChartViewModel(bus);
        bus.PublishAcquisitionStarted(Config("A", "nT"));
        await WpfTestHost.PumpAsync();
        chart.StopRenderTimer();
        for (int i = 0; i < 3; i++) Publish(bus, i, 10 + i);
        chart.IsPaused = true;
        // 暂停后继续采集，实时缓冲已经覆盖掉画面上的点。
        for (int i = 0; i < ChartSampleBuffer.DefaultCapacity; i++) Publish(bus, 3 + i, 500);

        Select(chart.Interval, "0", "1");
        Assert.Equal(2, chart.Interval.IntervalStatistics!.SampleCount);
        Assert.Equal(10.5, chart.Interval.IntervalStatistics.ChannelStats[0].Mean);
        chart.IsPaused = false;
        Assert.Equal(["ElapsedSeconds,\"A (nT)\"", "0,10", "1,11"], await ExportAsync(chart.Interval));
        bus.PublishAcquisitionStopped(); await WpfTestHost.PumpAsync();
    });
}
