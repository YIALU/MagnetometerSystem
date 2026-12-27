using System.Numerics;
using MagnetometerSystem.Core.Calibration;

namespace MagnetometerSystem.Core.Tests;

/// <summary>手动 48 点的姿态表、转动提示、停稳判断与漏面提示。读数由带零偏、比例误差和小倾斜的模拟探头产生。</summary>
public class ManualPoseGuideTests
{
    private static readonly ProbeAxis[] AllAxes = Enum.GetValues<ProbeAxis>();

    /// <summary>
    /// 模拟探头：按物理定义独立推出三个敏感轴在世界坐标（x 右、y 远、z 上）里的方向，再与地磁场求点积。
    /// </summary>
    private sealed class Probe(ProbeAxis head, ProbeAxis side, bool leftHanded = false, double dip = 45, double north = 137,
        double tilt = 2, int seed = 1)
    {
        private readonly Random _random = new(seed);

        public ProbeAxes Axes { get; } = ProbeAxes.Create(head, side, leftHanded)!;

        /// <summary>面 <paramref name="face"/> 朝向 <paramref name="heading"/>（俯视顺时针，度）时的一条读数。</summary>
        public double[] Read(int face, double heading)
        {
            double h = heading * Math.PI / 180;
            var forward = new Vector3((float)Math.Sin(h), (float)Math.Cos(h), 0);
            var right = new Vector3((float)Math.Cos(h), -(float)Math.Sin(h), 0);
            var (l, m) = face switch
            {
                0 => (Vector3.UnitZ, forward), 1 => (-Vector3.UnitZ, forward),
                2 => (forward, Vector3.UnitZ), 3 => (forward, right),
                4 => (forward, -Vector3.UnitZ), _ => (forward, -right),
            };
            if (tilt > 0)
            {
                var axis = Vector3.Normalize(new Vector3((float)_random.NextDouble() - .5f, (float)_random.NextDouble() - .5f, 0));
                var q = Quaternion.CreateFromAxisAngle(axis, (float)(tilt * Math.PI / 180));
                (l, m) = (Vector3.Transform(l, q), Vector3.Transform(m, q));
            }
            var sensor = new Vector3?[3];
            sensor[(int)head / 2] = (int)head % 2 == 0 ? l : -l;
            sensor[(int)side / 2] = (int)side % 2 == 0 ? m : -m;
            int third = Array.IndexOf(sensor, null);
            // 右手系：X×Y=Z、Y×Z=X、Z×X=Y；左手系第三轴反向。
            var t = Vector3.Cross(sensor[(third + 1) % 3]!.Value, sensor[(third + 2) % 3]!.Value);
            sensor[third] = leftHanded ? -t : t;

            double d = dip * Math.PI / 180, n = north * Math.PI / 180;
            var field = 50000 * new Vector3((float)(Math.Cos(d) * Math.Sin(n)), (float)(Math.Cos(d) * Math.Cos(n)), -(float)Math.Sin(d));
            double[] offset = [180, -150, 90], scale = [1.008, .993, 1.004];
            return Enumerable.Range(0, 3).Select(i => scale[i] * Vector3.Dot(field, sensor[i]!.Value) + offset[i]
                + (_random.NextDouble() - .5) * 10).ToArray();
        }

        public RecordedManualPoint Record(int point, double error = 0) =>
            new(point, Read(point / 8, point % 8 * 45 + error));
    }

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static ManualGuideInput Input(int? target, RecordedManualPoint[] recorded, IReadOnlyList<double[]> recent, ProbeAxes? axes,
        double now = 0, int? last = null, double age = 0) =>
        new(target, recorded, last ?? (recorded.Length > 0 ? recorded[^1].Point : null), recent, Second * age, Second * now, axes);

