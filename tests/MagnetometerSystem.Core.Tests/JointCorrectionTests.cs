using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Tests;

public sealed class JointCorrectionTests
{
    private static OrthogonalityParams Profile() => new()
    {
        Id = "pair", SampleCount = 48, Unit = "μT", Offset = [1, 2, 3],
        CompensationMatrix = [2, 0, 0, 0, 3, 0, 0, 0, 4],
        Joint = new(new OrthogonalityParams
        {
            Id = "probe2", SampleCount = 48, Unit = "uT", Offset = [10, 20, 30],
            CompensationMatrix = [2, 0, 0, 0, 3, 0, 0, 0, 4]
        }, [0, -1, 0, 1, 0, 0, 0, 0, 1], [2, -3, 4], 50, 48, 48, 39.99)
    };

    private static readonly double[] Raw = [25, 26, 7, 3, 37, 5, 15];
    private static readonly double[] Expected = [25, 7, 16, 4, 32, 9, -16];
    private static readonly string[] Units = ["°C", "uT", "µT", "μT", "uT", "uT", "uT"];
    private static readonly int[] First = [3, 5, 2], Second = [6, 1, 4];
    private readonly OrthogonalityCorrector _corrector = new();

    [Fact]
    public async Task DisplayAndBatchFreezeThePairAndReapplyFromOriginalOnly()
    {
        // 内参输出 [4,9,16]、[10,18,28]，仅后者绕 Z 轴 +90° 再平移为 [-16,7,32]。
        var p = Profile();
        var display = new AcquisitionDisplay(correct: true, first: p, firstChannels: "3,5,2", secondChannels: "6,1,4");
        var snapshot = new OrthogonalityCorrectionSnapshot(p, null, First, Second);
        p.Offset[0] = 10;
        p.Joint!.Second.CompensationMatrix[0] = 99;
        p.Joint.Rotation[1] = 0;
        p.Joint.Translation[0] = 0;
        var raw = new MagnetometerReading
        {
            Id = 7, SessionId = "session", SensorType = SensorType.Generic, Timestamp = DateTime.UtcNow,
            ChannelValues = Raw.ToArray()
        };
        var live = display.Apply(_corrector, raw, Units);
        Assert.Equal(Expected, live.ChannelValues);
        Assert.Equal(Raw, live.OriginalChannelValues);
        Assert.True(live.IsOrthogonalityCorrected);
        Assert.Equal(raw.Timestamp, live.Timestamp);
        Assert.Equal(raw.SessionId, live.SessionId);
        var reapplied = display.Apply(_corrector, live, Units);
        Assert.Equal(Expected, reapplied.ChannelValues);
        Assert.Equal(Raw, reapplied.OriginalChannelValues);
        Assert.NotSame(live.OriginalChannelValues, reapplied.OriginalChannelValues);
        foreach (var item in await snapshot.ApplyBatchAsync(_corrector, [raw, live]))
        {
            Assert.Equal(Expected, item.CorrectedValues);
            Assert.Equal(raw.Id, item.OriginalReadingId);
            Assert.Equal(raw.Timestamp, item.Timestamp);
            Assert.Equal(snapshot.VersionId, item.CorrectionProfileId);
        }
        Assert.Same(raw, new AcquisitionDisplay(correct: false, first: p).Apply(_corrector, raw, Units));
        Assert.Equal(Raw, raw.ChannelValues);
        Assert.Null(raw.OriginalChannelValues);
        Assert.False(raw.IsOrthogonalityCorrected);
    }

