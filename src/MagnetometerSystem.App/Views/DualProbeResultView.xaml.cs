using System.Windows;
using System.Windows.Controls;
using MagnetometerSystem.App.Helpers;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.WPF;

namespace MagnetometerSystem.App.Views;

/// <summary>曲线按原点号定位。无效值留断点，筛选和缩放均不改变统计与表格。</summary>
public partial class DualProbeResultView : UserControl
{
    public static readonly DependencyProperty ResultProperty = DependencyProperty.Register(
        nameof(Result), typeof(DualProbeResult), typeof(DualProbeResultView),
        new PropertyMetadata(null, (d, _) => ((DualProbeResultView)d).Draw()));

    public DualProbeResult? Result
    {
        get => (DualProbeResult?)GetValue(ResultProperty);
        set => SetValue(ResultProperty, value);
    }

    private VerticalLine? _leftMarker, _rightMarker;

    public DualProbeResultView()
    {
        InitializeComponent();
        ChartFontHelper.Apply(BeforeChart.Plot);
        ChartFontHelper.Apply(AfterChart.Plot);
    }

    private void OnScopeChanged(object sender, RoutedEventArgs e) => Draw();
    private void OnPlotKindChanged(object sender, SelectionChangedEventArgs e) => Draw();

    private void Draw()
    {
        if (AfterChart == null) return;
        BeforeChart.Plot.Clear();
        AfterChart.Plot.Clear();
        _leftMarker = _rightMarker = null;
        NextIssue.IsEnabled = Result?.Points.Any(p => p.IsAbnormal) == true;
        if (Result is not { Success: true } result) return;
        var points = result.Points;
        var x = points.Select(p => (double)p.Number).ToArray();
        var validOnly = OnlyValid.IsChecked == true;
        var blue = Color.FromHex("#2769B4");
        var orange = Color.FromHex("#C65C12");
        var green = Color.FromHex("#118474");

        void Series(WpfPlot view, string label, Color color, Func<DualProbePoint, double?> get)
        {
            var y = points.Select(p => validOnly && !p.IsValid ? double.NaN : get(p) ?? double.NaN).ToArray();
            var trace = view.Plot.Add.Scatter(x, y);
            trace.Color = color;
            trace.MarkerSize = x.Length <= 200 ? 4 : 0;
            trace.LineWidth = 1.4f;
            trace.LegendText = label;

            var issues = Enumerable.Range(0, points.Count)
                .Where(i => points[i].IsAbnormal && double.IsFinite(y[i])).ToArray();
            if (issues.Length == 0) return;
            var markers = view.Plot.Add.ScatterPoints(issues.Select(i => x[i]).ToArray(), issues.Select(i => y[i]).ToArray());
            markers.Color = Color.FromHex("#CA2338");
            markers.MarkerSize = 8;
        }

        switch (PlotKind.SelectedIndex)
        {
            case 1:
                BeforeTitle.Text = "对齐前 · 矢量差模";
                AfterTitle.Text = "对齐后 · 矢量差模";
                Series(BeforeChart, "前 |Δ|", blue, p => p.Before?.Magnitude);
                Series(AfterChart, "后 |Δ|", green, p => p.After?.Magnitude);
                var limit = AfterChart.Plot.Add.HorizontalLine(JointAlignment.LimitNt);
                limit.Color = Color.FromHex("#CA2338");
                limit.LinePattern = LinePattern.Dashed;
                limit.LegendText = "40 nT";
                break;
            case 2:
                BeforeTitle.Text = "对齐前 · 三轴差";
                AfterTitle.Text = "对齐后 · 三轴差";
                Series(BeforeChart, "ΔX", blue, p => p.Before?.X);
                Series(BeforeChart, "ΔY", orange, p => p.Before?.Y);
                Series(BeforeChart, "ΔZ", green, p => p.Before?.Z);
                Series(AfterChart, "ΔX", blue, p => p.After?.X);
                Series(AfterChart, "ΔY", orange, p => p.After?.Y);
                Series(AfterChart, "ΔZ", green, p => p.After?.Z);
                break;
            case 3:
                BeforeTitle.Text = "探头 2 · 仅内参";
                AfterTitle.Text = "探头 2 · 内参及刚体对齐";
                Series(BeforeChart, "|h₂|", blue, p => p.CorrectedSecond);
                Series(AfterChart, "|R h₂ + t|", green, p => p.AlignedSecond);
                break;
            default:
                BeforeTitle.Text = "原始总场";
                AfterTitle.Text = "内参校正后总场";
                Series(BeforeChart, "探头 1", blue, p => p.RawFirst);
                Series(BeforeChart, "探头 2", orange, p => p.RawSecond);
                Series(AfterChart, "探头 1", blue, p => p.CorrectedFirst);
                Series(AfterChart, "探头 2", orange, p => p.CorrectedSecond);
                break;
        }
        _leftMarker = Finish(BeforeChart);
        _rightMarker = Finish(AfterChart);
        ShowSelection();

        VerticalLine Finish(WpfPlot view)
        {
            var plot = view.Plot;
            plot.Axes.Bottom.Label.Text = "原点号";
            plot.Axes.Left.Label.Text = "nT";
            plot.Legend.IsVisible = true;
            plot.Axes.AutoScale();
            // 即便首尾点缺测或只显示有效点，选中原点号的竖线也应在两幅图内。
            double padding = Math.Max(.5, (x[^1] - x[0]) * .02);
            plot.Axes.SetLimitsX(x[0] - padding, x[^1] + padding);
            var line = plot.Add.VerticalLine(0);
            line.EnableAutoscale = false;
            line.Color = Color.FromHex("#727B87");
            line.LinePattern = LinePattern.Dotted;
            return line;
        }
    }

    private void OnNextIssue(object sender, RoutedEventArgs e)
    {
        if (Result == null) return;
        var current = (PointTable.SelectedItem as DualProbePoint)?.Number ?? 0;
        var issues = Result.Points.Where(p => p.IsAbnormal);
        PointTable.SelectedItem = issues.FirstOrDefault(p => p.Number > current) ?? issues.FirstOrDefault();
        ShowSelection();
    }

    private void OnPointChanged(object sender, SelectionChangedEventArgs e) => ShowSelection();

    private void ShowSelection()
    {
        if (PointTable.SelectedItem is DualProbePoint point)
        {
            PointTable.ScrollIntoView(point);
            if (_leftMarker != null) _leftMarker.X = point.Number;
            if (_rightMarker != null) _rightMarker.X = point.Number;
        }
        if (_leftMarker != null) _leftMarker.IsVisible = PointTable.SelectedItem != null;
        if (_rightMarker != null) _rightMarker.IsVisible = PointTable.SelectedItem != null;
        BeforeChart.Refresh();
        AfterChart.Refresh();
    }
}
