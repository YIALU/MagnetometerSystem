using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Calibration;

public class CalibrationDataValidation
{
    /// <summary>
    /// 所有检查项均为警告性质，不阻止后续操作。
    /// IsValid 仅在完全无数据时为 false。
    /// </summary>
    public bool IsValid { get; set; } = true;
    public List<string> Warnings { get; set; } = new();

    // 统计信息
    public double MeanTotalField { get; set; }
    public double TotalFieldStdDev { get; set; }
    public double TotalFieldCoeffOfVariation { get; set; }  // StdDev/Mean
    public int SampleCount { get; set; }
    public int RejectedCount { get; set; }  // 突变点数量
    public double SphericityCoverage { get; set; }  // 0~1
}

public static class CalibrationDataValidator
{
    // 地磁场合理范围 (nT)
    private const double MinFieldStrength = 20000;  // 留余量
    private const double MaxFieldStrength = 70000;

    // 总场变异系数阈值
    private const double MaxCoefficientOfVariation = 0.05;  // 5%

    // 相邻样本突变阈值
    private const double MaxJumpRatio = 0.10;  // 10%

    // 建议最小样本数
    private const int RecommendedMinSampleCount = 200;

    // 建议最小球面覆盖度
    private const double RecommendedMinCoverage = 0.3;  // 30%

    // 手动批次：任意方向到最近样本方向的最大夹角超过此值时提醒方位集中。
    // 模拟参考：6 面 × 8 方向（磁倾角 20°–75°、手摆偏差 10°、少 5 点）为 27°–49°，只转上半球约 87°。
    private const double MaxManualDirectionGap = 60;  // 度

    /// <summary>   
    /// 验证采集数据的合理性。
    /// 所有检查项均为警告，不阻止用户继续操作。
    /// 用户可能只需要部分旋转时段的数据，或从外部导入已筛选的数据。
    /// </summary>
    public static CalibrationDataValidation Validate(List<double[]> data, string unit = "nT") =>
        Validate(data, unit, suggestMoreSamples: true);

