using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Calibration;

/// <summary>探头 1 减探头 2 的三轴差及其模，均为 nT。</summary>
public sealed record ProbeDifference(double X, double Y, double Z)
{
    public double Magnitude => Math.Sqrt(X * X + Y * Y + Z * Z);
    public bool Exceeded => Magnitude >= JointAlignment.LimitNt;
}

/// <summary>
/// 原点号从 1 开始，所有总场和差值均为 nT。Corrected 仅含各自内参，AlignedSecond 另含刚体对齐。
/// IsValid 表示是否进入共同拟合。超限点仍参与统计，不能在验收时二次剔除。
/// </summary>
public sealed record DualProbePoint(int Number, bool IsValid, string Reason, double? RawFirst, double? RawSecond)
{
    public double? CorrectedFirst { get; init; }
    public double? CorrectedSecond { get; init; }
    public double? AlignedSecond { get; init; }
    public ProbeDifference? Before { get; init; }
    public ProbeDifference? After { get; init; }
    public bool IsAbnormal => !IsValid || After?.Exceeded == true;
}

/// <summary>总场的总体标准差（nT），全点按各探头可用数据统计，有效点严格取两路交集。</summary>
public sealed record ProbeSigma(double RawAll, double RawValid, double CorrectedAll, double CorrectedValid)
{
    internal static ProbeSigma From(IReadOnlyList<DualProbePoint> all, IReadOnlyList<DualProbePoint> valid,
        Func<DualProbePoint, double?> raw, Func<DualProbePoint, double?> corrected) =>
        new(Sigma(all, raw), Sigma(valid, raw), Sigma(all, corrected), Sigma(valid, corrected));

    private static double Sigma(IReadOnlyList<DualProbePoint> points, Func<DualProbePoint, double?> field)
    {
        var values = points.Select(field).Where(v => v.HasValue).Select(v => v!.Value);
        double mean = values.Average();
        double sigma = Math.Sqrt(values.Average(v => (v - mean) * (v - mean)));
        if (!double.IsFinite(sigma)) throw new ArithmeticException("总场标准差超出有限数值范围。");
        return sigma;
    }
}

/// <summary>矢量差模的均值、最大值（nT）、超限点数和实际可比较点数。</summary>
public sealed record DifferenceStats(double Mean, double Maximum, int Exceeded, int Count)
{
    internal static DifferenceStats From(IReadOnlyList<DualProbePoint> points, Func<DualProbePoint, ProbeDifference?> select)
    {
        int count = 0, exceeded = 0;
        double sum = 0, maximum = 0;
        foreach (var p in points)
        {
            if (select(p) is not { } difference) continue;
            double magnitude = difference.Magnitude;
            count++;
            sum += magnitude;
            maximum = Math.Max(maximum, magnitude);
            if (difference.Exceeded) exceeded++;
        }
        if (count == 0) throw new ArgumentException("没有可比较的矢量差。");
        return new(sum / count, maximum, exceeded, count);
    }
}

/// <summary>拟合有解不等于通过验收。参考场、两路内参和平移沿用输入单位，统计量统一用 nT。</summary>
public sealed record DualProbeResult
{
    public string ErrorMessage { get; init; } = "";
    public string PointNumberNotice { get; init; } = "";
    public OrthogonalityResult First { get; init; } = new();
    public OrthogonalityResult Second { get; init; } = new();
    public JointAlignment? Alignment { get; init; }
    public double ReferenceField { get; init; }
    public IReadOnlyList<DualProbePoint> Points { get; init; } = [];
    public int TotalCount => Points.Count;
    public int ValidCount { get; init; }
    public ProbeSigma FirstSigma { get; init; } = new(0, 0, 0, 0);
    public ProbeSigma SecondSigma { get; init; } = new(0, 0, 0, 0);
    public DifferenceStats BeforeAll { get; init; } = new(0, 0, 0, 0);
    public DifferenceStats BeforeValid { get; init; } = new(0, 0, 0, 0);
    public DifferenceStats AfterAll { get; init; } = new(0, 0, 0, 0);
    public DifferenceStats AfterValid { get; init; } = new(0, 0, 0, 0);
    public bool Success => Alignment != null;
    public bool ValidPassed => Success && AfterValid.Count == ValidCount && AfterValid.Maximum < JointAlignment.LimitNt;
    public bool BatchPassed => ValidPassed && ValidCount == TotalCount && AfterAll.Count == TotalCount
        && AfterAll.Maximum < JointAlignment.LimitNt;
}
