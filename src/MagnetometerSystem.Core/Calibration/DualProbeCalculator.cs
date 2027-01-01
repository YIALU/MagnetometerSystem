using MagnetometerSystem.Core.Models;
using MathNet.Numerics.LinearAlgebra;

namespace MagnetometerSystem.Core.Calibration;

/// <summary>只对同一时刻的两组三轴做联合校正。筛选保持原点号，拟合和刚体对齐使用同一批有效对。</summary>
public static class DualProbeCalculator
{
    private sealed record Sample(double[]? Vector, double? Field, string Reason);
    private sealed record Pair(DualProbePoint Point, double[]? First, double[]? Second);

    /// <param name="samples">两组逐行同步的样本。缺失的一侧须保留空行占位。</param>
    /// <param name="referenceField">两路共用的正参考场（输入单位），留空取共同有效对两路原始总场的均值。</param>
    public static DualProbeResult Calculate(CalibrationSamples samples, double? referenceField = null)
    {
        var result = new DualProbeResult();
        try
        {
            double toNt = OrthogonalityParams.CanonicalUnit(samples.Unit) switch
            {
                "nT" => 1, "uT" => 1e3, "mT" => 1e6, "T" => 1e9,
                _ => throw new ArgumentException("联合校正需要明确且一致的磁场单位。")
            };
            var pairs = ScreenPairs(samples, toNt);
            var valid = pairs.Where(p => p.Point.IsValid).ToArray();
            result = result with
            {
                Points = pairs.Select(p => p.Point).ToArray(), ValidCount = valid.Length,
                PointNumberNotice = samples.ManualPoints || samples.PointNumbers == null
                    ? "" : CalibrationSamples.DescribeExternalGaps(pairs.Select(p => p.Point.Number))
            };
            if (valid.Length < samples.MinValidSamples)
                return result with
                {
                    ErrorMessage = $"共同有效点不足，当前 {valid.Length} 对，至少需要 {samples.MinValidSamples} 对，请补采或复测。"
                };

            double field = referenceField ?? valid.Average(p =>
                (p.Point.RawFirst!.Value + p.Point.RawSecond!.Value) / (2 * toNt));
            if (field <= 0 || !double.IsFinite(field * toNt))
                return result with { ErrorMessage = "共享参考场必须是有限正数。" };

            var calculator = new OrthogonalityCalculator();
            var first = calculator.CalculatePaired(OrthoMatrixHelpers.ToMatrix(valid.Select(p => p.First!).ToArray()),
                field, samples.Unit, samples.MinValidSamples);
            if (!first.Success) return result with { ErrorMessage = "探头 1 拟合失败：" + first.ErrorMessage };
            var second = calculator.CalculatePaired(OrthoMatrixHelpers.ToMatrix(valid.Select(p => p.Second!).ToArray()),
                field, samples.Unit, samples.MinValidSamples);
            if (!second.Success) return result with { ErrorMessage = "探头 2 拟合失败：" + second.ErrorMessage };

            // 联动排除的点也用同一套解复算，以便查明全批偏差和定位复测点。
            var corrected = pairs.Select(p => new Pair(p.Point, Correct(first, p.First), Correct(second, p.Second))).ToArray();
            var common = corrected.Where(p => p.Point.IsValid).ToArray();
            var (rotation, translation) = Align(common.Select(p => p.First!).ToArray(), common.Select(p => p.Second!).ToArray());
            var alignment = new JointAlignment(second.Parameters, rotation, translation, field,
                pairs.Length, valid.Length, double.NaN);
            var points = corrected.Select(p => EvaluatePoint(p, alignment, toNt)).ToArray();
            var used = points.Where(p => p.IsValid).ToArray();
            var afterAll = DifferenceStats.From(points, p => p.After);
            return result with
            {
                First = first, Second = second, ReferenceField = field,
                Alignment = alignment with { MaximumNt = afterAll.Maximum },
                Points = points,
                FirstSigma = ProbeSigma.From(points, used, p => p.RawFirst, p => p.CorrectedFirst),
                SecondSigma = ProbeSigma.From(points, used, p => p.RawSecond, p => p.CorrectedSecond),
                BeforeAll = DifferenceStats.From(points, p => p.Before),
                BeforeValid = DifferenceStats.From(used, p => p.Before),
                AfterAll = afterAll,
                AfterValid = DifferenceStats.From(used, p => p.After)
            };
        }
        catch (Exception ex)
        {
            return result with { ErrorMessage = $"联合校正失败：{ex.Message}" };
        }
    }