    /// <summary>同一批停稳的读数连续观察 2 秒后的提示。</summary>
    private static ManualGuidance Settle(int? target, RecordedManualPoint[] recorded, IReadOnlyList<double[]> recent, ProbeAxes? axes, int? last = null)
    {
        var guide = new ManualPoseGuide();
        ManualGuidance result = null!;
        for (int i = 0; i <= 10; i++) result = guide.Evaluate(Input(target, recorded, recent, axes, i * .2, last));
        return result;
    }

    private static double[][] Ten(double[] reading) => Enumerable.Repeat(reading, 10).ToArray();

    // ---- 姿态表 ----

    [Fact]
    public void PoseTable_MatchesThePrintedGuide()
    {
        Assert.Equal(OrthogonalityCalculator.ManualPointTarget, ManualPoses.Count);
        Assert.Equal(["头朝上", "头朝下", "侧标朝上", "侧标朝右", "侧标朝下", "侧标朝左"], ManualPoses.Faces.Select(f => f.Name));
        Assert.Equal([1, 9, 17, 25, 33, 41], ManualPoses.Faces.Select(f => f.FirstNumber));
        Assert.Equal([8, 16, 24, 32, 40, 48], ManualPoses.Faces.Select(f => f.LastNumber));

        void Check(int number, Vector3 head, Vector3 side)
        {
            var pose = ManualPoses.At(ManualPoses.FaceOf(number - 1), ManualPoses.HeadingOf(number - 1));
            Assert.True((pose.Head - head).Length() < 1e-5, $"第 {number} 点的头 {pose.Head}");
            Assert.True((pose.Side - side).Length() < 1e-5, $"第 {number} 点的侧标 {pose.Side}");
        }
        Vector3 up = Vector3.UnitZ, far = Vector3.UnitY, rightSide = Vector3.UnitX;
        float s = MathF.Sqrt(.5f);
        Check(1, up, far); Check(2, up, new(s, s, 0)); Check(3, up, rightSide); Check(5, up, -far); Check(7, up, -rightSide); Check(8, up, new(-s, s, 0));
        Check(9, -up, far); Check(11, -up, rightSide);
        Check(17, far, up); Check(19, rightSide, up);
        Check(25, far, rightSide); Check(27, rightSide, -far);     // 顺着头看，侧标在右手边
        Check(33, far, -up); Check(40, new(-s, s, 0), -up);
        Check(41, far, -rightSide); Check(43, rightSide, far);     // 顺着头看，侧标在左手边
    }

    [Fact]
    public void FaceChange_DescribesTheFlipOnlyRelativeToThePreviousRow()
    {
        Assert.Equal("从这里开始", ManualPoses.DescribeFaceChange(null, 0));
        Assert.Null(ManualPoses.DescribeFaceChange(1, 1));
        Assert.Equal("上下翻过来", ManualPoses.DescribeFaceChange(0, 1));
        Assert.Equal("放倒，侧标转到上面", ManualPoses.DescribeFaceChange(1, 2));
        Assert.Equal("滚 90°，侧标到右边", ManualPoses.DescribeFaceChange(2, 3));
        // 换了顺序：“再滚 90°”只在从上一行过来时成立，否则直接说明目标姿态。
        Assert.Equal("摆成“侧标朝左”", ManualPoses.DescribeFaceChange(0, 5));
        Assert.Equal("摆成“侧标朝右”", ManualPoses.DescribeFaceChange(null, 3));
    }

    [Fact]
    public void NextUnrecorded_WrapsAroundAndReturnsToSkippedPoints()
    {
        Assert.Equal(0, ManualPoses.NextUnrecorded([], null));
        Assert.Equal(3, ManualPoses.NextUnrecorded([0, 2], 2));
        Assert.Equal(1, ManualPoses.NextUnrecorded([0, .. Enumerable.Range(2, 46)], 47));   // 最后回到跳过的第 2 点
        Assert.Equal(5, ManualPoses.NextUnrecorded(Enumerable.Range(0, 48).Except([5]).ToArray(), 5));
        Assert.Null(ManualPoses.NextUnrecorded(Enumerable.Range(0, 48).ToArray(), 10));
    }

