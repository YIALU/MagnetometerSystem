using System.Numerics;
using MagnetometerSystem.Core.Calibration;

namespace MagnetometerSystem.App.Controls;

/// <summary>示意图的探头外形：方块、圆柱（单三轴）和梯度杆（双三轴）。</summary>
public enum ProbeShape { Cube, Cylinder, Rod }

public enum PoseColor { None, Head, Side, Body, Rod, Arrow, ArrowSoft, Ground, GroundLine, Outline, Halo }

/// <summary>示意图中的一个多边形或折线，坐标为投影后的平面坐标（y 向下），线宽与虚线长度同单位。</summary>
/// <param name="Shade">填充色的明暗系数。</param>
public sealed record PosePolygon(IReadOnlyList<Vector2> Points, PoseColor Fill, float Shade = 1,
    PoseColor Stroke = PoseColor.None, float StrokeWidth = 0, bool Closed = true, float Dash = 0, float DashGap = 0);

/// <summary>
/// 手动 48 点示意图的几何：姿态取自 <see cref="ManualPoses"/>，视角与画法同打印版指导图。
/// 由远到近依次绘制；朝向远处的箭头会被探头挡住，再以虚线补画。
/// </summary>
public static class ProbePoseScene
{
    private const float Radius = 1.42f;                    // 地面圆盘半径
    private const double Elevation = 32 * Math.PI / 180;   // 俯视角
    private const double Turn = 14 * Math.PI / 180;        // 观察者略偏一侧，避免正对平面
    private static readonly float SinE = (float)Math.Sin(Elevation), CosE = (float)Math.Cos(Elevation);
    private static readonly float SinT = (float)Math.Sin(Turn), CosT = (float)Math.Cos(Turn);
    private static readonly Vector3 View = new(SinT * CosE, -CosT * CosE, SinE);   // 从物体指向观察者
    private static readonly Vector3 Light = new(-.45f, -.45f, .77f);

    /// <summary>画面范围（左、上、宽、高）；同一外形的各点相同，换点时探头不跳动。</summary>
    public static (float X, float Y, float Width, float Height) Bounds(ProbeShape shape) =>
        shape == ProbeShape.Rod ? (-2, -2.1f, 4, 3.15f) : (-1.9f, -1.75f, 3.8f, 2.8f);

    public static IReadOnlyList<PosePolygon> Build(ProbeShape shape, int point)
    {
        int face = ManualPoses.FaceOf(point), column = point % ManualPoses.HeadingCount;
        double heading = ManualPoses.HeadingOf(point);
        var direction = ManualPoses.Direction(heading);
        var (head, side) = ManualPoses.At(face, heading);
        bool upright = face < 2;

        var scene = new List<PosePolygon>();
        AddGround(scene);
        if (!upright && Vector3.Dot(direction, View) > .1f)
        {
            // 指向近处：箭头画在探头前面，从头部外侧开始。
            AddProbe(scene, shape, head, side);
            AddArrow(scene, direction, Radius, shape switch { ProbeShape.Cube => .6f, ProbeShape.Cylinder => .68f, _ => 1.14f });
            return scene;
        }
        bool pointsAway = column is 0 or 7;
        AddArrow(scene, direction, shape == ProbeShape.Rod && !upright && pointsAway ? 1.78f : Radius, 0);
        AddProbe(scene, shape, head, side);
        bool hidden = shape switch
        {
            ProbeShape.Rod => false,
            ProbeShape.Cylinder when upright => column == 0,
            _ => pointsAway,
        };
        if (hidden) AddArrow(scene, direction, Radius * 1.03f, column == 0 ? .85f : 1.05f, ghost: true);
        return scene;
    }

    private static Vector2 Project(Vector3 p)
    {
        float x = p.X * CosT + p.Y * SinT, y = -p.X * SinT + p.Y * CosT;
        return new Vector2(x, -(y * SinE + p.Z * CosE));
    }

    private static Vector2[] Project(IEnumerable<Vector3> points) => points.Select(Project).ToArray();

    private static void AddGround(List<PosePolygon> scene)
    {
        scene.Add(new PosePolygon(Project(Enumerable.Range(0, 72).Select(i => Radius * ManualPoses.Direction(i * 5))),
            PoseColor.Ground, Stroke: PoseColor.GroundLine, StrokeWidth: .02f));
        for (int i = 0; i < 4; i++)
        {
            var d = Radius * ManualPoses.Direction(i * 45);
            scene.Add(new PosePolygon(Project([-d, d]), PoseColor.None, Stroke: PoseColor.GroundLine, StrokeWidth: .02f, Closed: false));
        }
    }

    private static void AddArrow(List<PosePolygon> scene, Vector3 direction, float length, float start, bool ghost = false)
    {
        var right = Vector3.Cross(direction, Vector3.UnitZ);
        float w = ghost ? .10f : .045f, d = ghost ? .27f : .17f;
        var points = Project(new[]
        {
            (start, w), (length * .94f, w), (length * .94f, d), (length * 1.24f, 0), (length * .94f, -d), (length * .94f, -w), (start, -w),
        }.Select(p => direction * p.Item1 + right * p.Item2));
        if (!ghost) { scene.Add(new PosePolygon(points, PoseColor.Arrow)); return; }
        scene.Add(new PosePolygon(points, PoseColor.ArrowSoft, Stroke: PoseColor.Halo, StrokeWidth: .12f));
        scene.Add(new PosePolygon(points, PoseColor.None, Stroke: PoseColor.Arrow, StrokeWidth: .05f, Dash: .13f, DashGap: .055f));
    }

