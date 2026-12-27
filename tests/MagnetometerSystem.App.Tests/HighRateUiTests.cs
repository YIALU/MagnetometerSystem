using MagnetometerSystem.Core.Acquisition;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Update;
using Xunit.Abstractions;

namespace MagnetometerSystem.App.Tests;

/// <summary>
/// 高速来数时界面线程上的工作量：收发日志、原始报文和统计表每次刷新只通知一次、只滚动一次，
/// 不可见时不滚动；用次数断言，不依赖机器快慢。
/// </summary>
public class HighRateUiTests(ITestOutputHelper output)
{
    private static readonly MethodInfo Enqueue = typeof(DeviceCommandViewModel).GetMethod("EnqueueEntry", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo Flush = typeof(DeviceCommandViewModel).GetMethod("FlushLogBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>和正式程序一样：先建窗口和工作台，再设置 DataContext（工作台先于列表的绑定订阅集合）。</summary>
    private sealed class Workspace : IAsyncDisposable
    {
        public required DataBus Bus { get; init; }
        public required MainViewModel Main { get; init; }
        public required RealtimeChartViewModel Chart { get; init; }
        public required AcquisitionWorkspaceView View { get; init; }
        public required Window Window { get; init; }
        public required string DbPath { get; init; }
        public required OrthogonalityCalibrationViewModel Ortho { get; init; }
        public required HistoryPlaybackViewModel History { get; init; }
        public readonly List<Exception> UiErrors = new();
        private DispatcherUnhandledExceptionEventHandler? _handler;
        private int _next;

        public static async Task<Workspace> OpenAsync()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"high-rate-ui-{Guid.NewGuid():N}.db");
            var db = new DatabaseInitializer(dbPath); await db.InitializeAsync();
            var bus = new DataBus(); var storage = new SqliteStorageService(db, bus);
            var repo = new SqliteCalibrationRepository(db); var corrector = new OrthogonalityCorrector();
            var config = new AppConfigService(db);
            var chart = new RealtimeChartViewModel(bus);
            var engine = new AcquisitionEngine(bus, storage);
            var connection = new ConnectionViewModel(new ConnectionFactory(), engine, repo);
            var sessions = new SessionListViewModel(storage, new CsvExporter(storage), engine, corrector, repo);
            var history = new HistoryPlaybackViewModel(storage, bus, corrector, repo);
            var ortho = new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(), repo, bus, storage);
            var settings = new SettingsViewModel(config, new UpdateCoordinator(new GiteeUpdateService(new UpdateOptions { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Portable }), new MagnetometerSystem.Infrastructure.Services.UserPreferencesService(db)));
            var main = new MainViewModel(connection, chart, sessions, history, ortho, new SensorCalibrationViewModel(repo), settings, new DeviceCommandViewModel(bus, config), bus);
            var view = new AcquisitionWorkspaceView();
            var window = new Window
            {
                Content = view, Width = 1280, Height = 860,
                Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
            };
            window.DataContext = main;
            var ws = new Workspace { Bus = bus, Main = main, Chart = chart, View = view, Window = window, DbPath = dbPath, Ortho = ortho, History = history };
            ws._handler = (_, e) => { ws.UiErrors.Add(e.Exception); e.Handled = true; };
            window.Dispatcher.UnhandledException += ws._handler;
            window.Show();
            window.UpdateLayout(); await WpfTestHost.PumpAsync();
            return ws;
        }

        public DeviceCommandViewModel Log => Main.DeviceCommandVM;

        /// <summary>入队 n 条接收记录（与后台接收线程走同一入口），不刷新。</summary>
        public void Receive(int n)
        {
            for (int i = 0; i < n; i++, _next++)
                Enqueue.Invoke(Log, [new TrafficEntry(new DateTime(2026, 1, 1).AddMilliseconds(_next), TrafficKind.Rx, 7, $"#{_next}", "", "", null)]);
        }

        public void FlushLog() => Flush.Invoke(Log, null);

        public async Task SettleAsync()
        {
            Window.UpdateLayout();
            await WpfTestHost.PumpAsync();
            Window.UpdateLayout();
            await WpfTestHost.PumpAsync();
        }

        public ListBox TrafficList => (ListBox)View.FindName("TrafficLog");
        public ListBox RawList => (ListBox)View.FindName("RawList");
        public ListBox RecordList => (ListBox)View.FindName("RecordList");

