using MagnetometerSystem.Core.Calibration;

namespace MagnetometerSystem.Core.Tests;

/// <summary>手动 48 点批次：拟合门槛、点数不足提示、方位集中提醒，以及其他来源保持原门槛。</summary>
public class ManualCalibrationBatchTests
{
    private const int Manual = OrthogonalityCalculator.ManualMinSampleCount;
    private readonly OrthogonalityCalculator _calculator = new();

    /// <summary>球面上均匀分布的单位方向（黄金角）；<paramref name="zMin"/> 为 0 时只取上半球。</summary>
    private static List<double[]> Directions(int count, double zMin = -1) => Enumerable.Range(0, count).Select(i =>
    {
        double z = 1 - (1 - zMin) * (i + .5) / count, r = Math.Sqrt(1 - z * z), phi = i * Math.PI * (3 - Math.Sqrt(5));
        return new[] { r * Math.Cos(phi), r * Math.Sin(phi), z };
    }).ToList();

    private static List<double[]> Scale(List<double[]> directions, Func<int, double> field) =>
        directions.Select((d, i) => d.Select(v => v * field(i)).ToArray()).ToList();

    private static List<double[]> Sphere(int count) => Scale(Directions(count), _ => 50000);

    /// <summary>已知偏移与非正交畸变，另加 ±10 nT 内的噪声。</summary>
    private static double[] Distort(double[] v, Random noise)
    {
        double N() => (noise.NextDouble() - .5) * 20;
        return [1.02 * v[0] + .01 * v[1] + 120 + N(), .015 * v[0] + .98 * v[1] - 80 + N(), -.01 * v[1] + 1.01 * v[2] + 35 + N()];
    }

    private static CalibrationSamples Batch(List<double[]> first, List<double[]>? second = null, bool manual = true)
    {
        var set = new CalibrationSampleSet();
        set.Replace(first, second ?? [], "nT", second == null ? 3 : 6, manualPoints: manual);
        return set.Snapshot();
    }

    private OrthogonalityResult Fit(List<double[]> samples, int minimum) =>
        _calculator.Calculate(OrthoMatrixHelpers.ToMatrix(samples), unit: "nT", minSampleCount: minimum);

