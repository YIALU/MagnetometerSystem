using System.Numerics;

namespace MagnetometerSystem.Core.Calibration;

public enum ManualGuideStage
{
    /// <summary>不能给出提示，只显示示意图；<see cref="ManualGuidance.Text"/> 说明原因。</summary>
    DrawingOnly,
    /// <summary>等待新读数。</summary>
    Waiting,
    /// <summary>还停在上一次记录的姿态，需要先换面或转动。</summary>
    ChangeFace,
    /// <summary>读数与当前面明显不符，只作提醒。</summary>
    Mismatch,
    /// <summary>还要转动。</summary>
    Turn,
    /// <summary>已到位（或起始方向任意），等待停稳。</summary>
    HoldStill,
    /// <summary>已停稳，可以记录。</summary>
    Ready,
    /// <summary>没有当前点：48 点都已记录。</summary>
    Complete,
}

/// <param name="Stage">当前处于哪一步。</param>
/// <param name="Text">给用户的提示。</param>
/// <param name="RemainingDegrees">到目标方向还要转的角度，俯视顺时针为正；没有角度提示时为 null。</param>
public sealed record ManualGuidance(ManualGuideStage Stage, string Text, double? RemainingDegrees = null);

/// <param name="Target">当前点（从 0 开始）；没有当前点时为 null。</param>
/// <param name="Recorded">已记录的点，按首次记录的顺序。</param>
/// <param name="LastPoint">最近一次记录的点。</param>
/// <param name="Recent">上一次记录或换点之后的最近几条读数（至多 <see cref="ManualPoseGuide.RequiredReadings"/> 条）：
/// 前三个值是第一组 X、Y、Z，双三轴时后三个是第二组。</param>
/// <param name="SinceLastReading">距最近一条读数到达的时间。</param>
/// <param name="Now">单调时钟，用于判断停稳持续的时间。</param>
/// <param name="Axes">头、侧标的轴对应；未设定时为 null。</param>
public sealed record ManualGuideInput(int? Target, IReadOnlyList<RecordedManualPoint> Recorded, int? LastPoint,
    IReadOnlyList<double[]> Recent, TimeSpan SinceLastReading, TimeSpan Now, ProbeAxes? Axes);

/// <summary>
/// 手动 48 点的实时提示：往哪转、是否停稳、能否记录。只根据第一组三轴读数计算，只作提示，从不阻止或触发记录。
/// 同一面内以首次记录的点为基准，比较磁场水平方位得到已转角度，不需要知道北向。
/// 不是线程安全的：由界面线程定时调用。
/// </summary>
public sealed class ManualPoseGuide
{
    /// <summary>每个点需要的新读数条数，与记录时求均值的条数相同。</summary>
    public const int RequiredReadings = 10;

    // 以下阈值来自模拟，待真机数据确定。
    /// <summary>剩余角度不超过此值视为到位。待真机数据确定。</summary>
    public const double ArrivalToleranceDegrees = 10;
    /// <summary>读数方向偏离均值不超过此值视为没有转动。待真机数据确定。</summary>
    public const double SteadySpreadDegrees = 2;
    /// <summary>方向保持不变达到此时长才算停稳（高速设备的 10 条读数只有几毫秒）。待真机数据确定。</summary>
    public static readonly TimeSpan SteadyDuration = TimeSpan.FromSeconds(0.5);
    /// <summary>磁场方向相对上一次记录的变化小于此值视为原地没动。待真机数据确定。</summary>
    public const double MinMoveDegrees = 10;
    /// <summary>水平分量占总场的最小比例（约为磁倾角 70°）；再小则倾斜造成的角度误差接近半格。待真机数据确定。</summary>
    public const double MinHorizontalFraction = 0.34;
    /// <summary>磁场仰角与已记录的点相差超过此值时提醒姿态可能不符。待真机数据确定。</summary>
    public const double MismatchDegrees = 25;
    /// <summary>超过此时间没有新读数视为中断。待真机数据确定。</summary>
    public static readonly TimeSpan ReadingTimeout = TimeSpan.FromSeconds(5);

    private const double RoundingDegrees = 5;

    private Vector3? _steadyDirection;
    private TimeSpan _steadySince;

    /// <summary>开始采集、记录或换点之后调用：重新观察是否停稳。</summary>
    public void Restart() => _steadyDirection = null;

