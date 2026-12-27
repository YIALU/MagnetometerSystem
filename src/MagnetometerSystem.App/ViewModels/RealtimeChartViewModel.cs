using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Processing;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Infrastructure.Services;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>
/// 视图模式枚举
/// </summary>
public enum ViewMode
{
    Single,
    Multi
}

/// <summary>
/// 实时曲线绘制 ViewModel
/// </summary>
public partial class RealtimeChartViewModel : ObservableObject, IDisposable
{
    private readonly DataBus _dataBus;
    private readonly DispatcherTimer _renderTimer;
    private readonly IUserPreferencesService? _preferencesService;
    public WorkspaceLayoutViewModel WorkspaceLayout { get; } = new();

    // 时间轴 + 每通道显示值与原始值的环形缓冲，以及通道布局
    private readonly ChartSampleBuffer _samples = new();

    private int _layoutRefreshPending;
    private bool _isAcquiring;
    private bool _disposed;
    private ChartSampleSnapshot? _pausedData;

    /// <summary>当前通道布局（通道数、名称、单位）；读数的通道多于协议时会扩展。</summary>
    private ChartChannelLayout Layout => _samples.Layout;

    // ---- 图表设置 ----

    [ObservableProperty]
    private bool _autoScaleY = true;

    [ObservableProperty]
    private double _yMin = 49000;

    [ObservableProperty]
    private double _yMax = 51000;

    [ObservableProperty]
    private double _timeWindowSeconds = 30;

    public double[] TimeWindowOptions { get; } = [5, 10, 30, 60, 300, 0];

    [ObservableProperty]
    private int _refreshRate = 30;

    [ObservableProperty]
    private bool _showGrid = true;

    [ObservableProperty]
    private bool _autoScroll = true;

    [ObservableProperty]
    private bool _isPaused;

    partial void OnIsPausedChanged(bool value)
    {
        _pausedData = value ? CapturePlotData(includeAll: true) : null;
    }

    [ObservableProperty]
    private string _statisticsText = "采集开始后显示。";

    /// <summary>
    /// 滚动统计表（原始值）；最多每 0.5 s 更新一次。通道不变时原地更新各行的数值，不重建行控件
    /// （整表替换会每次重新生成行控件，旧行离开可视树时其中的绑定还会报错）。
    /// </summary>
    public ObservableCollection<LiveStatisticsRow> StatisticsRows { get; } = new();
    private long? _lastStatisticsRowsUpdate; // null：下一次立即更新
    /// <summary>测试可替换。</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;
    // 因为 0.5 s 间隔还没有显示的最新统计；之后没有新数据时由定时器补上。
    private IReadOnlyList<LiveStatisticsRow>? _pendingStatisticsRows;

    // 定时刷新只在有新内容时取数和重绘：缓冲的版本与上次画出的不同，或有人要求重画。
    private long _shownVersion = -1;
    private bool _redrawRequested;


    [ObservableProperty]
    private long _dataPointCount;

    partial void OnDataPointCountChanged(long value) => Offsets.SetDataPointCount(value);

    // 每通道显示配置（偏移、颜色、可见性）
    [ObservableProperty]
    private ObservableCollection<ChannelDisplayConfig> _channelConfigs = new();

    // 自定义计算通道
    [ObservableProperty]
    private ObservableCollection<ComputedChannelDefinition> _computedChannels = new();

    // 缓存已编译的公式求值器
    private readonly ComputedChannelEvaluator _computedEvaluator = new();

    // 统计配置
    [ObservableProperty]
    private StatisticsConfig _statisticsConfig = new();

    /// <summary>降采样目标点数：0 = 不限，否则至少为 2；其他值在这里拒绝并恢复为上一个有效值。</summary>
    [ObservableProperty]
    private int _downsampleTargetCount = 2000;

    /// <summary>输入的点数上限无效时的说明；没有时为 null。</summary>
    [ObservableProperty]
    private string? _downsampleNotice;

    private bool _restoringDownsampleTarget;

    partial void OnDownsampleTargetCountChanged(int oldValue, int newValue)
    {
        if (_restoringDownsampleTarget) return;
        if (newValue is 0 or >= 2) { DownsampleNotice = null; return; }
        _restoringDownsampleTarget = true;
        DownsampleTargetCount = oldValue;
        _restoringDownsampleTarget = false;
        DownsampleNotice = $"显示点数上限须为 0（不限）或不小于 2，已恢复为 {oldValue}。";
    }