    [Fact]
    public void VersionIncludesAlignmentReferenceBothProbesAndMapping()
    {
        string Version(OrthogonalityParams p) => new OrthogonalityCorrectionSnapshot(p, null, First, Second).VersionId;
        var p = Profile();
        var initial = Version(p);
        Assert.Contains("联合", OrthogonalityCorrectionSnapshot.DisplayName(initial));
        p.Name = "renamed";
        p.Joint!.Second.Name = "second";
        Assert.Equal(initial, Version(p));
        Assert.NotEqual(initial, new OrthogonalityCorrectionSnapshot(p, null, First, [1, 6, 4]).VersionId);
        p.Joint = p.Joint with { Rotation = [1, 0, 0, 0, 1, 0, 0, 0, 1] };
        Assert.NotEqual(initial, Version(p));
        p = Profile();
        p.Joint!.Translation[2]++;
        Assert.NotEqual(initial, Version(p));
        p = Profile();
        p.Joint!.Second.Offset[0]++;
        Assert.NotEqual(initial, Version(p));
        p = Profile();
        p.Joint = p.Joint! with { ReferenceField = 51 };
        Assert.NotEqual(initial, Version(p));
    }

    [Fact]
    public void RejectsIncompleteMixedOrMismatchedPairs()
    {
        var p = Profile();
        var raw = new MagnetometerReading { ChannelValues = Raw.ToArray() };
        var single = new OrthogonalityParams { Unit = "uT" };
        Assert.Throws<ArgumentException>(() => _corrector.ApplyToReading(p, null, raw, First));
        Assert.Throws<ArgumentException>(() => _corrector.ApplyToReading(p, single, raw, First, Second));
        Assert.Throws<ArgumentException>(() => _corrector.ApplyToReading(single, p, raw, First, Second));
        Assert.Throws<ArgumentException>(() => _corrector.ApplyToReading(p, null, raw, First, [1, 2, 3]));
        Assert.Throws<ArgumentException>(() => new OrthogonalityCorrectionSnapshot(p, null, First));
        Assert.Throws<ArgumentException>(() => new OrthogonalityCorrectionSnapshot(p, single, First, Second));
        var display = new AcquisitionDisplay(correct: true, first: p, firstChannels: "3,5,2", secondChannels: "6,1,4");
        foreach (var invalidUnit in new[] { "nT", "", "°C" })
        {
            var units = Units.ToArray();
            foreach (var i in Second) units[i] = invalidUnit;
            Assert.Throws<ArgumentException>(() => display.Apply(_corrector, raw, units));
        }
        raw.ChannelValues[4] = double.NaN;
        Assert.Throws<ArgumentException>(() => display.Apply(_corrector, raw, Units));
        Assert.False(raw.IsOrthogonalityCorrected);
        Assert.Null(raw.OriginalChannelValues);
    }

    [Fact]
    public void RefusesNonRigidNonFiniteOrUnqualifiedProfilesBeforeApplying()
    {
        var p = Profile();
        var joint = p.Joint!;
        var nested = Profile();
        foreach (var invalid in new[]
        {
            joint with { MaximumNt = 40 }, joint with { MaximumNt = -1 }, joint with { MaximumNt = double.NaN },
            joint with { TotalCount = 49 }, joint with { ValidCount = 47 },
            joint with { ReferenceField = 0 }, joint with { ReferenceField = double.PositiveInfinity },
            joint with { Rotation = [0, 1, 0, 1, 0, 0, 0, 0, 1] }, // 镜像
            joint with { Rotation = [2, 0, 0, 0, .5, 0, 0, 0, 1] }, // det=1 仍含缩放
            joint with { Rotation = [double.NaN, 0, 0, 0, 1, 0, 0, 0, 1] },
            joint with { Translation = [1, 2] }, joint with { Translation = [1, 2, double.NaN] },
            joint with { Second = nested }, joint with { Second = null! },
            joint with { Second = new OrthogonalityParams { Unit = "nT", SampleCount = 48 } }
        })
        {
            p.Joint = invalid;
            Assert.Throws<ArgumentException>(p.Validate);
        }
        p.Joint = joint;
        p.Validate();
        foreach (var incomplete in new[] { 43, 47, 49, 99 })
        {
            var shortBatch = Profile();
            shortBatch.SampleCount = shortBatch.Joint!.Second.SampleCount = incomplete;
            shortBatch.Joint = shortBatch.Joint with { TotalCount = incomplete, ValidCount = incomplete };
            Assert.Throws<ArgumentException>(shortBatch.Validate);
        }
        joint.Second.Offset = [];
        Assert.Throws<ArgumentException>(p.Validate);
    }
}