    private static CalibrationDataValidation Validate(List<double[]> data, string unit, bool suggestMoreSamples)
    {
        var result = new CalibrationDataValidation();
        result.SampleCount = data.Count;

        if (data.Count == 0)
        {
            result.IsValid = false;
            result.Warnings.Add("无数据");
            return result;
        }

        // 总场不是有限值的样本不参与下面的统计：一个 NaN 就会让均值等全部失效，看上去却像“没有问题”。
        // 剔除规则不变，遇到这种样本会整批判为无效，所以要明确提示。
        data = data.Where(d => double.IsFinite(Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]))).ToList();
        if (data.Count < result.SampleCount)
        {
            result.Warnings.Add($"有 {result.SampleCount - data.Count} 个样本含 NaN 或无穷大，未计入以下统计；带着这些样本计算会失败，请重录或重新采集");
            if (data.Count == 0) return result;
        }

        // 1. 样本数量检查（仅警告）
        if (suggestMoreSamples && data.Count < RecommendedMinSampleCount)
        {
            result.Warnings.Add($"样本数量较少：当前 {data.Count} 个，建议至少 {RecommendedMinSampleCount} 个以获得更好的校正效果");
        }

        // 2. 计算总场
        var totalFields = new double[data.Count];
        for (int i = 0; i < data.Count; i++)
        {
            totalFields[i] = Math.Sqrt(data[i][0] * data[i][0] + data[i][1] * data[i][1] + data[i][2] * data[i][2]);
        }

        double mean = totalFields.Average();
        double stdDev = Math.Sqrt(totalFields.Select(v => (v - mean) * (v - mean)).Average());
        double cv = mean > 0 ? stdDev / mean : 0;

        result.MeanTotalField = mean;
        result.TotalFieldStdDev = stdDev;
        result.TotalFieldCoeffOfVariation = cv;

        // 3. 总场范围检查（仅警告）
        var canonicalUnit = OrthogonalityParams.CanonicalUnit(unit);
        var scaleToNt = canonicalUnit switch { "nT" => 1d, "uT" => 1e3, "mT" => 1e6, "T" => 1e9, _ => double.NaN };
        if (!double.IsFinite(scaleToNt)) result.Warnings.Add("数据单位未知，无法核对典型地磁场范围");
        else if (mean * scaleToNt < MinFieldStrength || mean * scaleToNt > MaxFieldStrength)
        {
            result.Warnings.Add($"平均总场 {mean:G6} {canonicalUnit} 超出典型地磁场范围 ({MinFieldStrength}~{MaxFieldStrength} nT)，请确认传感器单位和环境");
        }

        // 4. 总场一致性检查（变异系数）
        if (cv > MaxCoefficientOfVariation)
        {
            result.Warnings.Add($"总场变异系数 {cv:P1} 偏大（建议 <{MaxCoefficientOfVariation:P0}），环境磁场可能不稳定");
        }

        // 5. 突变检测
        int jumpCount = 0;
        for (int i = 1; i < totalFields.Length; i++)
        {
            if (totalFields[i - 1] > 0)
            {
                double jump = Math.Abs(totalFields[i] - totalFields[i - 1]) / totalFields[i - 1];
                if (jump > MaxJumpRatio)
                    jumpCount++;
            }
        }
        result.RejectedCount = jumpCount;
        if (jumpCount > data.Count * 0.05)  // 超过5%的点有突变
        {
            result.Warnings.Add($"检测到 {jumpCount} 个突变点（相邻样本总场跳变 >{MaxJumpRatio:P0}），建议检查环境或筛选数据");
        }

        // 6. 球面覆盖度检查
        int latBins = 12, lonBins = 6;
        var covered = new bool[latBins, lonBins];
        foreach (var d in data)
        {
            double r = Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]);
            if (r < 1e-10) continue;
            double theta = Math.Acos(Math.Clamp(d[2] / r, -1, 1));  // 0~PI
            double phi = Math.Atan2(d[1], d[0]) + Math.PI;  // 0~2PI
            int latIdx = Math.Clamp((int)(theta / Math.PI * latBins), 0, latBins - 1);
            int lonIdx = Math.Clamp((int)(phi / (2 * Math.PI) * lonBins), 0, lonBins - 1);
            covered[latIdx, lonIdx] = true;
        }
        int totalBins = latBins * lonBins;
        int coveredCount = 0;
        for (int i = 0; i < latBins; i++)
            for (int j = 0; j < lonBins; j++)
                if (covered[i, j]) coveredCount++;
        result.SphericityCoverage = (double)coveredCount / totalBins;

        if (result.SphericityCoverage < RecommendedMinCoverage)
        {
            result.Warnings.Add($"球面覆盖度 {result.SphericityCoverage:P0} 较低（建议 ≥{RecommendedMinCoverage:P0}），旋转角度越大校正效果越好");
        }

        return result;
    }

    /// <summary>
    /// 校验一批拟合样本。手动逐点记录的批次点数本来就少，不建议 200 个样本，改为检查方位是否集中；双三轴逐组检查。
    /// 其他来源与按第一组样本校验相同。
    /// </summary>
    public static CalibrationDataValidation Validate(CalibrationSamples samples, bool joint = false)
    {
        if (joint)
        {
            // 预览不改变原行位置，也不对拟合输入重复筛选。缺测的行在联合结果中单独报告。
            static bool Finite(double[] row) => row is { Length: 3 }
                && double.IsFinite(Math.Sqrt(row[0] * row[0] + row[1] * row[1] + row[2] * row[2]));
            var complete = samples.First.Zip(samples.Second)
                .Where(pair => Finite(pair.First) && Finite(pair.Second)).ToArray();
            var preview = Validate(samples with
            {
                First = complete.Select(p => p.First).ToList(),
                Second = complete.Select(p => p.Second).ToList(),
                PointNumbers = null
            });
            int missing = Math.Max(samples.First.Count, samples.Second.Count) - complete.Length;
            if (missing > 0) preview.Warnings.Insert(0, $"有 {missing} 对样本缺测或含非有限值，保留原点号并排除出联合拟合，请复测。");
            return preview;
        }
        var result = Validate(samples.First, samples.Unit, suggestMoreSamples: !samples.ManualPoints);
        if (!samples.ManualPoints || !result.IsValid) return result;

        bool dual = samples.ChannelCount == 6;
        AddDirectionWarning(result, samples.First, dual ? "第一组" : "");
        if (dual) AddDirectionWarning(result, samples.Second, "第二组");
        return result;
    }

    /// <summary>参与拟合的样本方位集中时增加一条警告，说明缺哪一侧。</summary>
    private static void AddDirectionWarning(CalibrationDataValidation result, List<double[]> data, string group)
    {
        if (DirectionGapEstimator.Estimate(RemoveOutliers(data)) is not { } gap)
        {
            result.Warnings.Add($"{group}没有可用于检查方位的样本");
            return;
        }
        if (gap.Degrees <= MaxManualDirectionGap) return;
        result.Warnings.Add($"{group}方位覆盖不足：有方向与最近样本相差约 {gap.Degrees:F0}°（建议不超过 {MaxManualDirectionGap:F0}°），"
            + $"缺少磁场朝向传感器 {DescribeSide(gap.Direction)} 一侧的样本，建议补采这一侧或继续换面采集");
    }

    /// <summary>方向所在的一侧，例如“-Z”；偏向棱或角时列出多个轴，例如“+X-Z”。</summary>
    private static string DescribeSide(double[] direction) => string.Concat(
        direction.Select((v, i) => Math.Abs(v) >= 0.5 ? (v > 0 ? "+" : "-") + "XYZ"[i] : ""));

    /// <summary>
    /// 剔除总场偏离均值超过 3 倍标准差的异常点
    /// </summary>
    public static List<double[]> RemoveOutliers(List<double[]> data)
    {
        if (data.Count < 10) return data;

        var totalFields = new double[data.Count];
        for (int i = 0; i < data.Count; i++)
        {
            totalFields[i] = Math.Sqrt(data[i][0] * data[i][0] + data[i][1] * data[i][1] + data[i][2] * data[i][2]);
        }

        var (mean, threshold) = FieldLimits(totalFields);

        var filtered = new List<double[]>();
        for (int i = 0; i < data.Count; i++)
        {
            if (Math.Abs(totalFields[i] - mean) <= threshold)
            {
                filtered.Add(data[i]);
            }
        }

        return filtered;
    }

    /// <summary>现有单次 3σ 规则。联合拟合也用此判据，但按原行保留筛选原因，不能分别压缩两路数据。</summary>
    internal static (double Mean, double Threshold) FieldLimits(double[] totalFields)
    {
        if (totalFields.Length < 10) return (0, double.PositiveInfinity);
        double mean = totalFields.Average();
        double stdDev = Math.Sqrt(totalFields.Average(v => (v - mean) * (v - mean)));
        return (mean, 3.0 * stdDev);
    }
}
