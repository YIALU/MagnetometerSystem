using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Processing;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.App.Tests;

/// <summary>“显示点数上限”：0 表示不限，有效目标至少为 2；1 和负数在入口处理，不能让曲线和统计停更。</summary>
public class DownsampleTargetTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public Task InvalidTargetIsRejectedAtTheInputAndRefreshContinues(int invalid) => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus();
        using var chart = new RealtimeChartViewModel(bus);
        ChartFrame? frame = null;
        chart.FrameReady += f => frame = f;
        bus.PublishAcquisitionStarted(new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["Bx"], ChannelUnitsOverride = ["nT"],
        });
        await WpfTestHost.PumpAsync();
        chart.StopRenderTimer();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        void Publish(int i) => bus.PublishProcessedReading(new MagnetometerReading { Timestamp = start.AddSeconds(i), ChannelValues = [i] });
        for (int i = 0; i < 10; i++) Publish(i);
        chart.DownsampleTargetCount = 5;

        chart.DownsampleTargetCount = invalid;

        Assert.Null(Record.Exception(chart.RefreshPlot));
        Assert.Equal(5, chart.DownsampleTargetCount); // 恢复为原来的有效值
        Assert.Contains("不小于 2", chart.DownsampleNotice);
        Assert.Equal(5, Assert.Single(frame!.Curves).Xs.Length);
        Publish(10);
        chart.RefreshPlot();
        Assert.Equal(10, frame!.Curves[0].Xs[^1]);
        Assert.Contains("10", chart.StatisticsText);

        chart.DownsampleTargetCount = 2;
        Assert.Null(chart.DownsampleNotice);
        chart.RefreshPlot();
        Assert.Equal([0d, 10], frame!.Curves[0].Xs);
        chart.DownsampleTargetCount = 0; // 不限
        chart.RefreshPlot();
        Assert.Equal(11, frame!.Curves[0].Xs.Length);
        Assert.Equal(11, chart.DataPointCount);
        bus.PublishAcquisitionStopped(); await WpfTestHost.PumpAsync();
    });
}