    private static void AddProbe(List<PosePolygon> scene, ProbeShape shape, Vector3 head, Vector3 side)
    {
        bool upright = Math.Abs(head.Z) > .5f;
        if (shape != ProbeShape.Rod)
        {
            // 圆柱的直径（1.28）与长度（1.32）基本相同。
            bool cube = shape == ProbeShape.Cube;
            float r = cube ? .58f : .64f, h = cube ? .58f : .66f, cut = h - .34f * (cube ? h : .8f);
            var body = new Prism(new Vector3(0, 0, upright ? h : r), head, side, -h, h, r, cube ? 4 : 48);
            body.Draw(scene, [(-h, cut, PoseColor.Body), (cut, h, PoseColor.Head)]);
            body.DrawMark(scene, -h * .72f, cut - .08f);
            return;
        }
        // 梯度杆：两端各一个探头，中间细杆；先画离观察者远的一端。
        const float half = 1.12f, radius = .23f, probe = .56f;
        var center = new Vector3(0, 0, upright ? half : radius);
        Prism[] parts =
        [
            new(center, head, side, -half, -half + probe, radius, 36),
            new(center, head, side, -half + probe, half - probe, .085f, 20),
            new(center, head, side, half - probe, half, radius, 36),
        ];
        PoseColor[] colors = [PoseColor.Body, PoseColor.Rod, PoseColor.Head];
        foreach (int i in Vector3.Dot(head, View) >= 0 ? new[] { 0, 1, 2 } : [2, 1, 0])
        {
            parts[i].Draw(scene, [(parts[i].From, parts[i].To, colors[i])]);
            if (i != 1) parts[i].DrawMark(scene, parts[i].From + .08f, parts[i].To - .08f);
        }
    }

    /// <summary>沿头方向的柱体，侧标在 <paramref name="Side"/> 一侧；4 条边为方块，边数多时为圆柱。</summary>
    private sealed record Prism(Vector3 Center, Vector3 Head, Vector3 Side, float From, float To, float Radius, int Sides)
    {
        private readonly Vector3 _third = Vector3.Cross(Head, Side);
        private bool IsBox => Sides == 4;

        private Vector3 At(float along, float side, float third) => Center + Head * along + Side * side + _third * third;

        private Vector3[] Ring(float along) => IsBox
            ? [At(along, Radius, -Radius), At(along, Radius, Radius), At(along, -Radius, Radius), At(along, -Radius, -Radius)]
            : Enumerable.Range(0, Sides).Select(i => OnSurface(along, 2 * MathF.PI * (i - .5f) / Sides)).ToArray();

        private Vector3 OnSurface(float along, float angle) => At(along, Radius * MathF.Cos(angle), Radius * MathF.Sin(angle));

        public void Draw(List<PosePolygon> scene, (float From, float To, PoseColor Color)[] segments)
        {
            foreach (var (from, to, color) in segments)
            {
                Vector3[] a = Ring(from), b = Ring(to);
                for (int i = 0; i < Sides; i++)
                {
                    float angle = 2 * MathF.PI * i / Sides;
                    var normal = Side * MathF.Cos(angle) + _third * MathF.Sin(angle);
                    if (Vector3.Dot(normal, View) <= 1e-6f) continue;
                    int j = (i + 1) % Sides;
                    // 圆柱的小面用自身颜色描边，避免相邻面之间露出细缝。
                    scene.Add(new PosePolygon(Project([a[i], a[j], b[j], b[i]]), color, Shade(normal),
                        IsBox ? PoseColor.Outline : color, IsBox ? .022f : .012f));
                }
            }
            foreach (var (along, normal, color) in new[] { (From, -Head, segments[0].Color), (To, Head, segments[^1].Color) })
                if (Vector3.Dot(normal, View) > 1e-6f)
                    scene.Add(new PosePolygon(Project(Ring(along)), color, Shade(normal), PoseColor.Outline, .022f));
            scene.Add(new PosePolygon(Hull(Project(Ring(From).Concat(Ring(To)))), PoseColor.None, Stroke: PoseColor.Outline, StrokeWidth: .034f));
        }

        /// <summary>侧标：看得见画实心，在背面画虚线框。</summary>
        public void DrawMark(List<PosePolygon> scene, float from, float to)
        {
            float w = Radius * .42f;
            var arc = Enumerable.Range(-2, 5).Select(i => i * 13 * MathF.PI / 180).ToArray();
            var points = Project(IsBox
                ? [At(from, Radius, -w), At(from, Radius, w), At(to, Radius, w), At(to, Radius, -w)]
                : arc.Select(t => OnSurface(from, t)).Concat(arc.Reverse().Select(t => OnSurface(to, t))));
            scene.Add(Vector3.Dot(Side, View) > 1e-6f
                ? new PosePolygon(points, PoseColor.Side, Stroke: PoseColor.Halo, StrokeWidth: .02f)
                : new PosePolygon(points, PoseColor.None, Stroke: PoseColor.Side, StrokeWidth: .045f, Dash: .11f, DashGap: .08f));
        }

        private static float Shade(Vector3 normal) => .74f + .26f * Math.Max(0, Vector3.Dot(normal, Light));
    }

    /// <summary>凸包：柱体的外轮廓。</summary>
    private static Vector2[] Hull(IEnumerable<Vector2> points)
    {
        var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        static List<Vector2> Half(IEnumerable<Vector2> ordered)
        {
            var chain = new List<Vector2>();
            foreach (var p in ordered)
            {
                while (chain.Count > 1)
                {
                    Vector2 u = chain[^1] - chain[^2], v = p - chain[^2];
                    if (u.X * v.Y - u.Y * v.X > 0) break;
                    chain.RemoveAt(chain.Count - 1);
                }
                chain.Add(p);
            }
            chain.RemoveAt(chain.Count - 1);
            return chain;
        }
        return [.. Half(sorted), .. Half(sorted.Reverse())];
    }
}