        public async ValueTask DisposeAsync()
        {
            Window.Dispatcher.UnhandledException -= _handler;
            Window.DataContext = null;
            Window.Close();
            Ortho.Cleanup();
            History.Dispose();
            await WpfTestHost.PumpAsync();
            Chart.Dispose();
        }
    }

    private static ScrollViewer ScrollViewerOf(DependencyObject list)
    {
        var queue = new Queue<DependencyObject>([list]);
        while (queue.Count > 0)
        {
            var d = queue.Dequeue();
            if (d is ScrollViewer sv) return sv;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) queue.Enqueue(VisualTreeHelper.GetChild(d, i));
        }
        throw new InvalidOperationException("没有 ScrollViewer");
    }

    /// <summary>列表视口里完整可见的项，按显示顺序。</summary>
    private static List<object> VisibleItems(ListBox list)
    {
        var viewer = ScrollViewerOf(list);
        var result = new List<object>();
        foreach (var item in list.Items)
        {
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement c || !c.IsVisible) continue;
            var top = c.TransformToAncestor(viewer).Transform(new Point(0, 0)).Y;
            if (top >= -0.5 && top + c.ActualHeight <= viewer.ActualHeight + 0.5)
                result.Add(item);
        }
        return result;
    }

    private static bool LastItemIsVisible(ListBox list)
    {
        if (list.Items.Count == 0) return true;
        var viewer = ScrollViewerOf(list);
        if (list.ItemContainerGenerator.ContainerFromItem(list.Items[^1]) is not FrameworkElement c || !c.IsVisible) return false;
        var bottom = c.TransformToAncestor(viewer).Transform(new Point(0, c.ActualHeight)).Y;
        return bottom <= viewer.ActualHeight + 0.5;
    }

    [Fact]
    public Task TrafficLogFlushNotifiesOnceScrollsOnceAndShowsTheNewestEntry() => WpfTestHost.RunAsync(async () =>
    {
        await using var ws = await Workspace.OpenAsync();
        var notifications = new List<NotifyCollectionChangedAction>();
        ws.Log.TrafficEntries.CollectionChanged += (_, e) => notifications.Add(e.Action);
        int scrolls = ws.View.TrafficScrollCount;

        // 100 Hz 设备一次刷新约 10 个接收块；连续几次刷新，最后一次把列表挤满到 500 条以上。
        foreach (var n in new[] { 10, 12, 9, 600, 11 })
        {
            notifications.Clear();
            ws.Receive(n);
            ws.FlushLog();
            await ws.SettleAsync();
            output.WriteLine($"刷新 {n} 条：集合通知 {notifications.Count} 次，滚动 {ws.View.TrafficScrollCount - scrolls} 次");
            Assert.Single(notifications);
            Assert.Equal(1, ws.View.TrafficScrollCount - scrolls);
            scrolls = ws.View.TrafficScrollCount;
            Assert.Equal(ws.Log.TrafficEntries.Count, ws.TrafficList.Items.Count);
            Assert.True(LastItemIsVisible(ws.TrafficList), "刷新后应显示最新一条");
        }
        Assert.Equal(500, ws.Log.TrafficEntries.Count);
        Assert.Equal("#641", ws.Log.TrafficEntries[^1].Content);
        Assert.Equal("#142", ws.Log.TrafficEntries[0].Content);
        Assert.Equal(100, ws.Log.DroppedTrafficEntries); // 一次入队 600 条时缓冲只留最新 500 条
        Assert.Empty(ws.UiErrors);
    });

    /// <summary>
    /// 暂停滚动是为了细看某几行：暂停期间显示的列表完全不变（行控件也不换，悬停提示出得来），
    /// 100 Hz 时 500 条上限约 8 秒就会整体换一遍，以前正在看的行随之消失。新记录照常进入后台的最近 500 条，
    /// 界面显示暂停期间新收到的条数；取消暂停后一次刷新到最新 500 条并跟到底部。
    /// </summary>
    [Theory]
    [InlineData(300)] // 暂停时列表未满
    [InlineData(500)] // 暂停时列表已满
    public Task PausedTrafficLogStaysFrozenUntilResumed(int initial) => WpfTestHost.RunAsync(async () =>
    {
        await using var ws = await Workspace.OpenAsync();
        ws.Receive(initial); ws.FlushLog(); await ws.SettleAsync();
        ws.Log.PauseAutoScroll = true;
        var viewer = ScrollViewerOf(ws.TrafficList);
        viewer.ScrollToVerticalOffset(viewer.ExtentHeight / 2);
        await ws.SettleAsync();
        var shown = ws.Log.TrafficEntries.ToList();
        var before = VisibleItems(ws.TrafficList);
        Assert.NotEmpty(before);
        var containers = before.Select(i => ws.TrafficList.ItemContainerGenerator.ContainerFromItem(i)).ToList();
        int scrolls = ws.View.TrafficScrollCount;
        int notifications = 0;
        ws.Log.TrafficEntries.CollectionChanged += (_, _) => notifications++;

        // 10 次刷新共 600 条：超过 500 条上限，以前会把暂停时看到的行全部换掉。
        for (int k = 0; k < 10; k++) { ws.Receive(60); ws.FlushLog(); await ws.SettleAsync(); }

        var after = VisibleItems(ws.TrafficList);
        var reused = before.Select((item, i) => ReferenceEquals(ws.TrafficList.ItemContainerGenerator.ContainerFromItem(item), containers[i])).Count(same => same);
        output.WriteLine($"初始 {initial} 条，暂停期间收到 600 条：显示列表通知 {notifications} 次，可见 {before.Count} 行中 {reused} 行保持原控件，暂停期间新收到 {ws.Log.PausedNewEntryCount}");
        Assert.Equal(0, notifications);
        Assert.Equal(shown, ws.Log.TrafficEntries);
        Assert.Equal(before, after);
        Assert.Equal(before.Count, reused);
        Assert.Equal(scrolls, ws.View.TrafficScrollCount);
        Assert.Equal(600, ws.Log.PausedNewEntryCount);

        // 取消暂停：一次刷新到最新 500 条并跟到底部，计数归零。
        ws.Log.PauseAutoScroll = false;
        await ws.SettleAsync();
        int total = initial + 600;
        Assert.Equal(1, notifications);
        Assert.Equal(1, ws.View.TrafficScrollCount - scrolls);
        Assert.Equal(Enumerable.Range(total - 500, 500).Select(i => $"#{i}"), ws.Log.TrafficEntries.Select(e => e.Content));
        Assert.True(LastItemIsVisible(ws.TrafficList));
        Assert.Equal(0, ws.Log.PausedNewEntryCount);
        Assert.Empty(ws.UiErrors);
    });

    /// <summary>暂停时“复制”复制屏幕上看到的内容；“清空”把显示和后台记录都清空，取消暂停后不会再冒出旧记录。</summary>
    [Fact]
    public Task PausedTrafficLogCopiesWhatIsShownAndClearEmptiesBoth() => WpfTestHost.RunAsync(async () =>
    {
        await using var ws = await Workspace.OpenAsync();
        ws.Receive(20); ws.FlushLog(); await ws.SettleAsync();
        ws.Log.PauseAutoScroll = true;
        ws.Receive(30); ws.FlushLog(); await ws.SettleAsync();

        var copied = ws.Log.TrafficCopyText().Split(Environment.NewLine);
        Assert.Equal(20, copied.Length);
        Assert.Equal(ws.Log.TrafficEntries.Select(e => e.ToString()), copied);

        ws.Log.ClearLogCommand.Execute(null);
        Assert.Empty(ws.Log.TrafficEntries);
        Assert.Equal(0, ws.Log.PausedNewEntryCount);
        ws.Receive(5); ws.FlushLog(); await ws.SettleAsync();
        Assert.Empty(ws.Log.TrafficEntries);
        Assert.Equal(5, ws.Log.PausedNewEntryCount);

        ws.Log.PauseAutoScroll = false;
        await ws.SettleAsync();
        Assert.Equal(Enumerable.Range(50, 5).Select(i => $"#{i}"), ws.Log.TrafficEntries.Select(e => e.Content));
        Assert.Equal(ws.Log.TrafficEntries.Select(e => e.ToString()), ws.Log.TrafficCopyText().Split(Environment.NewLine));
        Assert.Empty(ws.UiErrors);
    });

    /// <summary>采集页和命令页共用同一份日志状态：暂停时两处都不变，并显示同一个计数；取消暂停后两处都到最新。</summary>
    [Fact]
    public Task CommandPageShowsTheSamePausedTrafficLog() => WpfTestHost.RunAsync(async () =>
    {
        await using var ws = await Workspace.OpenAsync();
        var page = new DeviceCommandView();
        var window = new Window { Content = page, Width = 1280, Height = 860, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false, DataContext = ws.Log };
        window.Show();
        try
        {
            var list = (ListBox)page.FindName("TrafficList");
            ws.Receive(500); ws.FlushLog(); await ws.SettleAsync(); window.UpdateLayout(); await WpfTestHost.PumpAsync();
            ws.Log.PauseAutoScroll = true;
            var shown = list.Items.Cast<TrafficEntry>().ToList();
            int scrolls = page.TrafficScrollCount;
            for (int k = 0; k < 10; k++) { ws.Receive(60); ws.FlushLog(); await ws.SettleAsync(); }
            window.UpdateLayout(); await WpfTestHost.PumpAsync();
            Assert.Equal(shown, list.Items.Cast<TrafficEntry>());
            Assert.Equal(shown, ws.TrafficList.Items.Cast<TrafficEntry>());
            Assert.Equal(scrolls, page.TrafficScrollCount);
            var hint = FindText(page, "暂停期间新收到 600 条");
            Assert.True(hint is { IsVisible: true }, "命令页显示暂停期间新收到的条数");
            Assert.True(FindText(ws.View, "暂停期间新收到 600 条") is { IsVisible: true }, "采集页显示同样的条数");

            ws.Log.PauseAutoScroll = false;
            await ws.SettleAsync(); window.UpdateLayout(); await WpfTestHost.PumpAsync(); window.UpdateLayout(); await WpfTestHost.PumpAsync();
            Assert.Equal("#1099", list.Items.Cast<TrafficEntry>().Last().Content);
            Assert.True(LastItemIsVisible(list));
            Assert.True(LastItemIsVisible(ws.TrafficList));
            Assert.False(FindText(page, "暂停期间新收到 600 条") is { IsVisible: true });
            Assert.Empty(ws.UiErrors);
        }
        finally { window.Close(); }
    });

    private static TextBlock? FindText(DependencyObject root, string text)
    {
        var queue = new Queue<DependencyObject>([root]);
        while (queue.Count > 0)
        {
            var d = queue.Dequeue();
            if (d is TextBlock tb && tb.Text == text) return tb;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) queue.Enqueue(VisualTreeHelper.GetChild(d, i));
        }
        return null;
    }

    public enum Hiding { 其他页签, 收起停靠区, 最小化 }

    [Theory]
    [InlineData(Hiding.其他页签)]
    [InlineData(Hiding.收起停靠区)]
    [InlineData(Hiding.最小化)]
    public Task HiddenTrafficLogDoesNotScrollAndCatchesUpWhenShown(Hiding hiding) => WpfTestHost.RunAsync(async () =>
    {
        await using var ws = await Workspace.OpenAsync();
        ws.Receive(20); ws.FlushLog(); await ws.SettleAsync();

        if (hiding == Hiding.其他页签) ws.Main.WorkspaceLayout.DockTab = WorkspaceLayoutViewModel.DockEvents;
        else if (hiding == Hiding.收起停靠区) ws.Main.WorkspaceLayout.DockOpen = false;
        else ws.Window.WindowState = WindowState.Minimized;
        await ws.SettleAsync();
        int scrolls = ws.View.TrafficScrollCount;
        int notifications = 0;
        ws.Log.TrafficEntries.CollectionChanged += (_, _) => notifications++;

        // 看不见日志时，被隐藏的列表既不重建也不滚动；记录照常并入，计数照常更新。
        for (int k = 0; k < 5; k++) { ws.Receive(10); ws.FlushLog(); await ws.SettleAsync(); }
        output.WriteLine($"{hiding}期间 5 次刷新：集合通知 {notifications} 次，滚动 {ws.View.TrafficScrollCount - scrolls} 次");
        Assert.Equal(0, notifications);
        Assert.Equal(scrolls, ws.View.TrafficScrollCount);
        Assert.Equal(0, ws.Log.DroppedTrafficEntries);

        if (hiding == Hiding.其他页签) ws.Main.WorkspaceLayout.DockTab = WorkspaceLayoutViewModel.DockTraffic;
        else if (hiding == Hiding.收起停靠区) ws.Main.WorkspaceLayout.DockOpen = true;
        else ws.Window.WindowState = WindowState.Normal;
        await ws.SettleAsync();
        Assert.Equal(1, notifications);
        Assert.Equal(1, ws.View.TrafficScrollCount - scrolls);
        Assert.Equal(70, ws.Log.TrafficEntries.Count);
        Assert.Equal(Enumerable.Range(0, 70).Select(i => $"#{i}"), ws.Log.TrafficEntries.Select(e => e.Content));
        Assert.True(LastItemIsVisible(ws.TrafficList), "重新可见后补到最新一条");
        Assert.Empty(ws.UiErrors);
    });

    [Fact]
    public Task RawBlocksAndParseRecordsScrollOncePerBatch() => WpfTestHost.RunAsync(async () =>
    {
        await using var ws = await Workspace.OpenAsync();
        var connection = ws.Main.ConnectionVM;
        ws.Main.WorkspaceLayout.ShowDock(WorkspaceLayoutViewModel.DockRawFrames);
        connection.ShowRawBlocks = true;
        await ws.SettleAsync();

        int scrolls = ws.View.RawScrollCount;
        // 一次界面刷新里追加多块并挤掉最旧的（与 FlushReceiveStatus 相同的增删）。
        for (int k = 0; k < 3; k++)
        {
            for (int i = 0; i < 8; i++) connection.RawDataLines.Add($"1.0,2.0,3.0 #{k}-{i}");
            await ws.SettleAsync();
            Assert.Equal(1, ws.View.RawScrollCount - scrolls);
            scrolls = ws.View.RawScrollCount;
            Assert.True(LastItemIsVisible(ws.RawList));
        }

        connection.ShowRawBlocks = false;
        await ws.SettleAsync();
        scrolls = ws.View.RecordScrollCount;
        var record = new ParseRecord(ParseOutcome.Accepted, DateTime.Now, DateTime.Now, 1, 20, "ok", "1,2,3");
        connection.ParseRecords.Add(new ParseRecordRow(record));
        for (int i = 0; i < 8; i++) connection.ParseRecords[^1] = connection.ParseRecords[^1].Merge(record);
        await ws.SettleAsync();
        Assert.Equal(1, ws.View.RecordScrollCount - scrolls);
        Assert.True(LastItemIsVisible(ws.RecordList));
        Assert.Empty(ws.UiErrors);
    });

    [Fact]
    public Task ReceiveStatusIsRefreshedAtMostTenTimesPerSecondAndEndsOnTheLastFrame() => WpfTestHost.RunAsync(async () =>
    {
        await using var ws = await Workspace.OpenAsync();
        var connection = ws.Main.ConnectionVM;
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start();
        try
        {
            connection.SelectedConnectionType = ConnectionType.Tcp;
            connection.IpAddress = "127.0.0.1";
            connection.Port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync();
            await connection.ConnectCommand.ExecuteAsync(null);
            Assert.True(connection.IsConnected, connection.LastError);
            using var peer = await accept.WaitAsync(TimeSpan.FromSeconds(3));
            int flushes = connection.ReceiveStatusFlushCount;

            // 100 Hz 三通道 ASCII，每帧单独写出：每块到达都会请求一次界面刷新。
            const int frames = 120;
            var clock = Stopwatch.StartNew();
            await Task.Run(async () =>
            {
                for (int i = 0; i < frames; i++)
                {
                    var line = System.Text.Encoding.ASCII.GetBytes($"{28000 + i}.5,-2500.25,{42000 + i}\r\n");
                    await peer.GetStream().WriteAsync(line);
                    await Task.Delay(10);
                }
            });
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var lastLine = $"{28000 + frames - 1}.5,-2500.25,{42000 + frames - 1}\r\n";
            while ((connection.ParsedReadingCount < frames || !string.Concat(connection.RawDataLines).EndsWith(lastLine))
                   && DateTime.UtcNow < deadline) await Task.Delay(20);
            double seconds = clock.Elapsed.TotalSeconds;
            flushes = connection.ReceiveStatusFlushCount - flushes;
            output.WriteLine($"{seconds:F2} 秒收到 {frames} 帧：接收状态刷新 {flushes} 次");
            Assert.Equal(frames, connection.ParsedReadingCount);
            Assert.True(flushes <= seconds * 10 + 2, $"{seconds:F2} 秒内刷新 {flushes} 次");
            Assert.EndsWith($"{28000 + frames - 1}.5,-2500.25,{42000 + frames - 1}\r\n", string.Concat(connection.RawDataLines));
            await connection.StopAcquisitionAsync();
            await ws.SettleAsync();
            Assert.Equal(frames, connection.ParsedReadingCount);
            Assert.Equal(0, connection.ParseErrorCount);
        }
        finally { listener.Stop(); }
    });

    private static SensorConfig ThreeAxis() => new()
    {
        Type = SensorType.Generic, SampleRate = 100, ChannelCountOverride = 3,
        ChannelNamesOverride = ["X", "Y", "Z"], ChannelUnitsOverride = ["nT", "nT", "nT"],
    };

    private static void Publish(DataBus bus, DateTime start, int i) => bus.PublishProcessedReading(new MagnetometerReading
    {
        Timestamp = start.AddMilliseconds(i * 10), SensorType = SensorType.Generic,
        ChannelValues = [28000 + i, -2500 - i, 42000 + i % 7],
    });

    [Fact]
    public Task StatisticsRowsUpdateInPlaceWithoutRebuildingRowsOrBindingErrors() => WpfTestHost.RunAsync(async () =>
    {
        var errors = new StringWriter(); var trace = new TextWriterTraceListener(errors);
        PresentationTraceSources.DataBindingSource.Listeners.Add(trace);
        try
        {
            await using var ws = await Workspace.OpenAsync();
            ws.Main.WorkspaceLayout.SideTab = WorkspaceLayoutViewModel.SideStatistics;
            ws.Bus.PublishAcquisitionStarted(ThreeAxis());
            await ws.SettleAsync();
            var start = DateTime.Now;
            int n = 0;
            async Task PublishAndWaitForStatistics(int count)
            {
                for (int i = 0; i < count; i++) Publish(ws.Bus, start, n++);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while ((ws.Chart.StatisticsRows.Count != 3 || ws.Chart.StatisticsRows[0].Count != n) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(30);
                    ws.Window.UpdateLayout();
                }
                Assert.Equal(n, ws.Chart.StatisticsRows[0].Count);
                await ws.SettleAsync();
            }

            await PublishAndWaitForStatistics(5);
            var table = FindStatisticsTable(ws.View);
            var rows = ws.Chart.StatisticsRows;
            var firstRows = rows.ToArray();
            var containers = firstRows.Select(r => table.ItemContainerGenerator.ContainerFromItem(r)).ToArray();
            Assert.All(containers, Assert.NotNull);

            // 统计表每 0.5 秒更新：几次更新之后仍是同一组行和行控件，只是数值变了。
            for (int k = 0; k < 3; k++) await PublishAndWaitForStatistics(20);
            Assert.Same(rows, ws.Chart.StatisticsRows);
            Assert.Equal(firstRows, ws.Chart.StatisticsRows.ToArray());
            Assert.Equal(containers, ws.Chart.StatisticsRows.Select(r => table.ItemContainerGenerator.ContainerFromItem(r)).ToArray());
            Assert.Equal(28000 + (n - 1), ws.Chart.StatisticsRows[0].Stats.Max);
            Assert.Equal(-2500 - (n - 1), ws.Chart.StatisticsRows[1].Stats.Min);

            // 取消“均值”：各行的均值格隐藏。
            ws.Chart.StatisticsConfig.ShowMean = false;
            await ws.SettleAsync();
            Assert.DoesNotContain(TextsIn(table), t => t == "均值");
            ws.Chart.StatisticsConfig.ShowMean = true;
            await ws.SettleAsync();
            Assert.Contains(TextsIn(table), t => t == "均值");

            // 清空后重新来数，行重新出现；整个过程没有绑定错误。
            ws.Chart.ClearChartCommand.Execute(null);
            await ws.SettleAsync();
            Assert.Empty(ws.Chart.StatisticsRows);
            n = 0; start = DateTime.Now.AddSeconds(1);
            await PublishAndWaitForStatistics(4);
            ws.Bus.PublishAcquisitionStopped(); await ws.SettleAsync();
            Assert.DoesNotContain("System.Windows.Data Error", errors.ToString());
            Assert.Empty(ws.UiErrors);
        }
        finally { PresentationTraceSources.DataBindingSource.Listeners.Remove(trace); }
    });

    private static ItemsControl FindStatisticsTable(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>([root]);
        while (queue.Count > 0)
        {
            var d = queue.Dequeue();
            if (d is ItemsControl { IsVisible: true } ic && ic is not ListBox && ic.ItemsSource is IEnumerable<LiveStatisticsRow>) return ic;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) queue.Enqueue(VisualTreeHelper.GetChild(d, i));
        }
        throw new InvalidOperationException("没有统计表");
    }

    private static List<string> TextsIn(DependencyObject root)
    {
        var texts = new List<string>();
        var queue = new Queue<DependencyObject>([root]);
        while (queue.Count > 0)
        {
            var d = queue.Dequeue();
            if (d is UIElement { IsVisible: false }) continue;
            if (d is TextBlock tb) texts.Add(tb.Text);
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) queue.Enqueue(VisualTreeHelper.GetChild(d, i));
        }
        return texts;
    }
}