    private static Pair[] ScreenPairs(CalibrationSamples samples, double toNt)
    {
        int n = samples.First.Count;
        if (samples.ChannelCount != 6 || samples.Second.Count != n)
            throw new ArgumentException("需要两组逐行同步的三轴样本，缺失数据请按原点号保留空位。");
        var numbers = samples.PointNumbers ?? Enumerable.Range(1, n).ToArray();
        const int target = OrthogonalityCalculator.ManualPointTarget;
        if (numbers.Length != n || numbers.Distinct().Count() != n ||
            numbers.Any(i => i <= 0 || (samples.ManualPoints && i > target)))
            throw new ArgumentException("原点号须逐行对应、为正且不重复，手动点号应在 1 至 48 之间。");

        var first = Screen(samples.First, toNt, "探头 1");
        var second = Screen(samples.Second, toNt, "探头 2");
        var pairs = new List<Pair>(samples.ManualPoints ? target : n);
        for (int i = 0; i < n; i++)
        {
            string reason = Combine(first[i].Reason, second[i].Reason);
            var point = new DualProbePoint(numbers[i], reason.Length == 0, reason, first[i].Field * toNt, second[i].Field * toNt);
            pairs.Add(new Pair(point, first[i].Vector, second[i].Vector));
        }
        if (samples.ManualPoints)
        {
            foreach (int missing in Enumerable.Range(1, target).Except(numbers))
                pairs.Add(new Pair(new DualProbePoint(missing, false, "姿态未采集", null, null), null, null));
        }
        return pairs.OrderBy(p => p.Point.Number).ToArray();
    }

    private static Sample[] Screen(List<double[]> data, double toNt, string probe)
    {
        Sample Inspect(double[]? v)
        {
            if (v is not { Length: 3 }) return new(null, null, probe + " 缺少三轴数据");
            double field = Norm(v);
            if (!double.IsFinite(field * toNt)) return new(null, null, probe + " 数据缺失或总场非有限");
            return new(v, field, "");
        }

        var samples = data.Select(Inspect).ToArray();
        var fields = samples.Where(s => s.Field.HasValue).Select(s => s.Field!.Value).ToArray();
        var (mean, threshold) = CalibrationDataValidator.FieldLimits(fields);
        for (int i = 0; i < samples.Length; i++)
            if (samples[i].Field is { } field && Math.Abs(field - mean) > threshold)
                samples[i] = samples[i] with { Reason = probe + " 原始总场偏离均值超过 3σ" };
        return samples;
    }

    /// <summary>最小化 Σ‖h₁ − (R h₂ + t)‖²。去质心后 H = Σ h₁ h₂ᵀ = U S Vᵀ，仅允许正旋转。</summary>
    internal static (double[] Rotation, double[] Translation) Align(IReadOnlyList<double[]> first,
        IReadOnlyList<double[]> second)
    {
        if (first.Count != second.Count || first.Count < 4)
            throw new ArgumentException("刚体对齐需要配对的三维样本。");
        static (Matrix<double> Centered, Vector<double> Mean) Center(IReadOnlyList<double[]> vectors)
        {
            if (vectors.Any(v => v is not { Length: 3 } || v.Any(x => !double.IsFinite(x))))
                throw new ArgumentException("刚体对齐需要有限的三轴分量。");
            var mean = Vector<double>.Build.Dense(3, j => vectors.Average(v => v[j]));
            return (Matrix<double>.Build.Dense(vectors.Count, 3, (i, j) => vectors[i][j] - mean[j]), mean);
        }

        var (x, mean1) = Center(first);
        var (y, mean2) = Center(second);
        var h = x.TransposeThisAndMultiply(y);
        if (h.Enumerate().Any(v => !double.IsFinite(v))) throw new ArithmeticException("对齐协方差超出有限数值范围。");
        var svd = h.Svd(true);
        if (svd.S.Any(s => !double.IsFinite(s)) || svd.S[2] <= 1e-10 * svd.S[0])
            throw new ArgumentException("两探头共同姿态退化，无法稳定对齐，请补采不同方向。");
        var sign = Matrix<double>.Build.DenseIdentity(3);
        if ((svd.U * svd.VT).Determinant() < 0) sign[2, 2] = -1;
        var r = svd.U * sign * svd.VT;
        var translation = mean1 - r * mean2;
        return (r.ToRowMajorArray(), translation.ToArray());
    }

    private static double[]? Correct(OrthogonalityResult fit, double[]? v) =>
        v == null ? null : fit.Parameters.Apply(v[0], v[1], v[2]);

    private static DualProbePoint EvaluatePoint(Pair pair, JointAlignment alignment, double toNt)
    {
        ProbeDifference? Difference(double[]? second)
        {
            if (pair.First is not { } first || second == null) return null;
            var d = new ProbeDifference((first[0] - second[0]) * toNt, (first[1] - second[1]) * toNt,
                (first[2] - second[2]) * toNt);
            if (!double.IsFinite(d.Magnitude)) throw new ArithmeticException("矢量差超出有限数值范围。");
            return d;
        }

        double? Field(double[]? v)
        {
            if (v == null) return null;
            double value = Norm(v) * toNt;
            if (!double.IsFinite(value)) throw new ArithmeticException("总场超出有限数值范围。");
            return value;
        }

        var aligned = pair.Second == null ? null : alignment.Apply(pair.Second);
        var after = Difference(aligned);
        return pair.Point with
        {
            CorrectedFirst = Field(pair.First), CorrectedSecond = Field(pair.Second), AlignedSecond = Field(aligned),
            Before = Difference(pair.Second), After = after,
            Reason = after?.Exceeded == true
                ? Combine(pair.Point.Reason, $"对齐后矢量差 ≥ {JointAlignment.LimitNt} nT") : pair.Point.Reason
        };
    }

    private static double Norm(double[] v) => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
    private static string Combine(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + "；" + b;
}
