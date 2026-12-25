using System.Windows;
using System.Windows.Media;

namespace MagnetometerSystem.App.Controls;

/// <summary>手动 48 点的姿态示意图：按 <see cref="ProbePoseScene"/> 的几何矢量绘制，颜色取自主题。</summary>
public sealed class ProbePoseView : FrameworkElement
{
    public static readonly DependencyProperty ShapeProperty = DependencyProperty.Register(
        nameof(Shape), typeof(ProbeShape), typeof(ProbePoseView), new FrameworkPropertyMetadata(ProbeShape.Cube, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PointProperty = DependencyProperty.Register(
        nameof(Point), typeof(int), typeof(ProbePoseView), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public ProbeShape Shape { get => (ProbeShape)GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }

    /// <summary>点号，从 0 开始。</summary>
    public int Point { get => (int)GetValue(PointProperty); set => SetValue(PointProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var bounds = ProbePoseScene.Bounds(Shape);
        double scale = Math.Min(ActualWidth / bounds.Width, ActualHeight / bounds.Height);
        if (scale <= 0) return;
        double left = ActualWidth / 2 - (bounds.X + bounds.Width / 2) * scale, top = ActualHeight / 2 - (bounds.Y + bounds.Height / 2) * scale;

        foreach (var polygon in ProbePoseScene.Build(Shape, Point))
        {
            var points = polygon.Points.Select(p => new Point(left + p.X * scale, top + p.Y * scale)).ToArray();
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(points[0], polygon.Fill != PoseColor.None, polygon.Closed);
                context.PolyLineTo(points[1..], true, true);
            }
            geometry.Freeze();
            Pen? pen = null;
            if (polygon.Stroke != PoseColor.None)
            {
                // 小面的描边与填充同色，沿用同样的明暗。
                pen = new Pen(Brush(polygon.Stroke, polygon.Stroke == polygon.Fill ? polygon.Shade : 1), polygon.StrokeWidth * scale)
                    { LineJoin = PenLineJoin.Round, DashCap = PenLineCap.Flat };
                // WPF 的虚线长度以线宽为单位。
                if (polygon.Dash > 0) pen.DashStyle = new DashStyle([polygon.Dash / polygon.StrokeWidth, polygon.DashGap / polygon.StrokeWidth], 0);
                pen.Freeze();
            }
            dc.DrawGeometry(polygon.Fill == PoseColor.None ? null : Brush(polygon.Fill, polygon.Shade), pen, geometry);
        }
    }

    private Brush Brush(PoseColor color, float shade)
    {
        var key = color switch
        {
            PoseColor.Head => "ProbeHeadBrush", PoseColor.Side => "ProbeSideBrush", PoseColor.Body => "ProbeBodyBrush",
            PoseColor.Rod => "ProbeRodBrush", PoseColor.Arrow => "ProbeArrowBrush", PoseColor.ArrowSoft => "ProbeArrowSoftBrush",
            PoseColor.Ground => "Panel2Brush", PoseColor.GroundLine => "LineBrush", PoseColor.Halo => "PanelBrush", _ => "InkBrush",
        };
        var source = TryFindResource(key) as SolidColorBrush ?? Brushes.Gray;
        if (shade >= 1) return source;
        var c = source.Color;
        var brush = new SolidColorBrush(Color.FromRgb((byte)(c.R * shade), (byte)(c.G * shade), (byte)(c.B * shade)));
        brush.Freeze();
        return brush;
    }
}
