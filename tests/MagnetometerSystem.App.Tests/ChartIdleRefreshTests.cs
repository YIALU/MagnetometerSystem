using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Tests;
using ScottPlot.Plottables;

using Xunit.Abstractions;

namespace MagnetometerSystem.App.Tests;

/// <summary>
/// 没有新内容时曲线不取数、不重绘，有新内容时一定画出来。用真实的刷新定时器和屏幕外窗口中的真实曲线视图；
/// CI 上的次数和耗时只用于对比修改前后，不等于实机测量。
/// </summary>
public class ChartIdleRefreshTests(ITestOutputHelper output)
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public enum ChartState { 空闲, 暂停, 已断开 }

    [Theory]
    [InlineData(6000)]
    [InlineData(0)]
    public Task IdleConnectionNeitherCapturesNorRedraws(int readings) => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        for (int i = 0; i < readings; i++) chart.Publish(i * .01);
        await Task.Delay(1000);

        var (captures, frames, paints, cpu) = await chart.MeasureAsync(TimeSpan.FromSeconds(2));
        output.WriteLine($"连接未断开、{readings} 行后没有新数据，2 秒内：取数 {captures} 次，出帧 {frames} 次，ScottPlot 绘制 {paints} 次，进程 CPU {cpu.TotalMilliseconds:F0} ms");
        Assert.Equal((0, 0, 0), (captures, frames, paints));
        if (readings > 0) Assert.Equal((readings - 1) * .01, chart.LastX, 6);
    });

    [Fact]
    public Task StreamingDataIsDrawnAtTheTimerRateAndStopsOnTheLastReading() => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        const int count = 400;
        int frames = chart.Vm.FrameCount;
        var clock = Stopwatch.StartNew();
        // 与正式接收相同，从后台线程发布。
        await Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                chart.Publish(i * .005);
                if (i % 2 == 1) await Task.Delay(1);
            }
        });
        double seconds = clock.Elapsed.TotalSeconds;
        frames = chart.Vm.FrameCount - frames;
        output.WriteLine($"持续来数 {seconds:F2} 秒：出帧 {frames} 次，{frames / seconds:F1} 次/秒（设置 {chart.Vm.RefreshRate} Hz）");
        Assert.True(frames >= seconds * 10, $"{seconds:F2} 秒内只出帧 {frames} 次");
        await WaitUntilAsync(() => Math.Abs(chart.LastX - (count - 1) * .005) < 1e-6, "画面停在最后一条读数");
        Assert.Equal(count, chart.Vm.DataPointCount);
    });

    [Fact]
    public Task HiddenChartRefreshesValuesAtMostFiveTimesPerSecondAndEndsOnTheLastReading() => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        chart.Publish(0);
        await WaitUntilAsync(() => chart.LastX == 0, "首批画出");
        chart.View.Visibility = Visibility.Collapsed;
        await Task.Delay(100);

        // 曲线不画时持续来数：最新值和统计仍跟上，但定时刷新最多每 0.2 秒一次。
        int refreshes = chart.Vm.RefreshCount;
        const int count = 150;
        var clock = Stopwatch.StartNew();
        for (int i = 1; i <= count; i++) { chart.Publish(i * .01); await Task.Delay(5); }
        double seconds = clock.Elapsed.TotalSeconds;
        refreshes = chart.Vm.RefreshCount - refreshes;
        output.WriteLine($"隐藏期间 {seconds:F2} 秒收到 {count} 条：取数 {refreshes} 次（绘图刷新率 {chart.Vm.RefreshRate} Hz）");
        Assert.True(refreshes <= seconds / RealtimeChartViewModel.HiddenRefreshInterval.TotalSeconds + 2, $"{seconds:F2} 秒内取数 {refreshes} 次");
        await WaitUntilAsync(() => chart.Vm.ChannelConfigs[0].LatestValue == $"{ChartWindow.Ch0(count * .01):G8} nT", "最新值停在最后一条");
        await WaitUntilAsync(() => chart.Vm.StatisticsRows[0].Count == count + 1, "统计包含最后一条");
        Assert.Equal(count + 1, chart.Vm.DataPointCount);
    });

    [Fact]
    public Task StatisticsTableCatchesUpWithTheLastReadingAfterDataStops() => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        chart.Publish(0);
        await WaitUntilAsync(() => chart.Vm.StatisticsRows.Count == 2, "首批统计");
        // 统计表最多每 0.5 秒更新一次：紧接着到达的最后一批不能因为之后没有新数据而漏掉。
        chart.Publish(1);
        await WaitUntilAsync(() => chart.LastX == 1, "最后一批画出");
        await WaitUntilAsync(() => chart.Vm.StatisticsRows[0].Count == 2, "统计表包含最后一批");
    });

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.SmallSync)]
    [InlineData(ClockJumps.Back)]
    [InlineData(ClockJumps.Forward)]
    public Task StatisticsTableKeepsItsPaceWhenTheClockIsChanged(int jumpSeconds) => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        var clock = new ManualClock();
        chart.Vm.Time = clock;
        chart.Publish(0);
        await WaitUntilAsync(() => chart.Vm.StatisticsRows.Count == 2, "首批统计");
        clock.Jump(TimeSpan.FromSeconds(jumpSeconds));
        chart.Publish(1);
        await WaitUntilAsync(() => chart.LastX == 1, "第二批画出");
        await Task.Delay(200);
        Assert.Equal(1, chart.Vm.StatisticsRows[0].Count); // 计时还没有到 0.5 秒
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await WaitUntilAsync(() => chart.Vm.StatisticsRows[0].Count == 2, "满 0.5 秒后更新");
    });

    public enum Hiding { 折叠, 最小化, 换页 }

    [Theory]
    [InlineData(Hiding.折叠)]
    [InlineData(Hiding.最小化)]
    [InlineData(Hiding.换页)]
    public Task HiddenChartIsNotDrawnButValuesStayCurrentAndShowingDrawsAtOnce(Hiding hiding) => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        for (int i = 0; i < 10; i++) chart.Publish(i);
        await WaitUntilAsync(() => chart.LastX == 9, "首批画出");

        // 换页：和正式界面一样，采集页卸载，另一页带着一个折叠的回放曲线加载。
        if (hiding == Hiding.折叠) chart.View.Visibility = Visibility.Collapsed;
        else if (hiding == Hiding.最小化) chart.Window.WindowState = WindowState.Minimized;
        else chart.Window.Content = new Border { Visibility = Visibility.Collapsed, Child = new RealtimeChartView { DataContext = chart.Vm } };
        await Task.Delay(100);

        int frames = chart.Vm.FrameCount;
        var paints = chart.Paints;
        for (int i = 10; i < 30; i++) { chart.Publish(i); await Task.Delay(20); }
        chart.Vm.TimeWindowSeconds = 5;
        chart.Vm.ChannelConfigs[1].DisplayOffset = 3;
        await WaitUntilAsync(() => chart.Vm.StatisticsRows[0].Count == 30, "隐藏时统计表继续更新");
        Assert.Equal(30, chart.Vm.DataPointCount);
        Assert.Equal($"{ChartWindow.Ch0(29):G8} nT", chart.Vm.ChannelConfigs[0].LatestValue);
        output.WriteLine($"{hiding}期间收到 20 条读数：出帧 {chart.Vm.FrameCount - frames} 次，ScottPlot 绘制 {chart.Paints - paints} 次");
        Assert.Equal(frames, chart.Vm.FrameCount);
        Assert.Equal(paints, chart.Paints);

        // 停掉定时器：恢复显示的这一次重绘不依赖下一次定时刷新。
        chart.Vm.StopRenderTimer();
        if (hiding == Hiding.折叠) chart.View.Visibility = Visibility.Visible;
        else if (hiding == Hiding.最小化) chart.Window.WindowState = WindowState.Normal;
        else chart.Show(new RealtimeChartView { DataContext = chart.Vm });
        await WaitUntilAsync(() => chart.LastX == 29 && chart.Paints > 0, "恢复显示后立即是最新内容");
        Assert.Equal(24, chart.Plot.Axes.GetLimits().Left, 6);
        Assert.Equal(203 + 29, chart.Lines[1].Data.GetScatterPoints()[^1].Y, 6);
    });

    [Fact]
    public Task ClearingWhileHiddenLeavesNoOldCurveWhenShownAgain() => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        for (int i = 0; i < 10; i++) chart.Publish(i);
        await WaitUntilAsync(() => chart.LastX == 9, "首批画出");
        chart.View.Visibility = Visibility.Collapsed;
        await WpfTestHost.PumpAsync();
        chart.Vm.ClearChartCommand.Execute(null);
        chart.View.Visibility = Visibility.Visible;
        await Task.Delay(100);
        Assert.Empty(chart.Lines);
    });

    public static TheoryData<string, ChartState> Operations()
    {
        var data = new TheoryData<string, ChartState>();
        foreach (var name in new[]
                 {
                     "时间窗口", "滚轮缩放", "Y 轴手动范围", "Y 轴改回自动", "隐藏通道", "显示通道", "显示偏移", "取消归零", "滤波", "滤波窗口",
                     "添加计算通道", "修改公式", "停用计算通道", "删除计算通道", "统计窗口", "点数上限", "选择区间", "清除区间", "十字准线",
                     "移开十字准线", "网格", "颜色", "清空", "切换多图", "多图添加计算通道", "多图通道顺序", "多图统计标注", "窗口大小",
                 })
            foreach (var state in Enum.GetValues<ChartState>())
                data.Add(name, state);
        return data;
    }

    /// <summary>没有新数据时，每项操作都要让画面更新；连接空闲、暂停显示和断开之后都一样。</summary>
    [Theory]
    [MemberData(nameof(Operations))]
    public Task EveryDisplayOperationUpdatesAnIdleChart(string name, ChartState state) => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        var vm = chart.Vm;
        for (int i = 0; i <= 60; i++) chart.Publish(i);
        await WaitUntilAsync(() => chart.LastX == 60, "首批画出");

        ComputedChannelDefinition Sum() => new() { Name = "和", Unit = "nT", Formula = "CH0 + CH1" };
        double Y(int line, int point) => chart.Lines[line].Data.GetScatterPoints()[point].Y;
        int Count<T>() => chart.Plot.GetPlottables().OfType<T>().Count();
        ScottPlot.Plot Multi(int index) => chart.Current.Renderer.MultiPlots[index].Plot;

        Action setup = () => { };
        Action act;
        Func<bool> updated;
        switch (name)
        {
            case "时间窗口": act = () => vm.TimeWindowSeconds = 10; updated = () => chart.Plot.Axes.GetLimits().Left == 50; break;
            case "滚轮缩放": act = () => chart.Wheel(chart.Current.Renderer.SinglePlot, 120); updated = () => chart.Plot.Axes.GetLimits().Left == 36; break;
            case "Y 轴手动范围":
                act = () => { vm.AutoScaleY = false; vm.YMin = 0; vm.YMax = 500; };
                updated = () => chart.Plot.Axes.GetLimits() is { Bottom: 0, Top: 500 }; break;
            case "Y 轴改回自动":
                setup = () => { vm.AutoScaleY = false; vm.YMin = 0; vm.YMax = 5000; };
                act = () => vm.AutoScaleY = true; updated = () => chart.Plot.Axes.GetLimits().Top < 1000; break;
            case "隐藏通道": act = () => vm.ChannelConfigs[1].Visible = false; updated = () => chart.Lines.Length == 1; break;
            case "显示通道":
                setup = () => vm.ChannelConfigs[1].Visible = false;
                act = () => vm.ToggleChannelCommand.Execute(1); updated = () => chart.Lines.Length == 2; break;
            case "显示偏移": act = () => vm.ChannelConfigs[1].DisplayOffset = 1000; updated = () => Y(1, 0) > 1000; break;
            case "取消归零":
                setup = () => vm.ChannelConfigs[1].DisplayOffset = 1000;
                act = () => vm.Offsets.ClearDisplayOffsetsCommand.Execute(null); updated = () => Y(1, 0) < 1000; break;
            case "滤波": act = () => vm.IsFilterEnabled = true; updated = () => Y(0, 15) != ChartWindow.Ch0(45); break;
            case "滤波窗口":
                double before = 0;
                setup = () => { vm.IsFilterEnabled = true; before = Y(0, 15); };
                act = () => vm.FilterWindowSize = 9; updated = () => Y(0, 15) != before; break;
            case "添加计算通道": act = () => vm.ComputedChannels.Add(Sum()); updated = () => chart.Lines.Length == 3; break;
            case "修改公式":
                setup = () => vm.ComputedChannels.Add(Sum());
                act = () => vm.ComputedChannels[0].Formula = "CH0 * 0"; updated = () => chart.Lines.Length == 3 && Y(2, 0) == 0; break;
            case "停用计算通道":
                setup = () => vm.ComputedChannels.Add(Sum());
                act = () => vm.ComputedChannels[0].Enabled = false; updated = () => chart.Lines.Length == 2; break;
            case "删除计算通道":
                setup = () => vm.ComputedChannels.Add(Sum());
                act = () => vm.RemoveComputedChannelCommand.Execute(vm.ComputedChannels[0]); updated = () => chart.Lines.Length == 2; break;
            case "统计窗口": act = () => { vm.StatisticsConfig.WindowSeconds = 20; vm.StatisticsConfig.WindowSeconds = 5; }; updated = () => vm.StatisticsRows[0].Count == 6; break;
            case "点数上限": act = () => vm.DownsampleTargetCount = 5; updated = () => chart.Lines[0].Data.GetScatterPoints().Count <= 6; break;
            case "选择区间":
                act = () => { vm.BeginPlotSelection(40); vm.UpdatePlotSelection(50); vm.EndPlotSelection(50); };
                updated = () => Count<VerticalSpan>() == 1; break;
            case "清除区间":
                setup = () => { vm.BeginPlotSelection(40); vm.EndPlotSelection(50); };
                act = () => vm.Interval.ClearIntervalSelectionCommand.Execute(null); updated = () => Count<VerticalSpan>() == 0; break;
            case "十字准线": act = () => vm.SetHoverTime(45); updated = () => Count<VerticalLine>() == 1 && Count<Annotation>() == 1; break;
            case "移开十字准线": setup = () => vm.SetHoverTime(45); act = () => vm.SetHoverTime(null); updated = () => Count<VerticalLine>() == 0; break;
            case "网格": act = () => vm.ShowGrid = false; updated = () => !chart.Plot.Grid.IsVisible; break;
            case "颜色": act = () => vm.ChannelConfigs[0].ColorHex = "#FF010203"; updated = () => chart.Lines[0].Color.R == 1; break;
            case "清空": act = () => vm.ClearChartCommand.Execute(null); updated = () => chart.Lines.Length == 0; break;
            case "切换多图":
                act = () => vm.IsMultiPlotMode = true;
                updated = () => chart.Current.Renderer.MultiPlots.Count == 2 && Multi(1).GetPlottables().OfType<Scatter>().Any(); break;
            case "多图添加计算通道":
                setup = () => vm.IsMultiPlotMode = true;
                act = () => vm.ComputedChannels.Add(Sum());
                updated = () => chart.Current.Renderer.MultiPlots.Count == 3 && Multi(2).GetPlottables().OfType<Scatter>().Any(); break;
            case "多图通道顺序":
                setup = () => vm.IsMultiPlotMode = true;
                act = () => vm.ReorderChannels(1, 0); updated = () => Multi(0).Axes.Left.Label.Text.StartsWith("CH1"); break;
            case "多图统计标注":
                setup = () => vm.IsMultiPlotMode = true;
                act = () => vm.StatisticsConfig.ShowOnChart = true; updated = () => Multi(0).GetPlottables().OfType<Annotation>().Any(); break;
            case "窗口大小":
                float width = 0;
                setup = () => width = chart.Plot.RenderManager.LastRender.FigureRect.Width;
                act = () => chart.Window.Width = 1100; updated = () => chart.Plot.RenderManager.LastRender.FigureRect.Width > width; break;
            default: throw new ArgumentOutOfRangeException(nameof(name));
        }

        setup();
        await Task.Delay(name == "统计窗口" ? 700 : 100); // 等画面停稳；统计表最多 0.5 秒更新一次
        if (state == ChartState.暂停) vm.IsPaused = true;
        if (state == ChartState.已断开) chart.Bus.PublishAcquisitionStopped();
        await Task.Delay(100);
        Assert.False(updated(), "操作之前就满足条件，测不出是否更新");

        int paints = chart.Paints;
        act();
        await WaitUntilAsync(updated, $"{state}时“{name}”后画面更新");
        if (name.Contains("多图")) await WaitUntilAsync(() => chart.Current.Renderer.MultiPlots.All(p => p.Plot.RenderManager.RenderCount > 0), "各张图都已绘制");
        else if (name != "统计窗口") await WaitUntilAsync(() => chart.Paints != paints, $"{state}时“{name}”后重新绘制");
    });

    [Fact]
    public Task PausedPictureStaysFrozenAndResumeShowsTheLatestReading() => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        for (int i = 0; i < 10; i++) chart.Publish(i);
        await WaitUntilAsync(() => chart.LastX == 9, "首批画出");
        chart.Vm.IsPaused = true;
        for (int i = 10; i < 20; i++) chart.Publish(i);
        await Task.Delay(150);
        Assert.Equal(9, chart.LastX);
        chart.Vm.IsPaused = false;
        await WaitUntilAsync(() => chart.LastX == 19, "继续后显示最新");
    });

    [Fact]
    public Task NewSourceReplacesTheIdleCurveIncludingItsChannelLayout() => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        for (int i = 0; i < 10; i++) chart.Publish(i);
        await WaitUntilAsync(() => chart.LastX == 9, "首批画出");
        await Task.Delay(200);

        // 不停止定时器直接换源，读数紧跟着到达（与回放定位相同）。
        chart.Bus.PublishAcquisitionStarted(ChartWindow.Configuration("新源"));
        chart.Publish(100);
        await WaitUntilAsync(() => chart.Lines.Length == 2 && chart.LastX == 0 && chart.Lines[0].LegendText.StartsWith("新源0"), "换源后显示新数据");
        chart.Publish(103);
        await WaitUntilAsync(() => chart.LastX == 3, "换源后继续更新");
    });

    [Theory]
    [InlineData(0, true)]   // “全部”：滚轮不改变时间窗口
    [InlineData(30, true)]
    [InlineData(30, false)] // 右键拖动缩放后松开
    public Task BuiltInPlotZoomIsStillCorrectedWhenThereIsNoNewData(double window, bool wheel) => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        chart.Vm.TimeWindowSeconds = window;
        for (int i = 0; i <= 60; i++) chart.Publish(i);
        await WaitUntilAsync(() => chart.LastX == 60, "首批画出");
        await Task.Delay(200);
        var limits = chart.Plot.Axes.GetLimits();

        // ScottPlot 先按自带的缩放改坐标轴（屏幕外没有真实鼠标位置，直接交给它的输入处理器），曲线范围仍由时间窗口决定。
        var control = chart.Current.Renderer.SinglePlot;
        var data = chart.Plot.RenderManager.LastRender.DataRect;
        control.UserInputProcessor.Process(new ScottPlot.Interactivity.UserActions.MouseWheelUp(data.Center));
        Assert.NotEqual(limits.Left, chart.Plot.Axes.GetLimits().Left);
        if (wheel) chart.Wheel(control, 120);
        else control.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right) { RoutedEvent = UIElement.MouseUpEvent });
        double left = window > 0 ? 60 - chart.Vm.TimeWindowSeconds : limits.Left;
        await WaitUntilAsync(() => Math.Abs(chart.Plot.Axes.GetLimits().Left - left) < 1e-6
            && Math.Abs(chart.Plot.Axes.GetLimits().Right - 60) < 1e-6, "滚轮后仍显示时间窗口的范围");
    });

    /// <summary>换源后首帧前，多图里不能还画着上一次的曲线、统计标注和十字准线；停止采集后保留最后的画面。</summary>
    [Fact]
    public Task MultiPlotsAreClearedWhenANewSourceStartsButKeptAfterStopping() => WpfTestHost.RunAsync(async () =>
    {
        using var chart = await ChartWindow.OpenAsync();
        chart.Vm.IsMultiPlotMode = true;
        for (int i = 0; i < 50; i++) chart.Publish(i * .1);
        ScottPlot.Plot[] Plots() => chart.View.Renderer.MultiPlots.Select(p => p.Plot).ToArray();
        await WaitUntilAsync(() => Plots() is { Length: 2 } plots && plots.All(p => p.GetPlottables().OfType<Scatter>().Any()), "两张图都有曲线");
        chart.Vm.SetHoverTime(2);
        await WaitUntilAsync(() => Plots().All(p => p.GetPlottables().OfType<VerticalLine>().Any()), "两张图都有十字准线");
        var before = Plots();

        chart.Bus.PublishAcquisitionStopped();
        await WpfTestHost.PumpAsync();
        Assert.All(Plots(), p => Assert.NotEmpty(p.GetPlottables().OfType<Scatter>()));

        chart.Bus.PublishAcquisitionStarted(ChartWindow.Configuration());
        await WpfTestHost.PumpAsync();
        await Task.Delay(200); // 刷新定时器照常运行，没有读数
        Assert.Equal(before, Plots()); // 布局没变，仍是原来的控件
        Assert.All(Plots(), p => Assert.Empty(p.GetPlottables()));

        chart.Publish(0);
        await WaitUntilAsync(() => Plots().All(p => p.GetPlottables().OfType<Scatter>().Any()), "新数据画出");
        Assert.All(Plots(), p => Assert.Empty(p.GetPlottables().OfType<VerticalLine>())); // 鼠标没有再移动
    });

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), "等待超时：" + what);
            await Task.Delay(10);
        }
    }

    /// <summary>屏幕外窗口中的曲线视图，已开始两通道采集，刷新定时器照常运行。</summary>
    private sealed class ChartWindow : IDisposable
    {
        public DataBus Bus { get; }
        public RealtimeChartViewModel Vm { get; }
        public RealtimeChartView View { get; }
        public RealtimeChartView Current { get; private set; }
        public Window Window { get; }

        public ScottPlot.Plot Plot => Current.Renderer.SinglePlot.Plot;
        public Scatter[] Lines => Plot.GetPlottables().OfType<Scatter>().ToArray();
        public double LastX => Lines is { Length: > 0 } lines ? lines[0].Data.GetScatterPoints()[^1].X : double.NaN;
        public int Paints => Current.Renderer.MultiPlots.Append(Current.Renderer.SinglePlot).Sum(p => p.Plot.RenderManager.RenderCount);

        public static double Ch0(double seconds) => 100 + seconds * 10 % 7;

        public static SensorConfig Configuration(string prefix = "CH") => new()
        {
            Type = SensorType.Generic, ChannelCountOverride = 2,
            ChannelNamesOverride = [prefix + "0", prefix + "1"], ChannelUnitsOverride = ["nT", "nT"],
        };

        public static async Task<ChartWindow> OpenAsync()
        {
            var bus = new DataBus();
            var vm = new RealtimeChartViewModel(bus);
            var view = new RealtimeChartView { DataContext = vm };
            var chart = new ChartWindow(bus, vm, view);
            chart.Window.Show();
            await WpfTestHost.PumpAsync();
            bus.PublishAcquisitionStarted(Configuration());
            await WpfTestHost.PumpAsync();
            return chart;
        }

        private ChartWindow(DataBus bus, RealtimeChartViewModel vm, RealtimeChartView view)
        {
            Bus = bus; Vm = vm; View = Current = view;
            Window = new Window
            {
                Content = view, Width = 900, Height = 600, Left = -10000, Top = -10000,
                ShowActivated = false, ShowInTaskbar = false,
            };
        }

        public void Show(RealtimeChartView view) { Current = view; Window.Content = view; }

        public void Publish(double seconds) => Bus.PublishProcessedReading(new MagnetometerReading
        {
            Timestamp = Start.AddSeconds(seconds), ChannelValues = [Ch0(seconds), 200 + seconds],
        });

        public void Wheel(UIElement target, int delta) => target.RaiseEvent(
            new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent });

        public async Task<(int Captures, int Frames, int Paints, TimeSpan Cpu)> MeasureAsync(TimeSpan duration)
        {
            using var process = Process.GetCurrentProcess();
            var (captures, frames, paints, cpu) = (Vm.RefreshCount, Vm.FrameCount, Paints, process.TotalProcessorTime);
            await Task.Delay(duration);
            process.Refresh();
            return (Vm.RefreshCount - captures, Vm.FrameCount - frames, Paints - paints, process.TotalProcessorTime - cpu);
        }

        public void Dispose()
        {
            Window.Close();
            Bus.PublishAcquisitionStopped();
            Vm.Dispose();
        }
    }
}
