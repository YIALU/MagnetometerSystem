using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Processing;
using MagnetometerSystem.Infrastructure.Export;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>
/// 采集页右侧“区间”页签：按起止秒数（或在曲线上拖动）选一段，计算原始读数的统计量并可导出这一段。
/// 选定时从曲线缓冲（暂停时为冻结的画面）复制区间内的原始值，统计和导出都用这一份，不用显示值，也不受偏移和滤波影响；
/// 之后换数据源、缓冲覆盖旧点或继续采集都不改变它，重新选择才换成新的一批。
/// </summary>
public partial class IntervalAnalysisViewModel : ObservableObject
{
    private readonly Func<ChartRawSnapshot> _snapshotRaw;
    private readonly IDialogService _dialogs;

    /// <param name="snapshotRaw">取曲线缓冲中原始读数的副本。</param>
    public IntervalAnalysisViewModel(Func<ChartRawSnapshot> snapshotRaw, IDialogService dialogs)
    {
        _snapshotRaw = snapshotRaw;
        _dialogs = dialogs;
    }

    // 选定区间内的原始行及其名称、单位；统计与导出共用。
    private ChartRawSnapshot? _selected;

    /// <summary>曲线已换成另一次采集或回放，而统计和导出仍是选择时的那一批。</summary>
    [ObservableProperty]
    private bool _isFromPreviousSource;

    [ObservableProperty]
    private IntervalSelection? _currentInterval;

    [ObservableProperty]
    private IntervalStatisticsResult? _intervalStatistics;

    [ObservableProperty]
    private string _intervalStartInput = "";

    [ObservableProperty]
    private string _intervalEndInput = "";

    /// <summary>按输入的起止秒数选定区间并计算统计；输入无效时保持原样。</summary>
    [RelayCommand]
    internal void ApplyIntervalSelection()
    {
        if (!double.TryParse(IntervalStartInput, out double start) ||
            !double.TryParse(IntervalEndInput, out double end))
        {
            return;
        }

        var interval = new IntervalSelection(start, end);
        if (!interval.IsValid) return;

        var raw = _snapshotRaw();
        var (first, count) = interval.GetIndices(raw.Times);
        _selected = new ChartRawSnapshot(raw.Times.AsSpan(first, count).ToArray(),
            raw.Channels.Select(channel => channel.AsSpan(first, count).ToArray()).ToArray(), raw.Names, raw.Units);
        IsFromPreviousSource = false;
        CurrentInterval = interval;
        IntervalStatistics = IntervalStatisticsResult.Compute(interval, _selected.Times, _selected.Channels, _selected.Names);
    }

    /// <summary>曲线换了数据源：已选区间保留，但不再对应当前曲线。</summary>
    internal void OnSourceChanged() => IsFromPreviousSource = CurrentInterval != null;

    [RelayCommand]
    internal void ClearIntervalSelection()
    {
        _selected = null;
        IsFromPreviousSource = false;
        CurrentInterval = null;
        IntervalStatistics = null;
        IntervalStartInput = "";
        IntervalEndInput = "";
    }

    [RelayCommand]
    private async Task ExportIntervalAsync()
    {
        if (CurrentInterval == null || IntervalStatistics == null) return;

        var path = _dialogs.PickSaveFile("导出区间数据", "CSV 文件 (*.csv)|*.csv", ".csv",
            $"interval_{CurrentInterval.StartTime:F1}s_{CurrentInterval.EndTime:F1}s.csv");
        if (path == null) return;

        await ExportToFileAsync(path);
    }

    /// <summary>把统计所用的那一批原始读数写到 <paramref name="filePath"/>；区间内没有数据时不写文件。</summary>
    internal async Task ExportToFileAsync(string filePath)
    {
        if (_selected is not { Times.Length: > 0 } rows) return;

        await IntervalCsvExporter.WriteFileAsync(filePath, rows.Times, rows.Channels, rows.Names, rows.Units, 0, rows.Times.Length);
    }
}