    /// <summary>
    /// 6 面 × 8 方向：每个面依次朝上并绕竖直轴转 8 次，磁场在传感器坐标系中的方向；带手摆偏差并随机去掉几个点。
    /// </summary>
    private static List<double[]> SixFaces(double dipDegrees, double wobbleDegrees = 0, int drop = 0, int seed = 1)
    {
        var random = new Random(seed);
        double dip = dipDegrees * Math.PI / 180;
        double[][] ups = [[0, 0, 1], [0, 0, -1], [1, 0, 0], [-1, 0, 0], [0, 1, 0], [0, -1, 0]];
        var result = new List<double[]>();
        foreach (var up in ups)
        {
            double[] a = up[2] != 0 ? [1, 0, 0] : [0, 0, 1];
            double[] b = [up[1] * a[2] - up[2] * a[1], up[2] * a[0] - up[0] * a[2], up[0] * a[1] - up[1] * a[0]];
            for (int k = 0; k < 8; k++)
            {
                double heading = k * Math.PI / 4;
                var v = Enumerable.Range(0, 3).Select(i =>
                    Math.Cos(dip) * (Math.Cos(heading) * a[i] + Math.Sin(heading) * b[i]) - Math.Sin(dip) * up[i]).ToArray();
                if (wobbleDegrees > 0)
                {
                    // 加一个与磁场垂直、大小不超过手摆偏差的偏转。
                    var w = Enumerable.Range(0, 3).Select(_ => random.NextDouble() * 2 - 1).ToArray();
                    double dot = v.Zip(w, (x, y) => x * y).Sum();
                    w = w.Select((x, i) => x - dot * v[i]).ToArray();
                    double norm = Math.Sqrt(w.Sum(x => x * x)), tilt = Math.Tan(wobbleDegrees * random.NextDouble() * Math.PI / 180);
                    v = v.Select((x, i) => x + w[i] / norm * tilt).ToArray();
                    norm = Math.Sqrt(v.Sum(x => x * x));
                    v = v.Select(x => x / norm).ToArray();
                }
                result.Add(v);
            }
        }
        for (int i = 0; i < drop; i++) result.RemoveAt(random.Next(result.Count));
        return Scale(result, _ => 50000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FortyEightManualPoints_RecoverOffsetAndFlattenTotalField(bool uniform)
    {
        var noise = new Random(7);
        var samples = (uniform ? Sphere(48) : SixFaces(50, 5)).Select(v => Distort(v, noise)).ToList();

        var result = Fit(samples, Manual);

        Assert.True(result.Success, result.ErrorMessage);
        double[] offset = [120, -80, 35];
        for (int i = 0; i < 3; i++) Assert.InRange(result.Parameters.Offset[i], offset[i] - 10, offset[i] + 10);
        // 校正前总场起伏为数百 nT，校正后只剩噪声量级。
        double Std(IEnumerable<double[]> data)
        {
            var fields = data.Select(v => Math.Sqrt(v.Sum(x => x * x))).ToArray();
            return Math.Sqrt(fields.Average(f => Math.Pow(f - fields.Average(), 2)));
        }
        Assert.True(Std(samples) > 300);
        Assert.True(Std(samples.Select(v => result.Parameters.Apply(v[0], v[1], v[2]))) < 15);
    }

    [Theory]
    [InlineData(1, 47)]
    [InlineData(5, 43)]
    public void FortyEightManualPoints_WithOutliers_StillCalculate(int outliers, int remaining)
    {
        // 5 个异常点是单次 3σ 剔除在 48 点上的上限：3 个 55000、2 个 45000 nT。
        double[] fields = outliers == 1 ? [60000] : [55000, 55000, 55000, 45000, 45000];
        var samples = Scale(Directions(48), i => i % 9 == 4 && i / 9 < fields.Length ? fields[i / 9] : 50000);

        var result = Fit(samples, Manual);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(remaining, result.Quality.SampleCount);
        Assert.All(result.Parameters.Offset, v => Assert.InRange(v, -1, 1));
    }

    [Fact]
    public void ManualPoints_BelowMinimum_ReportCurrentRequiredAndMissing()
    {
        var failed = Fit(Sphere(42), Manual);
        Assert.False(failed.Success);
        Assert.Contains("当前 42 个", failed.ErrorMessage);
        Assert.Contains("需要 43 个", failed.ErrorMessage);
        Assert.Contains("还差 1 个", failed.ErrorMessage);
        Assert.DoesNotContain("剔除", failed.ErrorMessage);

        Assert.True(Fit(Sphere(43), Manual).Success);

        // 记录了 44 点，其中 2 点被剔除：说明剔除了几个。
        var rejected = Fit(Scale(Directions(44), i => i is 10 or 30 ? 60000 : 50000), Manual);
        Assert.False(rejected.Success);
        Assert.Contains("当前 42 个", rejected.ErrorMessage);
        Assert.Contains("已剔除 2 个", rejected.ErrorMessage);

        // 一个样本也没有时同样说明差多少，不说成“包含 NaN”。
        var empty = Fit([], Manual);
        Assert.Contains("还差 43 个", empty.ErrorMessage);
    }

    [Fact]
    public void DefaultMinimum_RemainsOneHundred()
    {
        var failed = _calculator.Calculate(OrthoMatrixHelpers.ToMatrix(Sphere(99)));
        Assert.False(failed.Success);
        Assert.Contains("当前 99 个", failed.ErrorMessage);
        Assert.Contains("需要 100 个", failed.ErrorMessage);
        Assert.Contains("还差 1 个", failed.ErrorMessage);
        Assert.True(_calculator.Calculate(OrthoMatrixHelpers.ToMatrix(Sphere(100))).Success);
    }

    [Fact]
    public void Minimum_FollowsHowTheBatchWasCollected()
    {
        var set = new CalibrationSampleSet();
        var generation = set.Replace([], [], "nT", 3, manualPoints: true);
        set.TryAdd(generation, [1, 2, 3]);
        set.TryClear(generation);
        Assert.True(set.ManualPoints);
        Assert.Equal(43, set.Snapshot().MinValidSamples);

        // 之后换入的文件、会话或连续采集不沿用手动门槛。
        set.Replace([[1, 2, 3]], [], "nT", 3, "file");
        Assert.False(set.ManualPoints);
        Assert.Equal(100, set.Snapshot().MinValidSamples);
    }

    [Fact]
    public void ManualBatch_DoesNotSuggestTwoHundredSamples_OtherSourcesStillDo()
    {
        Assert.Empty(CalibrationDataValidator.Validate(Batch(Sphere(48))).Warnings);
        Assert.Contains("建议至少 200 个",
            Assert.Single(CalibrationDataValidator.Validate(Batch(Sphere(48), manual: false)).Warnings));
    }

    [Fact]
    public void ManualHemisphere_WarnsWithMissingSide_ButDoesNotBlock()
    {
        var upper = Scale(Directions(48, zMin: 0), _ => 50000);

        var validation = CalibrationDataValidator.Validate(Batch(upper));

        Assert.True(validation.IsValid);
        var warning = Assert.Single(validation.Warnings);
        Assert.Contains("方位覆盖不足", warning);
        Assert.Contains("-Z", warning);
        // 其他来源不增加这项提醒。
        Assert.DoesNotContain(CalibrationDataValidator.Validate(Batch(upper, manual: false)).Warnings, w => w.Contains("方位覆盖不足"));
        // 与 Z 轴夹角 30° 以内。
        Assert.Contains(CalibrationDataValidator.Validate(Batch(Scale(Directions(48, Math.Cos(Math.PI / 6)), _ => 50000))).Warnings,
            w => w.Contains("方位覆盖不足"));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(35)]
    [InlineData(50)]
    [InlineData(65)]
    [InlineData(75)]
    public void SixFacesByEightHeadings_DoNotWarn(double dip)
    {
        for (int seed = 0; seed < 20; seed++)
        {
            var samples = SixFaces(dip, wobbleDegrees: 10, drop: 5, seed);
            Assert.Equal(43, samples.Count);
            Assert.InRange(DirectionGapEstimator.Estimate(samples)!.Degrees, 20, 60);
            Assert.DoesNotContain(CalibrationDataValidator.Validate(Batch(samples)).Warnings, w => w.Contains("方位覆盖不足"));
        }
    }

    [Fact]
    public void DirectionGap_MatchesKnownGeometry()
    {
        // 只有一个方向：最远的是正对面。
        var single = DirectionGapEstimator.Estimate([[0, 0, 50000]])!;
        Assert.InRange(single.Degrees, 177, 180);
        Assert.True(single.Direction[2] < -.99);
        // 六个轴向：最远的是立方体对角线，约 54.74°。
        var axes = DirectionGapEstimator.Estimate([[1, 0, 0], [-2, 0, 0], [0, 3, 0], [0, -4, 0], [0, 0, 5], [0, 0, -6]])!;
        Assert.InRange(axes.Degrees, 52.7, 54.8);
        // 没有可用方向的样本不参与计算。
        Assert.Null(DirectionGapEstimator.Estimate([[0, 0, 0], [double.NaN, 1, 1]]));
    }

    [Fact]
    public void DualManualBatch_ChecksEachGroupAndNamesIt()
    {
        var full = Sphere(48);
        var half = Scale(Directions(48, zMin: 0), _ => 50000);

        Assert.StartsWith("第二组", Assert.Single(CalibrationDataValidator.Validate(Batch(full, half)).Warnings));
        Assert.StartsWith("第一组", Assert.Single(CalibrationDataValidator.Validate(Batch(half, full)).Warnings));
        Assert.Empty(CalibrationDataValidator.Validate(Batch(full, full)).Warnings);
    }
}