    public ManualGuidance Evaluate(ManualGuideInput input)
    {
        if (input.Target is not { } target)
        {
            Restart();
            return new(ManualGuideStage.Complete, $"{ManualPoses.Count} 点都已记录；要重录某一点，先在格子里选中它");
        }
        if (input.Axes is not { } axes) return DrawingOnly("未设定“头”“侧”对应的轴，只显示示意图，不提示角度");
        if (input.SinceLastReading > ReadingTimeout) return DrawingOnly("读数中断，只显示示意图；请检查连接");
        if (input.Recent.Count == 0)
        {
            Restart();
            return new(ManualGuideStage.Waiting, "等待新读数");
        }

        var directions = new List<Vector3>(input.Recent.Count);
        foreach (var reading in input.Recent)
        {
            if (!reading.All(double.IsFinite) || Normalize(reading) is not { } direction)
                return DrawingOnly("读数含无效数值，只显示示意图");
            directions.Add(direction);
        }

        bool steady = UpdateSteady(directions, input.Now);
        int face = ManualPoses.FaceOf(target);
        var latest = directions[^1];
        var recorded = input.Recorded.Select(r => (r.Point, Direction: Normalize(r.Sample))).Where(r => r.Direction != null)
            .Select(r => (r.Point, Direction: r.Direction!.Value)).ToArray();
        var others = recorded.Where(r => r.Point != target).ToArray();
        var world = axes.ToWorld(latest, face);

        // 重录刚记录的那一点时可以不动；其余情况下方向没有变化就是还停在上一个姿态。
        var last = others.Where(r => r.Point == input.LastPoint).Select(r => ((int Point, Vector3 Direction)?)r).FirstOrDefault();
        if (last is { } previous && ManualPoses.FaceOf(previous.Point) != face && Angle(previous.Direction, latest) < MinMoveDegrees)
            return new(ManualGuideStage.ChangeFace, $"请先换到“{ManualPoses.Faces[face].Name}”这一面");

        // 磁场的仰角不随水平转动改变，各面都应相同；明显不同只能说明姿态或轴设定可能不对，不能据此认出是哪个面。
        if (others.Length > 0)
        {
            var elevations = others.Select(r => Elevation(axes.ToWorld(r.Direction, ManualPoses.FaceOf(r.Point)))).Order().ToArray();
            if (Math.Abs(Elevation(world) - elevations[elevations.Length / 2]) > MismatchDegrees)
                return new(ManualGuideStage.Mismatch, "姿态可能不符：请对照示意图；若摆放无误，请检查头、侧的轴设定");
        }

        if (Horizontal(world) < MinHorizontalFraction) return TooSteep();
        double? remaining = null;
        if (others.Where(r => ManualPoses.FaceOf(r.Point) == face).Select(r => ((int Point, Vector3 Direction)?)r).FirstOrDefault() is { } anchor)
        {
            var reference = axes.ToWorld(anchor.Direction, face);
            if (Horizontal(reference) < MinHorizontalFraction) return TooSteep();
            double heading = ManualPoses.HeadingOf(anchor.Point) + Azimuth(reference) - Azimuth(world);
            remaining = Math.IEEERemainder(ManualPoses.HeadingOf(target) - heading, 360);
            if (Math.Abs(remaining.Value) > ArrivalToleranceDegrees)
            {
                double rounded = Math.Round(Math.Abs(remaining.Value) / RoundingDegrees) * RoundingDegrees;
                bool clockwise = remaining > 0 || rounded >= 180;   // 差半圈时两边一样远，固定一个方向，避免来回跳
                return new(ManualGuideStage.Turn, $"再{(clockwise ? "顺" : "逆")}时针转约 {rounded:0}°", remaining);
            }
        }

        if (steady) return new(ManualGuideStage.Ready, "可以记录", remaining);
        string progress = $"（{directions.Count}/{RequiredReadings}）";
        return new(ManualGuideStage.HoldStill,
            (remaining == null ? "起始方向任意，停稳后记录" : "已到位，请停稳") + progress, remaining);
    }

    private ManualGuidance DrawingOnly(string reason)
    {
        Restart();
        return new(ManualGuideStage.DrawingOnly, reason);
    }

    private ManualGuidance TooSteep() => DrawingOnly("磁场水平分量太小（磁倾角过大），角度不可靠，只显示示意图");

    /// <summary>10 条新读数方向一致，且这个方向已保持 <see cref="SteadyDuration"/>。</summary>
    private bool UpdateSteady(List<Vector3> directions, TimeSpan now)
    {
        if (directions.Count < RequiredReadings) { Restart(); return false; }
        var mean = Vector3.Zero;
        foreach (var d in directions) mean += d;
        // 方向一致时和向量的长度约等于条数；互相抵消时接近零，与它的夹角没有意义（零向量算出的夹角是 0°）。
        if (mean.Length() < directions.Count / 2f) { Restart(); return false; }
        if (directions.Any(d => Angle(d, mean) > SteadySpreadDegrees)) { Restart(); return false; }
        if (_steadyDirection is not { } since || Angle(since, mean) > SteadySpreadDegrees)
        {
            _steadyDirection = mean;
            _steadySince = now;
        }
        return now - _steadySince >= SteadyDuration;
    }

    /// <summary>前三个值的方向；非有限值或零向量返回 null。</summary>
    private static Vector3? Normalize(double[] v)
    {
        double r = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
        return double.IsFinite(r) && r > 0 ? new Vector3((float)(v[0] / r), (float)(v[1] / r), (float)(v[2] / r)) : null;
    }

    private static double Angle(Vector3 a, Vector3 b) => Degrees(Math.Atan2(Vector3.Cross(a, b).Length(), Vector3.Dot(a, b)));
    private static double Elevation(Vector3 world) => Degrees(Math.Atan2(world.Z, Horizontal(world)));
    private static double Horizontal(Vector3 world) => Math.Sqrt(world.X * world.X + world.Y * world.Y);
    /// <summary>水平方位，俯视顺时针为正，0° 指向远处。</summary>
    private static double Azimuth(Vector3 world) => Degrees(Math.Atan2(world.X, world.Y));
    private static double Degrees(double radians) => radians * 180 / Math.PI;
}
