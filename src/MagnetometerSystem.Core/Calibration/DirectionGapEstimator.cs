namespace MagnetometerSystem.Core.Calibration;

/// <summary>样本方位的最大空缺：离最近样本方向最远的方向（单位向量），以及它到最近样本方向的夹角（度）。</summary>
public sealed record DirectionGap(double Degrees, double[] Direction);

/// <summary>
/// 以原点为中心，在球面上取均匀分布的方向逐一检查，求“任意方向到最近样本方向的最大夹角”。
/// 用于发现样本集中在一侧（只转了半个球面、只在一个小锥角内转动）；空缺较小的情况，例如只漏转一个面，不能据此可靠发现。
/// </summary>
public static class DirectionGapEstimator
{
    /// <summary>检查方向数。相邻方向间隔约 2°，结果最多偏小约 1–2°。</summary>
    private const int ProbeCount = 10_000;

    private static readonly double[][] Probes = CreateProbes();

    /// <summary>只看每个样本的前 3 个值；零向量和非有限值不参与，没有可用方向时返回 null。</summary>
    public static DirectionGap? Estimate(IReadOnlyList<double[]> samples)
    {
        var directions = new List<double[]>(samples.Count);
        foreach (var s in samples)
        {
            double r = Math.Sqrt(s[0] * s[0] + s[1] * s[1] + s[2] * s[2]);
            if (double.IsFinite(r) && r > 0) directions.Add([s[0] / r, s[1] / r, s[2] / r]);
        }
        if (directions.Count == 0) return null;

        double smallestCosine = double.PositiveInfinity;
        double[] farthest = Probes[0];
        foreach (var probe in Probes)
        {
            double nearest = -1;
            foreach (var d in directions)
                nearest = Math.Max(nearest, probe[0] * d[0] + probe[1] * d[1] + probe[2] * d[2]);
            if (nearest < smallestCosine)
            {
                smallestCosine = nearest;
                farthest = probe;
            }
        }
        return new DirectionGap(Math.Acos(Math.Clamp(smallestCosine, -1, 1)) * 180 / Math.PI, [.. farthest]);
    }

    /// <summary>黄金角螺旋：高度等间隔，球面上近似均匀。</summary>
    private static double[][] CreateProbes()
    {
        var probes = new double[ProbeCount][];
        for (int i = 0; i < ProbeCount; i++)
        {
            double z = 1 - 2 * (i + 0.5) / ProbeCount, r = Math.Sqrt(1 - z * z), phi = i * Math.PI * (3 - Math.Sqrt(5));
            probes[i] = [r * Math.Cos(phi), r * Math.Sin(phi), z];
        }
        return probes;
    }
}