    // ---- 区间分析 ----

    /// <summary>“区间”页签：选一段计算原始读数的统计量，并可导出这一段。</summary>
    public IntervalAnalysisViewModel Interval { get; }

    // ---- 滤波设置 ----

    private bool _isFilterEnabled;
    public bool IsFilterEnabled
    {
        get => _isFilterEnabled;
        set => SetProperty(ref _isFilterEnabled, value);
    }

    private int _filterWindowSize = 5;
    public int FilterWindowSize
    {
        get => _filterWindowSize;
        set => SetProperty(ref _filterWindowSize, value);
    }

    private FilterType _selectedFilterType = FilterType.MovingAverage;
    public FilterType SelectedFilterType
    {
        get => _selectedFilterType;
        set => SetProperty(ref _selectedFilterType, value);
    }

    public FilterType[] FilterTypes { get; } = Enum.GetValues<FilterType>();

    // 显示流水线：偏移 → 滤波 → 降采样
    private readonly DisplaySeriesPipeline _displayPipeline = new();

    // 每帧要画的内容：单图的曲线与单位轴、多图的各张图
    private readonly ChartFrameBuilder _frameBuilder;

    private DisplayFilterSettings DisplayFilter => new(IsFilterEnabled, SelectedFilterType, FilterWindowSize);

    // ---- 多图表模式 ----
    [ObservableProperty]
    private bool _isMultiPlotMode;

    [ObservableProperty]
    private int _multiPlotColumnCount = 1;

    [ObservableProperty]
    private ViewMode _currentViewMode = ViewMode.Single;

    [ObservableProperty]
    private double _singlePlotHeight = 400;

    [ObservableProperty]
    private double _multiPlotHeight = 200;
    [ObservableProperty]
    private bool _isChartHeightAutomatic = true;

    partial void OnCurrentViewModeChanged(ViewMode value) => IsMultiPlotMode = value == ViewMode.Multi;
    partial void OnIsMultiPlotModeChanged(bool value) => CurrentViewMode = value ? ViewMode.Multi : ViewMode.Single;
    partial void OnSinglePlotHeightChanged(double value) => IsChartHeightAutomatic = false;
    partial void OnMultiPlotHeightChanged(double value) => IsChartHeightAutomatic = false;

    // ---- 绘图 ----
    // 视图模型只算每帧要画的内容；ScottPlot 控件由视图持有，视图的绘图器（Views/Charting/ChartRenderer）订阅这些事件来画。

    /// <summary>每次刷新算好的一帧。没有订阅者（视图未加载或不可见）时不计算曲线，只更新数值与统计。</summary>
    public event Action<ChartFrame>? FrameReady;

    /// <summary>新一次采集开始：清空单图并换回默认的坐标轴标题。</summary>
    public event Action? ChartStarted;

    /// <summary>清空图表：清掉所有图上的内容。</summary>
    public event Action? ChartCleared;

    /// <summary>区间、拖动预览或十字准线变化：只重画叠加层（见 <see cref="Overlay"/>），不重新取数。</summary>
    public event Action? OverlaysChanged;

    /// <summary>是否还有绘图器订阅（诊断与测试用）：视图卸载后应为 false，视图模型不再留住旧图。</summary>
    internal bool HasChartRenderer => FrameReady != null || ChartStarted != null || ChartCleared != null || OverlaysChanged != null;

    /// <summary>从曲线缓冲取数的次数（诊断与测试用）。</summary>
    internal int RefreshCount { get; private set; }

    /// <summary>算出并交给绘图器重绘的帧数（诊断与测试用）。</summary>
    internal int FrameCount { get; private set; }

    // ---- 计算通道向导 ----

    /// <summary>总场与梯度向导，确认后添加到 <see cref="ComputedChannels"/>。</summary>
    public ComputedChannelWizardViewModel Wizard { get; }

    // ---- 显示偏移 ----

    /// <summary>一键归零、取消归零和单个通道的显示偏移。</summary>
    public DisplayOffsetViewModel Offsets { get; }

