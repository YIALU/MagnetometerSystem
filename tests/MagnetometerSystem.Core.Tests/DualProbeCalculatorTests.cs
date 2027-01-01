using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MathNet.Numerics.LinearAlgebra;

namespace MagnetometerSystem.Core.Tests;

public class DualProbeCalculatorTests
{
    private const double Field = 48000;

    // 两套独立的上三角耦合、增益和偏置。探头 2 的真实坐标为 [y, -x, z]。
    private static CalibrationSamples Generate(int count = 48, bool manual = true, string unit = "nT", double toNt = 1)
    {
        var batch = new CalibrationSamples([], [], unit, 6, 1, manual);
        for (int i = 0; i < count; i++)
        {
            double phi = i * Math.PI * (3 - Math.Sqrt(5)), z = Field * (1 - 2.0 * (i + .5) / count);
            double radius = Math.Sqrt(Field * Field - z * z), x = radius * Math.Cos(phi), y = radius * Math.Sin(phi);
            batch.First.Add([(1.012 * x - .005 * y + 125) / toNt, (.99 * y + .003 * z - 80) / toNt, (z + 97) / toNt]);
            batch.Second.Add([(.995 * y + .002 * z - 65) / toNt, (-1.01 * x - .004 * z + 66) / toNt, (1.003 * z - 211) / toNt]);
        }
        return batch;
    }