    [Fact]
    public void MissingFaces_AreListedWithCounts()
    {
        Assert.Equal("6 个面都已采满", ManualPoses.DescribeMissing(Enumerable.Range(0, 48).ToArray()));
        // 第 2 行整面没转，第 4 行差 2 点。
        var recorded = Enumerable.Range(0, 48).Where(p => p / 8 != 1 && p is not (25 or 30)).ToArray();
        Assert.Equal("未完成：头朝下（第 9–16 点）差 8 点；侧标朝右（第 25–32 点）差 2 点", ManualPoses.DescribeMissing(recorded));
        Assert.Equal("整面没转：头朝下（第 9–16 点）", ManualPoses.DescribeUntouchedFaces(recorded));
        Assert.Null(ManualPoses.DescribeUntouchedFaces(Enumerable.Range(0, 48).Where(p => p % 8 != 0).ToArray()));
        for (int face = 0; face < 6; face++)
            Assert.Contains(ManualPoses.Faces[face].Name,
                ManualPoses.DescribeUntouchedFaces(Enumerable.Range(0, 48).Where(p => p / 8 != face).ToArray()));
    }

    // ---- 轴对应 ----

    [Fact]
    public void Axes_AreUnsetUntilBothAreChosenOnDifferentAxes()
    {
        Assert.Null(ProbeAxes.Create(null, ProbeAxis.PlusX, false));
        Assert.Null(ProbeAxes.Create(ProbeAxis.PlusX, null, false));
        Assert.Null(ProbeAxes.Create(ProbeAxis.PlusX, ProbeAxis.PlusX, false));
        Assert.Null(ProbeAxes.Create(ProbeAxis.PlusX, ProbeAxis.MinusX, false));
        Assert.NotNull(ProbeAxes.Create(ProbeAxis.PlusX, ProbeAxis.MinusZ, true));
    }

    // ---- 转动方向 ----

    public static TheoryData<ProbeAxis, ProbeAxis, bool> AxisSettings()
    {
        var data = new TheoryData<ProbeAxis, ProbeAxis, bool>();
        foreach (var head in AllAxes)
            foreach (var side in AllAxes)
                if ((int)head / 2 != (int)side / 2) { data.Add(head, side, false); data.Add(head, side, true); }
        return data;
    }

    [Theory]
    [MemberData(nameof(AxisSettings))]
    public void TurnHint_PointsTheRightWay_OnEveryFaceAndAxisSetting(ProbeAxis head, ProbeAxis side, bool leftHanded)
    {
        var probe = new Probe(head, side, leftHanded);
        for (int face = 0; face < 6; face++)
        {
            var anchor = probe.Record(face * 8);
            // 目标 90°（第 3 点）：还在 30° 时顺时针差 60°，转过头到 150° 时逆时针差 60°。
            foreach (var (actual, expected) in new[] { (30d, 60d), (150d, -60d) })
            {
                var hint = Settle(face * 8 + 2, [anchor], Ten(probe.Read(face, actual)), probe.Axes);
                Assert.Equal(ManualGuideStage.Turn, hint.Stage);
                Assert.InRange(hint.RemainingDegrees!.Value, expected - 9, expected + 9);
                Assert.StartsWith(expected > 0 ? "再顺时针转约 " : "再逆时针转约 ", hint.Text);
            }
        }
    }