    public RealtimeChartViewModel(DataBus dataBus, IUserPreferencesService? preferencesService = null, IDialogService? dialogs = null)
    {
        _dataBus = dataBus;
        _preferencesService = preferencesService;
        _frameBuilder = new ChartFrameBuilder(_displayPipeline, _computedEvaluator);
        Wizard = new ComputedChannelWizardViewModel(ComputedChannels, ProtocolChannelSources);
        Interval = new IntervalAnalysisViewModel(SnapshotShownRaw, dialogs ?? new WpfDialogService());
        Interval.PropertyChanged += OnIntervalPropertyChanged;
        Offsets = new DisplayOffsetViewModel(ChannelConfigs, ComputedChannels, _samples, _computedEvaluator, _displayPipeline,
            CurrentDisplayedSamples, autoScaleY => { if (autoScaleY) AutoScaleY = true; RefreshPlot(); });

        // 晚到的通道、恢复通道顺序、增删计算通道：单图没有其他刷新来源。
        ChannelConfigs.CollectionChanged += OnCurveListChanged;
        ComputedChannels.CollectionChanged += OnCurveListChanged;

        _dataBus.ProcessedReadingReceived += OnReadingReceived;
        _dataBus.AcquisitionStarted += OnAcquisitionStarted;
        _dataBus.AcquisitionStopped += OnAcquisitionStopped;

        _renderTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1000.0 / _refreshRate),
        };
        _renderTimer.Tick += OnRenderTick;
    }

    partial void OnRefreshRateChanged(int value)
    {
        if (value > 0)
            _renderTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / value);
    }

    /// <summary>停止定时刷新，由调用方用 <see cref="RefreshPlot"/> 显式驱动（测试用，避免与定时器竞争）。</summary>
    internal void StopRenderTimer() => _renderTimer.Stop();

    private void OnAcquisitionStarted(SensorConfig config)
    {
        bool unitsChanged = !Layout.Units.SequenceEqual(config.ChannelUnits);
        _isAcquiring = true;
        _samples.Reset(config.ChannelCount, config.ChannelNames, config.ChannelUnits);

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            DataPointCount = 0;
            IsPaused = false;
            Interval.OnSourceChanged();

            // 初始化通道显示配置：仅当通道数量或名称发生变化时才重建，否则保留现有 Visible 等用户配置
            var layout = Layout;
            bool channelLayoutChanged = unitsChanged ||
                ChannelConfigs.Count != layout.Count ||
                !Enumerable.Range(0, layout.Count).All(i =>
                    i < ChannelConfigs.Count &&
                    i < layout.Names.Length &&
                    ChannelConfigs.FirstOrDefault(c => c.ChannelIndex == i) is { } cfg &&
                    cfg.Name == layout.Names[i] && cfg.Unit == layout.Units.ElementAtOrDefault(i));

            if (channelLayoutChanged)
            {
                ChannelConfigs.Clear();
                var defaults = ChannelDisplayConfig.CreateDefaults(layout.Count, layout.Names);
                foreach (var cfg in defaults)
                {
                    cfg.Unit = layout.Units.ElementAtOrDefault(cfg.ChannelIndex) ?? "";
                    ChannelConfigs.Add(cfg);
                }

                // 通道布局改变时才清空计算通道（通道引用可能无效）
                ComputedChannels.Clear();
                _computedEvaluator.Clear();
            }
            else
            {
                // 通道布局未变，仅清空公式缓存以便下一 session 重新求值
                _computedEvaluator.Clear();
            }

            // 关闭向导面板
            Wizard.Close();

            ClearLatestValues("等待读数，收到后显示。");
            ChartStarted?.Invoke();
            RequestRedraw(); // 上面清空了单图；在此之前到达并画过的读数要重新画出
            _renderTimer.Start();

            // 恢复图表顺序
            ChartOrderLoad = LoadChartOrderAsync();
        });
    }

    private void OnAcquisitionStopped()
    {
        _isAcquiring = false;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            RefreshPlot();
            if (StatisticsRows.Count == 0) StatisticsText = "暂无数据"; // 没收到读数就停止，不再是等待
            _renderTimer.Stop();
        });
    }

    private void OnReadingReceived(MagnetometerReading reading)
    {
        if (!_isAcquiring) return;

        // 读数的通道多于当前布局时（读数先于采集开始事件到达，或实际通道数多于配置），
        // 缓冲已补齐并扩展布局，这里在界面线程补上缺少的通道配置。
        if (_samples.Append(reading) && Interlocked.Exchange(ref _layoutRefreshPending, 1) == 0)
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                var layout = Layout;
                foreach (var cfg in ChannelDisplayConfig.CreateDefaults(layout.Count, layout.Names))
                    if (!ChannelConfigs.Any(c => c.ChannelIndex == cfg.ChannelIndex))
                    { cfg.Unit = layout.Units[cfg.ChannelIndex]; ChannelConfigs.Add(cfg); }
                ApplyChartOrder(); // 上次的顺序可能包含这些晚到的通道
                Interlocked.Exchange(ref _layoutRefreshPending, 0);
            });
    }

    /// <summary>立即取数并重绘，不管有没有新数据。</summary>
    public void RefreshPlot() => OnRenderTick(null, EventArgs.Empty);

    /// <summary>让下一次定时刷新重绘一次，即使没有新数据；暂停或断开时不重绘。</summary>
    public void RequestRedraw() => _redrawRequested = true;

    /// <summary>通道或计算通道增删、换序：定时刷新会合并重绘；暂停或断开时没有定时刷新，立即重绘。</summary>
    private void OnCurveListChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_renderTimer.IsEnabled && !IsPaused) RequestRedraw();
        else RefreshPlot();
    }

    /// <summary>区间选择用的原始值：暂停时取冻结的画面（实时缓冲可能已覆盖画面上的点），否则取当前缓冲。</summary>
    private ChartRawSnapshot SnapshotShownRaw() => _pausedData is { } paused
        ? new ChartRawSnapshot(paused.Times, paused.Raw, paused.Layout.Names, paused.Layout.Units)
        : _samples.SnapshotRaw();

    private ChartSampleSnapshot CapturePlotData(bool includeAll = false)
    {
        // Statistics with a zero window follows the plot. An unlimited plot needs all retained data.
        double window = includeAll || TimeWindowSeconds <= 0 ? 0
            : StatisticsConfig.WindowSeconds > 0 ? Math.Max(TimeWindowSeconds, StatisticsConfig.WindowSeconds) : TimeWindowSeconds;
        return _samples.Capture(window);
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        bool fromTimer = sender is not null;
        if (fromTimer && IsPaused) return;
        long version = _samples.Version; // 必须在取数之前读
        if (fromTimer && !_redrawRequested && version == _shownVersion)
        {
            ShowPendingStatisticsRows();
            return;
        }
        // 曲线不画时（折叠、最小化、换页）只需让最新值和统计跟上，不必按绘图刷新率每秒几十次地更新界面文字。
        if (fromTimer && FrameReady is null)
        {
            if (Stopwatch.GetElapsedTime(_lastHiddenRefresh) < HiddenRefreshInterval) return;
            _lastHiddenRefresh = Stopwatch.GetTimestamp();
        }
        DrawFrame(version, fromTimer);
    }

    /// <summary>曲线不画时定时刷新最新值与统计的最小间隔。</summary>
    internal static readonly TimeSpan HiddenRefreshInterval = TimeSpan.FromMilliseconds(200);
    private long _lastHiddenRefresh;

    private void DrawFrame(long version, bool fromTimer)
    {
        RefreshCount++;
        var (times, channelData, rawData, totalCount) = _pausedData ?? CapturePlotData();
        int channelCount = Layout.Count;
        if (channelData.Length < channelCount)
        {
            channelData = Enumerable.Range(0, channelCount).Select(i => i < channelData.Length
                ? channelData[i] : Enumerable.Repeat(double.NaN, times.Length).ToArray()).ToArray();
            rawData = Enumerable.Range(0, channelCount).Select(i => i < rawData.Length
                ? rawData[i] : Enumerable.Repeat(double.NaN, times.Length).ToArray()).ToArray();
        }

        DataPointCount = totalCount;
        _lastFrame = (times, rawData);
        if (times.Length == 0)
        {
            if (FrameReady is { } noData)
            {
                FrameCount++;
                noData(ChartFrame.NoData(IsMultiPlotMode));
            }
            MarkShown(version);
            return;
        }

        foreach (var cfg in ChannelConfigs)
            if (cfg.ChannelIndex < rawData.Length && rawData[cfg.ChannelIndex].Length > 0)
                cfg.LatestValue = $"{rawData[cfg.ChannelIndex][^1]:G8} {cfg.Unit}";

        double xMax = times[^1];
        double xMin = TimeWindowSeconds > 0 ? xMax - TimeWindowSeconds : times[0];

        int startIdx = WindowStartIndex(times);
        int count = times.Length - startIdx;

        if (FrameReady is { } frameReady)
        {
            FrameCount++;
            frameReady(_frameBuilder.Build(new ChartWindowData(times, channelData, startIdx, count, Layout.Count),
                new ChartAxes(xMin, xMax, AutoScroll, AutoScaleY, YMin, YMax, ShowGrid),
                new ChartDisplaySettings(IsMultiPlotMode, DisplayFilter, DownsampleTargetCount, StatisticsConfig.ShowOnChart),
                ChannelConfigs, ComputedChannels));
        }

        UpdateStatistics(times, rawData, startIdx, count, fromTimer);
        MarkShown(version);
    }

    /// <summary>画完才记下版本：中途出错时下一次定时刷新会再试。暂停时画的是冻结的数据，不算画过当前版本。</summary>
    private void MarkShown(long version)
    {
        _redrawRequested = false;
        if (_pausedData is null) _shownVersion = version;
    }

    /// <summary>当前时间窗口在缓冲中的起点（窗口为 0 表示全部）。</summary>
    private int WindowStartIndex(double[] times)
    {
        if (TimeWindowSeconds <= 0 || times.Length == 0) return 0;
        double xMin = times[^1] - TimeWindowSeconds;
        for (int i = times.Length - 1; i >= 0; i--)
            if (times[i] < xMin) return Math.Min(i + 1, times.Length - 1);
        return 0;
    }

    private void UpdateStatistics(double[] times, double[][] channelData, int startIdx, int count, bool fromTimer)
    {
        var layout = Layout;
        _pendingStatisticsRows = null;
        if (count <= 0 || layout.Count <= 0) { StatisticsText = ""; StatisticsRows.Clear(); return; }

        var statConfig = StatisticsConfig;
        var rows = LiveStatisticsCalculator
            .Compute(times, channelData, layout.Count, layout.Names, startIdx, count, statConfig.WindowSeconds)
            .Select(s => new LiveStatisticsRow(s.Stats, layout.Units.ElementAtOrDefault(s.ChannelIndex) ?? "", s.Count, statConfig))
            .ToList();
        // 只限制定时刷新的更新频率；改设置、暂停、断开等直接触发的刷新之后可能不再有定时刷新，立即更新。
        _pendingStatisticsRows = rows;
        if (!fromTimer || rows.Count != StatisticsRows.Count) _lastStatisticsRowsUpdate = null;
        ShowPendingStatisticsRows();
        StatisticsText = "原始数据  ·  " + string.Join("  |  ", rows.Select(r => r.Stats.Format(statConfig)));
    }

    /// <summary>距上次更新满 0.5 s 时显示最新统计。</summary>
    private void ShowPendingStatisticsRows()
    {
        if (_pendingStatisticsRows is not { } rows) return;
        if (_lastStatisticsRowsUpdate is { } last && Time.GetElapsedTime(last).TotalMilliseconds < 500) return;
        _lastStatisticsRowsUpdate = Time.GetTimestamp();
        _pendingStatisticsRows = null;
        ApplyStatisticsRows(rows);
    }

    /// <summary>行数不变时把新数值写进现有各行；通道数变化时才重建。</summary>
    private void ApplyStatisticsRows(IReadOnlyList<LiveStatisticsRow> rows)
    {
        if (rows.Count == StatisticsRows.Count)
        {
            for (int i = 0; i < rows.Count; i++) StatisticsRows[i].CopyFrom(rows[i]);
            return;
        }
        StatisticsRows.Clear();
        foreach (var row in rows) StatisticsRows.Add(row);
    }

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
    }

    [RelayCommand]
    private void ToggleMultiPlotMode()
    {
        IsMultiPlotMode = !IsMultiPlotMode;
        CurrentViewMode = IsMultiPlotMode ? ViewMode.Multi : ViewMode.Single;
    }

    [RelayCommand]
    private void ToggleColumnCount()
    {
        MultiPlotColumnCount = MultiPlotColumnCount == 1 ? 2 : 1;
    }

    [RelayCommand]
    private void ToggleChannel(int channelIndex)
    {
        var config = ChannelConfigs.FirstOrDefault(c => c.ChannelIndex == channelIndex);
        if (config is not null) config.Visible = !config.Visible;
    }

    [RelayCommand]
    private void ClearChart()
    {
        _hoverTime = null;
        _samples.Clear();
        DataPointCount = 0;
        ClearLatestValues("暂无数据");
        Interval.ClearIntervalSelection();
        _pausedData = IsPaused ? CapturePlotData(includeAll: true) : null;
        ChartCleared?.Invoke();
    }

    /// <summary>清掉最新值、滚动统计和十字准线读数；<paramref name="statisticsText"/> 在下一条读数之前代替统计显示。</summary>
    private void ClearLatestValues(string statisticsText)
    {
        _lastFrame = null;
        _pendingStatisticsRows = null;
        StatisticsRows.Clear();
        StatisticsText = statisticsText;
        foreach (var config in ChannelConfigs) config.LatestValue = "—";
    }

    public void ZoomTimeWindow(double factor)
    {
        if (TimeWindowSeconds <= 0) return;
        var newVal = TimeWindowSeconds * factor;
        TimeWindowSeconds = Math.Clamp(newVal, 1, 3600);
    }

    public void ZoomYAxis(double factor)
    {
        if (AutoScaleY) return;
        var center = (YMin + YMax) / 2;
        var halfRange = (YMax - YMin) / 2 * factor;
        YMin = center - halfRange;
        YMax = center + halfRange;
    }

    // ---- 计算通道操作 ----

    [RelayCommand]
    private void AddComputedChannel()
    {
        string defaultFormula = "CH0";
        ComputedChannels.Add(new ComputedChannelDefinition
        {
            Name = $"Calc{ComputedChannels.Count}",
            Formula = defaultFormula,
            ChannelType = ComputedChannelType.Custom,
            ColorHex = "#FF000000",
        });
        Wizard.Close();
    }

    [RelayCommand]
    private void RemoveComputedChannel(ComputedChannelDefinition? def)
    {
        if (def != null)
        {
            ComputedChannels.Remove(def);
            _computedEvaluator.Forget(def.Formula);
        }
    }

    /// <summary>向导可选的原始通道：协议通道按索引，公式变量为 CH0、CH1…</summary>
    private IReadOnlyList<SourceOption> ProtocolChannelSources()
    {
        var layout = Layout;
        var sources = new List<SourceOption>();
        for (int i = 0; i < layout.Count; i++)
        {
            var label = i < layout.Names.Length ? layout.Names[i] : $"CH{i}";
            sources.Add(new SourceOption { Label = label, FormulaExpr = $"CH{i}", Unit = layout.Units.ElementAtOrDefault(i) ?? "" });
        }
        return sources;
    }

    /// <summary>一键归零用的数据：当前画面（暂停时为冻结的数据）的显示值、时间窗口的起点与点数，以及显示滤波设置。</summary>
    private DisplayedSamples CurrentDisplayedSamples()
    {
        var (times, display, _, _) = _pausedData ?? CapturePlotData();
        int start = WindowStartIndex(times);
        return new DisplayedSamples(display, start, times.Length - start, DisplayFilter);
    }

    // ---- 通道颜色与顺序 ----

    /// <summary>通道颜色可选色块：与默认色相同的 8 色。</summary>
    public static IReadOnlyList<string> ChannelSwatches { get; } = ChannelDisplayConfig.PresetColors;

    [RelayCommand]
    private void MoveChannelUp(ChannelDisplayConfig? config)
    {
        if (config is null) return;
        var index = ChannelConfigs.IndexOf(config);
        if (index > 0) ReorderChannels(index, index - 1);
    }

    [RelayCommand]
    private void MoveChannelDown(ChannelDisplayConfig? config)
    {
        if (config is null) return;
        var index = ChannelConfigs.IndexOf(config);
        if (index >= 0 && index < ChannelConfigs.Count - 1) ReorderChannels(index, index + 1);
    }

    // ---- 曲线交互：拖动选区间、十字准线 ----
    // 叠加层只画在曲线上，不影响数据、保存或统计；鼠标移动时只替换叠加层并重绘，不重新复制缓冲。

    private (double[] Times, double[][] Raw)? _lastFrame;
    private double? _dragStart, _dragEnd, _hoverTime;

    /// <summary>曲线上鼠标所在时间（采集开始后的秒数）；null 表示鼠标不在曲线上。</summary>
    public double? HoverTime => _hoverTime;

    /// <summary>当前的叠加层：区间阴影、拖动预览（拖过一段距离后才有）和十字准线（有数据时才有）。</summary>
    public ChartOverlay Overlay => new(
        Interval is { CurrentInterval: { } interval, IsFromPreviousSource: false } ? (interval.StartTime, interval.EndTime) : null,
        _dragStart is { } a && _dragEnd is { } b && a != b ? (Math.Min(a, b), Math.Max(a, b)) : null,
        _hoverTime is { } t && _lastFrame is { Times.Length: > 0 } ? t : null);

    /// <summary>
    /// 十字准线读数：离鼠标最近的时间点的原始值（不含显示偏移和滤波）。channel 为多图中这张图对应的通道，
    /// 为 null 时列出全部可见通道。没有十字准线或鼠标超出数据的时间范围时为 null。
    /// </summary>
    public string? CrosshairText(ChannelDisplayConfig? channel) =>
        _hoverTime is { } t && _lastFrame is { Times.Length: > 0 } frame
            ? CrosshairReadout.Format(frame.Times, frame.Raw, t, channel is null ? ChannelConfigs.Where(c => c.Visible) : [channel])
            : null;

    public void SetHoverTime(double? seconds)
    {
        if (_hoverTime == seconds) return;
        _hoverTime = seconds;
        RequestOverlayRefresh();
    }

    private bool _overlayRefreshPending;

    /// <summary>
    /// 鼠标移动（悬停、拖动预览）的事件远多于绘图刷新：合并为一次叠加层重绘，在界面处理完输入后执行；
    /// 多图模式下不会每次移动都重绘全部图表。
    /// </summary>
    private void RequestOverlayRefresh()
    {
        if (_overlayRefreshPending) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) { RefreshOverlays(); return; }
        _overlayRefreshPending = true;
        dispatcher.BeginInvoke(() => { _overlayRefreshPending = false; RefreshOverlays(); }, DispatcherPriority.Background);
    }

    /// <summary>叠加层实际重绘次数（诊断与测试用）。</summary>
    internal int OverlayRefreshCount { get; private set; }

    public void BeginPlotSelection(double seconds)
    {
        _dragStart = _dragEnd = seconds;
        RefreshOverlays();
    }

    public void UpdatePlotSelection(double seconds)
    {
        if (_dragStart is null) return;
        _dragEnd = seconds;
        RequestOverlayRefresh();
    }

    public void CancelPlotSelection()
    {
        _dragStart = _dragEnd = null;
        RefreshOverlays();
    }

    /// <summary>结束拖动：按拖过的时间范围填入区间并计算统计。返回是否得到有效区间。</summary>
    public bool EndPlotSelection(double seconds)
    {
        if (_dragStart is not { } start) return false;
        _dragStart = _dragEnd = null;
        var (from, to) = (Math.Min(start, seconds), Math.Max(start, seconds));
        if (_lastFrame is { Times.Length: > 0 } frame)
        {
            from = Math.Max(from, frame.Times[0]);
            to = Math.Min(to, frame.Times[^1]);
        }
        if (!(to > from)) { RefreshOverlays(); return false; }
        Interval.IntervalStartInput = from.ToString("0.###", CultureInfo.CurrentCulture);
        Interval.IntervalEndInput = to.ToString("0.###", CultureInfo.CurrentCulture);
        Interval.ApplyIntervalSelection();
        RefreshOverlays();
        return Interval.CurrentInterval != null;
    }

    /// <summary>区间选定或清除时重绘阴影。</summary>
    private void OnIntervalPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IntervalAnalysisViewModel.CurrentInterval)
            or nameof(IntervalAnalysisViewModel.IsFromPreviousSource)) RefreshOverlays();
    }

    /// <summary>只替换叠加层并重绘，不重新取数。</summary>
    private void RefreshOverlays()
    {
        OverlayRefreshCount++;
        OverlaysChanged?.Invoke();
    }

    // ---- 拖拽排序 ----

    public void ReorderChannels(int sourceIndex, int targetIndex)
    {
        if (sourceIndex < 0 || targetIndex < 0 || sourceIndex >= ChannelConfigs.Count || targetIndex >= ChannelConfigs.Count)
            return;

        var item = ChannelConfigs[sourceIndex];
        ChannelConfigs.RemoveAt(sourceIndex);
        ChannelConfigs.Insert(targetIndex, item);

        _chartOrder = ChannelConfigs.Select(c => c.ChannelIndex).ToArray();
        _chartOrderSave = SaveChartOrderAsync(_chartOrder);
    }

    private const string ChartOrderKey = "ChartOrder";

    /// <summary>
    /// 图表顺序（通道索引）：本次运行中用户调整的，或从偏好读到的；都没有时为 null。
    /// 有了它就不再读取，用户的调整不会被读到的旧顺序盖掉，写入失败时本次运行仍然有效。只在界面线程使用。
    /// </summary>
    private int[]? _chartOrder;

    /// <summary>最近一次保存。写入按提交顺序进行，它完成时之前的也已完成；不会抛出。</summary>
    private Task _chartOrderSave = Task.CompletedTask;

    /// <summary>采集开始时恢复顺序的任务；不会抛出（测试用）。</summary>
    internal Task ChartOrderLoad { get; private set; } = Task.CompletedTask;

    /// <summary>退出前等已提交的图表顺序写完。</summary>
    internal Task WaitForChartOrderSaveAsync() => _chartOrderSave;

    private async Task SaveChartOrderAsync(int[] order)
    {
        if (_preferencesService == null) return;
        try { await _preferencesService.SetPreferenceAsync(ChartOrderKey, order); }
        catch (Exception ex) { Serilog.Log.Warning(ex, "保存图表顺序失败，本次运行仍使用调整后的顺序"); }
    }

    private async Task LoadChartOrderAsync()
    {
        try
        {
            if (_chartOrder == null && _preferencesService is { } preferences)
            {
                // 这个库的异步读取实际同步执行，不占界面线程。
                var saved = await Task.Run(() => preferences.GetPreferenceAsync<int[]>(ChartOrderKey));
                _chartOrder ??= saved; // 读取期间用户可能已经调整
            }
            ApplyChartOrder();
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "读取图表顺序失败，使用默认顺序"); }
    }

    /// <summary>按 <see cref="_chartOrder"/> 排列通道；与当前通道不是一一对应（通道数或编号变了、内容损坏）时保持默认顺序。</summary>
    private void ApplyChartOrder()
    {
        if (_chartOrder is not { } order || !order.Order().SequenceEqual(ChannelConfigs.Select(c => c.ChannelIndex).Order())) return;
        for (int target = 0; target < order.Length; target++)
        {
            int current = target;
            while (ChannelConfigs[current].ChannelIndex != order[target]) current++;
            if (current != target) ChannelConfigs.Move(current, target);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _renderTimer.Stop();
        _dataBus.ProcessedReadingReceived -= OnReadingReceived;
        _dataBus.AcquisitionStarted -= OnAcquisitionStarted;
        _dataBus.AcquisitionStopped -= OnAcquisitionStopped;
        Interval.PropertyChanged -= OnIntervalPropertyChanged;
        Offsets.Dispose();
    }
}

/// <summary>
/// 统计表的一行：原始值统计 + 单位 + 参与点数。通道不变时由 <see cref="CopyFrom"/> 原地更新，行控件保持不变。
/// <see cref="Config"/> 决定显示哪些统计量（行内直接绑定，不需要向上查找列表的 DataContext）。
/// </summary>
public sealed partial class LiveStatisticsRow(StatisticsResultItem stats, string unit, int count, StatisticsConfig config) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name))]
    private StatisticsResultItem _stats = stats;

    [ObservableProperty] private string _unit = unit;
    [ObservableProperty] private int _count = count;
    [ObservableProperty] private StatisticsConfig _config = config;

    public string Name => Stats.ChannelName;

    internal void CopyFrom(LiveStatisticsRow other)
    {
        Stats = other.Stats;
        Unit = other.Unit;
        Count = other.Count;
        Config = other.Config;
    }
}