    [Theory]
    [InlineData("nT", 1)]
    [InlineData("μT", 1e3)]
    [InlineData("mT", 1e6)]
    [InlineData("T", 1e9)]
    public void JointFit_RecoversBothOffsetsAndProperRotation_InTheInputUnit(string unit, double toNt)
    {
        var samples = Generate(unit: unit, toNt: toNt);
        var result = DualProbeCalculator.Calculate(samples, Field / toNt);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.ValidPassed);
        Assert.True(result.BatchPassed);
        Assert.Equal(48, result.ValidCount);
        Assert.Equal(Field / toNt, result.ReferenceField);
        Assert.Equal(OrthogonalityParams.CanonicalUnit(unit), result.First.Parameters.Unit);
        Assert.Equal(result.First.Parameters.Unit, result.Second.Parameters.Unit);
        Close([125, -80, 97], result.First.Parameters.Offset.Select(v => v * toNt));
        Close([-65, 66, -211], result.Second.Parameters.Offset.Select(v => v * toNt));
        Close([0, -1, 0, 1, 0, 0, 0, 0, 1], result.Alignment!.Rotation);
        Close([0, 0, 0], result.Alignment.Translation.Select(v => v * toNt));
        Assert.True(result.BeforeAll.Mean > 10000);
        Assert.Equal(48, result.BeforeAll.Exceeded);
        Assert.True(result.AfterAll.Maximum < 1e-6);
        Assert.Equal(result.AfterAll, result.AfterValid);
        Assert.Equal(0, result.AfterAll.Exceeded);
        Assert.True(result.FirstSigma.RawAll > 100);
        Assert.True(result.SecondSigma.RawAll > 100);
        Assert.True(result.FirstSigma.CorrectedValid < 1e-6);
        Assert.True(result.SecondSigma.CorrectedAll < 1e-6);
        Assert.All(result.Points, p =>
        {
            Assert.False(p.IsAbnormal);
            Assert.Equal(Field, p.CorrectedFirst!.Value, 1e-6);
            Assert.Equal(Field, p.CorrectedSecond!.Value, 1e-6);
            Assert.Equal(Field, p.AlignedSecond!.Value, 1e-6);
        });
        var point = result.Points[0];
        double z = Field * (1 - 1.0 / 48), x = Math.Sqrt(Field * Field - z * z);
        Close([x, x, 0], [point.Before!.X, point.Before.Y, point.Before.Z]);
        Close([0, 0, 0], [point.After!.X, point.After.Y, point.After.Z]);
    }

    [Fact]
    public void AppliedSolution_ReproducesEachReportedDifferenceAndField_WithTranslation()
    {
        var batch = Generate(unit: "uT", toNt: 1e3);
        batch.Second[15][2] += .018;
        var fit = DualProbeCalculator.Calculate(batch);
        Assert.True(fit.BatchPassed, fit.ErrorMessage);
        var first = fit.First.Parameters;
        first.Joint = fit.Alignment;
        Assert.Contains(first.Joint!.Translation, t => Math.Abs(t) > 1e-6);
        var corrector = new OrthogonalityCorrector();
        foreach (var point in fit.Points)
        {
            int index = point.Number - 1;
            var raw = new MagnetometerReading { ChannelValues = [.. batch.First[index], .. batch.Second[index]] };
            var corrected = corrector.ApplyToReading(first, null, raw, [0, 1, 2], [3, 4, 5]);
            var v = corrected.ChannelValues;
            Close([point.After!.X, point.After.Y, point.After.Z],
                [(v[0] - v[3]) * 1e3, (v[1] - v[4]) * 1e3, (v[2] - v[5]) * 1e3]);
            Assert.Equal(point.AlignedSecond!.Value, Math.Sqrt(v[3] * v[3] + v[4] * v[4] + v[5] * v[5]) * 1e3, 1e-7);
            Assert.Equal(raw.ChannelValues, corrected.OriginalChannelValues);
        }
    }

    [Fact]
    public void DifferentOutliersInTheTwoProbes_RejectTheUnionAndPreserveExternalNumbers()
    {
        var batch = Generate(102, manual: false) with { PointNumbers = Enumerable.Range(500, 102).Reverse().ToArray() };
        batch.First[8] = batch.First[8].Select(x => x * 1.4).ToArray();
        batch.Second[61] = batch.Second[61].Select(x => x * .6).ToArray();
        var result = DualProbeCalculator.Calculate(batch);
        Assert.True(result.ValidPassed, result.ErrorMessage);
        Assert.False(result.BatchPassed);
        Assert.Equal(100, result.ValidCount);
        Assert.Equal(100, result.First.Parameters.SampleCount);
        Assert.Equal(100, result.Second.Parameters.SampleCount);
        Assert.Equal(new[] { 540, 593 }, result.Points.Where(p => p.IsAbnormal).Select(p => p.Number));
        Assert.Equal(2, result.AfterAll.Exceeded);
        Assert.Equal(0, result.AfterValid.Exceeded);
    }

    [Fact]
    public void SingleSidedSpike_IsExcludedBeforeBothFits_AutomaticFieldUsesOnlyCommonRows_RetakeRepairsBatch()
    {
        var input = Generate();
        var set = new CalibrationSampleSet();
        long generation = set.Replace([], [], input.Unit, 6, manualPoints: true);
        // 逆序采集，原点号 4 并非第 4 行。探头 1 留下一点不足 3σ 的误差，也必须联动排除。
        var spike = input.Second[3].Select(v => v * 1.5).ToArray();
        var perturbed = (double[])input.First[3].Clone();
        perturbed[2] += 180;
        for (int i = 47; i >= 0; --i)
            set.TryRecordPoint(generation, i, i == 3 ? perturbed : input.First[i], i == 3 ? spike : input.Second[i]);

        var before = set.Snapshot();
        var result = DualProbeCalculator.Calculate(before);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.ValidPassed);
        Assert.False(result.BatchPassed);
        Assert.Equal(47, result.ValidCount);
        Assert.Equal(47, result.First.Parameters.SampleCount);
        Assert.Equal(47, result.Second.Parameters.SampleCount);
        Assert.True(result.FirstSigma.CorrectedAll > 1);
        Assert.True(result.FirstSigma.CorrectedValid < 1e-6);
        Assert.True(result.SecondSigma.CorrectedAll > 1000);
        Assert.True(result.SecondSigma.CorrectedValid < 1e-6);
        Assert.True(result.AfterValid.Maximum < 1e-6);
        Assert.Equal(48, result.AfterAll.Count);
        Assert.Equal(1, result.AfterAll.Exceeded);
        Assert.Equal(47, result.AfterValid.Count);
        var outlier = Assert.Single(result.Points, p => p.IsAbnormal);
        Assert.Equal(4, outlier.Number);
        Assert.False(outlier.IsValid);
        Assert.Contains("探头 2", outlier.Reason);
        Assert.Contains("3σ", outlier.Reason);
        Assert.DoesNotContain("探头 1", outlier.Reason);
        Assert.True(outlier.After!.Magnitude > 10000);
        Assert.Equal(outlier.After.Magnitude, result.AfterAll.Maximum);
        Assert.Equal(spike, before.Second[44]);
        double expected = input.First.Concat(input.Second).Where((_, i) => i % 48 != 3)
            .Average(v => Math.Sqrt(v.Sum(x => x * x)));
        Assert.Equal(expected, result.ReferenceField, 1e-7);
        Assert.Equal(expected, result.Points[0].CorrectedFirst!.Value, 1e-7);
        Assert.Equal(expected, result.Points[0].CorrectedSecond!.Value, 1e-7);

        var change = set.TryRecordPoint(generation, 3, input.First[3], input.Second[3]);
        Assert.True(change!.Replaced);
        var after = set.Snapshot();
        Assert.Equal(before.PointNumbers, after.PointNumbers);
        Assert.True(DualProbeCalculator.Calculate(after).BatchPassed);
        Assert.False(DualProbeCalculator.Calculate(before).BatchPassed);
        for (int i = 0; i < 48; i++)
        {
            Assert.Equal(input.First[47 - i], after.First[i]);
            Assert.Equal(input.Second[47 - i], after.Second[i]);
        }
    }

    [Fact]
    public void Screening_IsNotRepeatedOnTheIntersection()
    {
        var input = Generate();
        input.Second[3] = input.Second[3].Select(v => v * 1.6).ToArray();
        input.Second[17] = input.Second[17].Select(v => v * 1.1).ToArray();
        var once = CalibrationDataValidator.RemoveOutliers(input.Second);
        Assert.Equal(47, once.Count);
        Assert.Equal(46, CalibrationDataValidator.RemoveOutliers(once).Count);

        var result = DualProbeCalculator.Calculate(input);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(47, result.ValidCount);
        Assert.Equal(47, result.First.Parameters.SampleCount);
        Assert.Equal(47, result.Second.Parameters.SampleCount);
        Assert.True(result.Points[17].IsValid);
        Assert.True(result.Points[17].IsAbnormal);
        Assert.False(result.ValidPassed);
        Assert.False(result.BatchPassed);
    }

    [Fact]
    public void InvalidOrMissingPoints_RetainNumbersAndReasons_AndCannotPassTheBatch()
    {
        var input = Generate();
        input.First[2] = [double.NaN, 1, 2];
        input.Second[12] = [];
        input.Second[18] = [1, double.PositiveInfinity, 2];
        input.First[23] = [double.MaxValue, 1, 2];
        input.First.RemoveAt(7);
        input.Second.RemoveAt(7);
        var numbers = Enumerable.Range(1, 48).Except([8]).ToArray();
        var batch = input with { PointNumbers = numbers };
        var preview = CalibrationDataValidator.Validate(batch, joint: true);
        Assert.True(preview.IsValid);
        Assert.Equal(43, preview.SampleCount);
        Assert.Contains("4 对样本缺测", preview.Warnings[0]);
        Assert.Equal(numbers, batch.PointNumbers);
        Assert.True(double.IsNaN(batch.First[2][0]));

        var result = DualProbeCalculator.Calculate(batch);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(43, result.ValidCount);
        Assert.True(result.ValidPassed);
        Assert.False(result.BatchPassed);
        Assert.Equal(43, result.AfterAll.Count);
        Assert.Equal(new[] { 3, 8, 13, 19, 24 }, result.Points.Where(p => !p.IsValid).Select(p => p.Number));
        Assert.All(result.Points.Where(p => !p.IsValid), p =>
        {
            Assert.NotEmpty(p.Reason);
            Assert.Null(p.After);
        });
        Assert.NotNull(result.Points[2].CorrectedSecond);
        Assert.Null(result.Points[2].CorrectedFirst);
        Assert.Null(result.Points[7].RawSecond);
        batch.First[0] = [];
        var failed = DualProbeCalculator.Calculate(batch);
        Assert.False(failed.Success);
        Assert.Equal(42, failed.ValidCount);
        Assert.Equal(48, failed.Points.Count);
        Assert.Contains("43", failed.ErrorMessage);
    }

    [Fact]
    public void OtherSources_NeedOneHundredValidPairs_RejectAmbiguousNumberingOrMismatchedRows()
    {
        var batch = Generate(100, manual: false);
        Assert.True(DualProbeCalculator.Calculate(batch).BatchPassed);
        Assert.False(DualProbeCalculator.Calculate(batch with { PointNumbers = new int[100] }).Success);
        Assert.False(DualProbeCalculator.Calculate(batch with { PointNumbers = [1] }).Success);
        Assert.False(DualProbeCalculator.Calculate(batch with { ChannelCount = 3 }).Success);
        batch.Second[0] = [double.NaN, 0, 0];
        var result = DualProbeCalculator.Calculate(batch);
        Assert.False(result.Success);
        Assert.Equal(99, result.ValidCount);
        Assert.Contains("100", result.ErrorMessage);
        batch.Second.RemoveAt(0);
        Assert.False(DualProbeCalculator.Calculate(batch).Success);
    }

    [Fact]
    public void InvalidUnitReferenceAndDegenerateEllipsoid_DoNotProduceParameters()
    {
        var batch = Generate();
        Assert.False(DualProbeCalculator.Calculate(batch with { Unit = "V" }).Success);
        foreach (double reference in new[] { -1d, 0, double.NaN, double.PositiveInfinity })
            Assert.False(DualProbeCalculator.Calculate(batch, reference).Success);
        foreach (var v in batch.Second) v[2] = 0;
        var result = DualProbeCalculator.Calculate(batch);
        Assert.False(result.Success);
        Assert.False(result.BatchPassed);
        Assert.Null(result.Alignment);
        Assert.Contains("探头 2", result.ErrorMessage);
    }

    [Fact]
    public void Alignment_RemovesCentroidsWithoutScale_RejectsNonFiniteAndDegenerateInputs_AndForbidsReflection()
    {
        double[][] source = [[10, 20, 5], [-3, -12, 7], [18, 6, -11], [2, 4, 1], [12, -4, 6]];
        double[][] target = source.Select(p => new[] { p[2] + 2, p[0] - 8, p[1] + 9 }).ToArray();
        var (rotation, translation) = DualProbeCalculator.Align(target, source);
        Close([0, 0, 1, 1, 0, 0, 0, 1, 0], rotation);
        Close([2, -8, 9], translation);

        var reflected = source.Select(p => new[] { -2 * p[0], 2 * p[1], 2 * p[2] }).ToArray();
        var rigid = DualProbeCalculator.Align(reflected, source);
        var r = Matrix<double>.Build.DenseOfRowMajor(3, 3, rigid.Rotation);
        Assert.Equal(1d, r.Determinant(), 1e-9);
        Close([1, 0, 0, 0, 1, 0, 0, 0, 1], r.TransposeThisAndMultiply(r).ToRowMajorArray());
        foreach (var p in source) p[2] = 0;
        Assert.Throws<ArgumentException>(() => DualProbeCalculator.Align(target, source));
        source[2][2] = double.NaN;
        Assert.Throws<ArgumentException>(() => DualProbeCalculator.Align(target, source));
    }

    [Fact]
    public void StrictFortyNanoteslaLimit_UsesVectorNormAndCountsRetainedFailures_EvenInMicrotesla()
    {
        Assert.False(new ProbeDifference(Math.BitDecrement(40d), 0, 0).Exceeded);
        Assert.True(new ProbeDifference(24, 32, 0).Exceeded);
        var samples = Generate(unit: "uT", toNt: 1e3);
        samples.First[14][1] += .090;
        var failed = DualProbeCalculator.Calculate(samples, Field / 1e3);
        Assert.True(failed.Success, failed.ErrorMessage);
        Assert.Equal(48, failed.ValidCount);
        Assert.True(failed.AfterValid.Maximum > 40);
        Assert.False(failed.ValidPassed);
        Assert.False(failed.BatchPassed);
        Assert.Equal(1, failed.AfterValid.Exceeded);
        Assert.Equal(15, Assert.Single(failed.Points, p => p.IsAbnormal).Number);
        Assert.True(failed.Points[14].IsValid);
        var passed = DualProbeCalculator.Calculate(samples, failed.ReferenceField * 39.99 / failed.AfterValid.Maximum);
        Assert.Equal(39.99, passed.AfterValid.Maximum, 1e-6);
        Assert.True(passed.BatchPassed);
    }

    [Fact]
    public void EmptyTsvRowCannotTurnAnIncompleteBatchIntoAnAcceptedOne()
    {
        var sample = Generate(100, manual: false);
        var rows = sample.First.Zip(sample.Second, (a, b) => string.Join("\t",
            a.Concat(b).Select(v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))).ToList();
        rows.Insert(3, "\t\t\t\t\t");
        var parsed = CalibrationCsvImporter.ParsePaired(rows);
        Assert.Null(parsed.Error);
        var fit = DualProbeCalculator.Calculate(sample with
            { First = parsed.First, Second = parsed.Second, PointNumbers = parsed.PointNumbers });
        Assert.True(fit.ValidPassed, fit.ErrorMessage);
        Assert.False(fit.BatchPassed);
        Assert.Equal(100, fit.ValidCount);
        Assert.Equal(101, fit.TotalCount);
        var missing = Assert.Single(fit.Points, p => !p.IsValid);
        Assert.Equal(4, missing.Number);
        Assert.Contains("探头 1", missing.Reason);
        Assert.Contains("探头 2", missing.Reason);
    }

    [Fact]
    public void SparseIdsDescribeOnlyActualExternalRowsAndCarryTheirGapNoticeIntoTheResult()
    {
        var sample = Generate(100, manual: false);
        var numbers = Enumerable.Range(1, 99).Append(int.MaxValue).Reverse().ToArray();
        var fit = DualProbeCalculator.Calculate(sample with { PointNumbers = numbers });
        Assert.True(fit.BatchPassed, fit.ErrorMessage);
        Assert.Equal(100, fit.TotalCount);
        Assert.Equal(numbers.Order(), fit.Points.Select(p => p.Number));
        Assert.Equal(1, fit.Points[0].Number);
        Assert.Equal(int.MaxValue, fit.Points[^1].Number);
        Assert.Contains("1 处断档", fit.PointNumberNotice);
    }

    [Fact]
    public void MissingOnlyOneManualPoseBlocksBatchEvenWithNoMeasuredOutliers()
    {
        var samples = Generate();
        samples.First.RemoveAt(3);
        samples.Second.RemoveAt(3);
        var fit = DualProbeCalculator.Calculate(samples with
            { PointNumbers = Enumerable.Range(1, 48).Except([4]).ToArray() });
        Assert.True(fit.ValidPassed, fit.ErrorMessage);
        Assert.False(fit.BatchPassed);
        Assert.Equal(48, fit.TotalCount);
        Assert.Empty(fit.PointNumberNotice);
        var missing = Assert.Single(fit.Points, p => !p.IsValid);
        Assert.Equal(4, missing.Number);
        Assert.Contains("未采集", missing.Reason);
    }

    private static void Close(double[] expected, IEnumerable<double> actual)
    {
        var values = actual.ToArray();
        Assert.Equal(expected.Length, values.Length);
        for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], values[i], 1e-6);
    }
}