    [Fact]
    public void WrongHandedness_ReversesTheHint()
    {
        // 设定与实物不符时提示相反：说明左右手系必须由用户确认，不能省略。
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, leftHanded: true, tilt: 0);
        var wrong = ProbeAxes.Create(ProbeAxis.PlusZ, ProbeAxis.PlusX, false)!;
        var recorded = new[] { probe.Record(0) };
        var turned = Ten(probe.Read(0, 30));
        Assert.InRange(Settle(1, recorded, turned, probe.Axes).RemainingDegrees!.Value, 13, 17);
        Assert.InRange(Settle(1, recorded, turned, wrong).RemainingDegrees!.Value, 73, 77);
    }

    [Fact]
    public void TurnHint_IsContinuousAcrossZeroAndRoundsToFiveDegrees()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, tilt: 0, north: 1);
        for (int face = 0; face < 6; face++)
        {
            // 目标第 8 点（315°）与第 1 点（0°，用第 8 点作基准）：实际方向跨过 0°/360° 时，剩余角度始终连续。
            foreach (var (target, anchor) in new[] { (7, 0), (0, 7) })
            {
                var recorded = new[] { probe.Record(face * 8 + anchor) };
                double goal = target * 45;
                for (int offset = -120; offset <= 120; offset += 15)
                {
                    var hint = Settle(face * 8 + target, recorded, Ten(probe.Read(face, goal - offset)), probe.Axes);
                    Assert.InRange(hint.RemainingDegrees!.Value, offset - 2, offset + 2);
                    if (Math.Abs(offset) >= 15)
                        Assert.Equal($"再{(offset > 0 ? "顺" : "逆")}时针转约 {Math.Abs(offset)}°", hint.Text);
                }
            }
        }
    }

    [Fact]
    public void Reference_WorksWhenTheFirstPointIsSkippedOrReRecorded()
    {
        var probe = new Probe(ProbeAxis.MinusY, ProbeAxis.PlusZ, tilt: 1);
        // 跳过第 17 点，从第 19 点（90°）开始：以它的名义角度为基准，第 20 点差 45°。
        var hint = Settle(19, [probe.Record(18)], Ten(probe.Read(2, 90)), probe.Axes);
        Assert.InRange(hint.RemainingDegrees!.Value, 40, 50);
        Assert.Equal("再顺时针转约 45°", hint.Text);

        // 重录基准点本身：改以同一面的其他点为基准，不与它自己的旧样本比较。
        var wrongAnchor = new RecordedManualPoint(16, probe.Read(2, 25));   // 原来记偏了 25°
        hint = Settle(16, [wrongAnchor, probe.Record(17), probe.Record(18)], Ten(probe.Read(2, 25)), probe.Axes);
        Assert.InRange(hint.RemainingDegrees!.Value, -30, -20);
        Assert.Equal(ManualGuideStage.Turn, hint.Stage);

        // 该面只有被重录的这一点：没有别的基准，方向任意。
        hint = Settle(16, [wrongAnchor], Ten(probe.Read(2, 200)), probe.Axes);
        Assert.Equal(ManualGuideStage.Ready, hint.Stage);
        Assert.Null(hint.RemainingDegrees);
    }

    // ---- 停稳与“可以记录” ----

    [Fact]
    public void FirstPointOfAFace_StartsAnywhereAndIsReadyOnceSteady()
    {
        var probe = new Probe(ProbeAxis.PlusX, ProbeAxis.PlusY, tilt: 0);
        var still = Ten(probe.Read(0, 77));
        var guide = new ManualPoseGuide();
        var first = guide.Evaluate(Input(0, [], still.Take(3).ToArray(), probe.Axes));
        Assert.Equal(ManualGuideStage.HoldStill, first.Stage);
        Assert.Equal("起始方向任意，停稳后记录（3/10）", first.Text);
        Assert.Equal(ManualGuideStage.HoldStill, guide.Evaluate(Input(0, [], still, probe.Axes)).Stage);   // 刚满 10 条，还没观察到停稳
        var ready = guide.Evaluate(Input(0, [], still, probe.Axes, now: 1));
        Assert.Equal(ManualGuideStage.Ready, ready.Stage);
        Assert.Equal("可以记录", ready.Text);

        // 换到下一面后同样如此，但必须真的翻过面。
        var recorded = new[] { probe.Record(7) };
        Assert.Equal(ManualGuideStage.Ready, Settle(8, recorded, Ten(probe.Read(1, 200)), probe.Axes).Stage);
    }

    [Fact]
    public void StayingInPlace_NeverSaysReady()
    {
        for (int face = 0; face < 6; face++)
            foreach (var dip in new[] { 20d, 45, 65 })
            {
                var probe = new Probe(ProbeAxis.PlusX, ProbeAxis.MinusZ, dip: dip, tilt: 0);
                var recorded = Enumerable.Range(0, 8).Select(k => probe.Record(face * 8 + k)).ToArray();
                // 同一面的下一点（第 1 点之后原地不动）。
                var hint = Settle(face * 8 + 1, recorded[..1], Ten(probe.Read(face, 0)), probe.Axes);
                Assert.Equal(ManualGuideStage.Turn, hint.Stage);
                // 整面转完后没有翻面。
                int next = (face + 1) % 6;
                hint = Settle(next * 8, recorded, Ten(probe.Read(face, 315)), probe.Axes);
                Assert.Equal(ManualGuideStage.ChangeFace, hint.Stage);
                Assert.Contains(ManualPoses.Faces[next].Name, hint.Text);
                // 目标面已有基准点时同样要先翻面。
                hint = Settle(next * 8 + 1, [probe.Record(next * 8), .. recorded], Ten(probe.Read(face, 315)), probe.Axes);
                Assert.Equal(ManualGuideStage.ChangeFace, hint.Stage);
            }
    }

    [Fact]
    public void TenNewReadingsAreRequired_AndProgressIsShown()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, tilt: 0);
        var recorded = new[] { probe.Record(0) };
        var at45 = Ten(probe.Read(0, 45));
        var hint = Settle(1, recorded, at45.Take(9).ToArray(), probe.Axes);
        Assert.Equal(ManualGuideStage.HoldStill, hint.Stage);
        Assert.Equal("已到位，请停稳（9/10）", hint.Text);
        Assert.Equal(ManualGuideStage.Ready, Settle(1, recorded, at45, probe.Axes).Stage);
        Assert.Equal(ManualGuideStage.Waiting, Settle(1, recorded, [], probe.Axes).Stage);
    }

    [Fact]
    public void StillTurning_IsNotReady_AtLowOrHighSampleRates()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, tilt: 0, dip: 30);
        var recorded = new[] { probe.Record(0) };
        // 慢速设备：10 条读数之间转了 18°，最后停在目标附近。
        var sweeping = Enumerable.Range(0, 10).Select(i => probe.Read(0, 27 + 2 * i)).ToArray();
        Assert.Equal(ManualGuideStage.HoldStill, Settle(1, recorded, sweeping, probe.Axes).Stage);

        // 高速设备：10 条读数只有几毫秒，每次看到的都几乎不动，但方向一直以 20°/s 变化。
        var guide = new ManualPoseGuide();
        for (double t = 0; t <= .9; t += .2)
            Assert.Equal(ManualGuideStage.HoldStill,
                guide.Evaluate(Input(1, recorded, Ten(probe.Read(0, 36 + 20 * t)), probe.Axes, t)).Stage);
        // 停下来后才提示；换点后重新观察。
        Assert.Equal(ManualGuideStage.HoldStill, guide.Evaluate(Input(1, recorded, Ten(probe.Read(0, 45)), probe.Axes, 1)).Stage);
        Assert.Equal(ManualGuideStage.Ready, guide.Evaluate(Input(1, recorded, Ten(probe.Read(0, 45)), probe.Axes, 2)).Stage);
        guide.Restart();
        Assert.Equal(ManualGuideStage.HoldStill, guide.Evaluate(Input(1, recorded, Ten(probe.Read(0, 45)), probe.Axes, 2.2)).Stage);
    }

    [Fact]
    public void ReRecordingTheJustRecordedPoint_DoesNotRequireMoving()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, tilt: 0);
        var recorded = new[] { probe.Record(0), probe.Record(1) };
        Assert.Equal(ManualGuideStage.Ready, Settle(1, recorded, Ten(probe.Read(0, 45)), probe.Axes).Stage);
    }

    [Fact]
    public void FollowingTheHints_CompletesAllFortyEightPoints()
    {
        foreach (var dip in new[] { 20d, 45, 60 })
        {
            var probe = new Probe(ProbeAxis.MinusX, ProbeAxis.PlusZ, leftHanded: true, dip: dip, tilt: 1.5, seed: (int)dip);
            var recorded = new List<RecordedManualPoint>();
            double heading = 200;   // 起始方向任意；每行沿用转动后的实际方向
            for (int? target = 0; target is { } point; target = ManualPoses.NextUnrecorded(recorded.Select(r => r.Point).ToArray(), point))
            {
                int face = point / 8;
                ManualGuidance hint = null!;
                for (int step = 0; step < 6; step++)
                {
                    hint = Settle(point, [.. recorded], Ten(probe.Read(face, heading)), probe.Axes);
                    if (hint.Stage != ManualGuideStage.Turn) break;
                    heading += Math.Round(hint.RemainingDegrees!.Value / 5) * 5;
                }
                Assert.True(hint.Stage == ManualGuideStage.Ready, $"倾角 {dip}° 第 {point + 1} 点：{hint.Text}");
                recorded.Add(new RecordedManualPoint(point, probe.Read(face, heading)));
            }
            Assert.Equal(48, recorded.Count);
        }
    }

    // ---- 退回只显示示意图 ----

    [Fact]
    public void FallsBackToTheDrawing_WithAReason()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, tilt: 0);
        var recorded = new[] { probe.Record(0) };
        var good = Ten(probe.Read(0, 45));

        void Fallback(ManualGuidance hint, string reason)
        {
            Assert.Equal(ManualGuideStage.DrawingOnly, hint.Stage);
            Assert.Null(hint.RemainingDegrees);
            Assert.Contains(reason, hint.Text);
            Assert.DoesNotContain("可以记录", hint.Text);
        }
        Fallback(Settle(1, recorded, good, null), "未设定");
        Fallback(new ManualPoseGuide().Evaluate(Input(1, recorded, good, probe.Axes, age: 6)), "读数中断");
        Fallback(new ManualPoseGuide().Evaluate(Input(0, [], [], probe.Axes, age: 6)), "读数中断");
        // 无效数值可能出现在任一组（双三轴的第二组也会被一起记录）。
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity })
            Fallback(Settle(1, recorded, [.. good.Take(9), [1, bad, 3]], probe.Axes), "无效");
        Fallback(Settle(1, recorded, [.. good.Take(9), [.. good[0], 1, 2, double.NaN]], probe.Axes), "无效");
        Fallback(Settle(1, recorded, Ten([0, 0, 0]), probe.Axes), "无效");

        var steep = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, dip: 80, tilt: 0);
        Fallback(Settle(1, [steep.Record(0)], Ten(steep.Read(0, 45)), steep.Axes), "水平分量太小");
        Fallback(Settle(0, [], Ten(steep.Read(0, 45)), steep.Axes), "水平分量太小");
    }

    [Fact]
    public void RecoversAfterAnInvalidOrInterruptedReading_ButObservesSteadinessAgain()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, tilt: 0);
        var recorded = new[] { probe.Record(0) };
        var good = Ten(probe.Read(0, 45));
        var guide = new ManualPoseGuide();
        guide.Evaluate(Input(1, recorded, good, probe.Axes, 0));
        Assert.Equal(ManualGuideStage.Ready, guide.Evaluate(Input(1, recorded, good, probe.Axes, 1)).Stage);
        Assert.Equal(ManualGuideStage.DrawingOnly, guide.Evaluate(Input(1, recorded, good, probe.Axes, 7, age: 6)).Stage);
        Assert.Equal(ManualGuideStage.HoldStill, guide.Evaluate(Input(1, recorded, good, probe.Axes, 7.2)).Stage);
        Assert.Equal(ManualGuideStage.Ready, guide.Evaluate(Input(1, recorded, good, probe.Axes, 8.2)).Stage);
    }

    [Fact]
    public void NonFiniteRecordedPoint_IsNotUsedAsReference()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, tilt: 0);
        var recorded = new[] { new RecordedManualPoint(0, [double.NaN, 1, 1]), probe.Record(1) };
        Assert.InRange(Settle(2, recorded, Ten(probe.Read(0, 45)), probe.Axes).RemainingDegrees!.Value, 43, 47);
    }

    [Fact]
    public void ReadingThatDoesNotFitTheFace_OnlySuggestsAMismatch()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX, dip: 50, tilt: 0);
        var recorded = Enumerable.Range(0, 8).Select(k => probe.Record(k)).ToArray();
        // 应当头朝下，但仍是头朝上并转了一个方向。
        var hint = Settle(8, recorded, Ten(probe.Read(0, 120)), probe.Axes);
        Assert.Equal(ManualGuideStage.Mismatch, hint.Stage);
        Assert.Contains("姿态可能不符", hint.Text);
        // 不声称识别出实际是哪个面。
        Assert.All(ManualPoses.Faces, f => Assert.DoesNotContain(f.Name, hint.Text));
        Assert.Null(hint.RemainingDegrees);
    }

    [Fact]
    public void AllRecorded_AsksToSelectAPointForReRecording()
    {
        var probe = new Probe(ProbeAxis.PlusZ, ProbeAxis.PlusX);
        var hint = Settle(null, Enumerable.Range(0, 48).Select(p => probe.Record(p)).ToArray(), Ten(probe.Read(5, 315)), probe.Axes);
        Assert.Equal(ManualGuideStage.Complete, hint.Stage);
        Assert.Contains("先在格子里选", hint.Text);
    }

    // ---- 方向互相抵消 ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]    // 均值接近零但不为零
    [InlineData(-0.01)]
    public void OppositeDirectionsInTheBuffer_AreNotSteady(double drift)
    {
        var axes = ProbeAxes.Create(ProbeAxis.PlusZ, ProbeAxis.PlusY, false)!;
        var recent = Enumerable.Range(0, 10).Select(i => new[] { 0, i < 5 ? -50000d : 50000 + drift, 0 }).ToArray();
        var guidance = Settle(0, [], recent, axes);
        Assert.Equal(ManualGuideStage.HoldStill, guidance.Stage); // 不说“可以记录”，也不当成无效读数
        Assert.DoesNotContain("可以记录", guidance.Text);

        Assert.Equal(ManualGuideStage.Ready, Settle(0, [], Ten([0, 50000, 0]), axes).Stage);
    }

    [Fact]
    public void AfterOppositeDirections_SteadinessIsTimedFromScratch()
    {
        var axes = ProbeAxes.Create(ProbeAxis.PlusZ, ProbeAxis.PlusY, false)!;
        var opposite = Enumerable.Range(0, 10).Select(i => new[] { 0, i < 5 ? -50000d : 50000, 0 }).ToArray();
        var guide = new ManualPoseGuide();
        Assert.Equal(ManualGuideStage.HoldStill, guide.Evaluate(Input(0, [], opposite, axes, 0)).Stage);
        Assert.Equal(ManualGuideStage.HoldStill, guide.Evaluate(Input(0, [], Ten([0, 50000, 0]), axes, .6)).Stage);
        Assert.Equal(ManualGuideStage.Ready, guide.Evaluate(Input(0, [], Ten([0, 50000, 0]), axes, 1.2)).Stage);
    }
}
