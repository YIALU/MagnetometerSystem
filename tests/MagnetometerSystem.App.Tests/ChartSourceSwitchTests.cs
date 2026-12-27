using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.App.Tests;

/// <summary>换了数据源、首帧还没到时，不能显示上一次测量的最新值和统计。</summary>
public class ChartSourceSwitchTests
{
    private static readonly SensorConfig Config = new()
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["Bx"], ChannelUnitsOverride = ["nT"],
    };

    private static async Task StartAsync(DataBus bus, RealtimeChartViewModel chart)
    {
        bus.PublishAcquisitionStarted(Config);
        await WpfTestHost.PumpAsync();
        chart.StopRenderTimer();
    }

    private static void Publish(DataBus bus, double value) =>
        bus.PublishProcessedReading(new MagnetometerReading { Timestamp = DateTime.UtcNow, ChannelValues = [value] });

    [Fact]
    public Task SameLayoutFromANewSourceShowsWaitingUntilItsFirstReading() => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus();
        using var chart = new RealtimeChartViewModel(bus);
        await StartAsync(bus, chart);
        Publish(bus, 150);
        chart.RefreshPlot();
        chart.SetHoverTime(0);
        Assert.Equal("150 nT", chart.ChannelConfigs[0].LatestValue);
        Assert.Single(chart.StatisticsRows);
        chart.ChannelConfigs[0].Visible = false;
        var channel = chart.ChannelConfigs[0];

        bus.PublishAcquisitionStopped();
        await WpfTestHost.PumpAsync();
        Assert.Equal("150 nT", channel.LatestValue); // 停止后仍可查看最后的值
        await StartAsync(bus, chart);

        void AssertWaiting()
        {
            Assert.Equal("—", channel.LatestValue);
            Assert.Empty(chart.StatisticsRows);
            Assert.Contains("等待", chart.StatisticsText);
            Assert.Null(chart.CrosshairText(channel));
        }
        AssertWaiting();
        chart.RefreshPlot(); // 没有读数时刷新也不变
        AssertWaiting();
        Assert.Same(channel, chart.ChannelConfigs[0]);
        Assert.False(channel.Visible); // 通道设置保留

        Publish(bus, 80);
        chart.RefreshPlot();
        Assert.Equal("80 nT", channel.LatestValue);
        Assert.Equal(80, Assert.Single(chart.StatisticsRows).Stats.Mean);
        bus.PublishAcquisitionStopped();
        await WpfTestHost.PumpAsync();
    });

    /// <summary>首帧先于界面处理“采集开始”到达：清掉旧值之后要显示这一帧，不能停在等待。</summary>
    [Fact]
    public Task AFirstReadingAheadOfTheUiIsNotLost() => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus();
        using var chart = new RealtimeChartViewModel(bus);
        await StartAsync(bus, chart);
        Publish(bus, 150);
        chart.RefreshPlot();
        bus.PublishAcquisitionStarted(Config);
        Publish(bus, 80);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (chart.ChannelConfigs[0].LatestValue != "80 nT" && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.Equal("80 nT", chart.ChannelConfigs[0].LatestValue);
        Assert.Equal(80, Assert.Single(chart.StatisticsRows).Stats.Mean);
        bus.PublishAcquisitionStopped();
        await WpfTestHost.PumpAsync();
    });
}
