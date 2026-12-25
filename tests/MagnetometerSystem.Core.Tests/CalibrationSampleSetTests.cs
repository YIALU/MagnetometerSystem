using MagnetometerSystem.Core.Calibration;

namespace MagnetometerSystem.Core.Tests;

/// <summary>拟合样本集：换一批时样本、单位、来源和代号一起替换，带旧代号的修改不生效，两组样本逐点对应。</summary>
public class CalibrationSampleSetTests
{
    [Fact]
    public void ReplaceSwapsSamplesUnitSourceAndMapTogetherAndAdvancesTheGeneration()
    {
        var set = new CalibrationSampleSet();
        Assert.Equal(0, set.Generation);
        Assert.Equal("", set.Unit);
        Assert.Equal("", set.SourceKey);
        Assert.Null(set.Map);

        int[] map = [3, 1, 2];
        var generation = set.Replace([[1, 2, 3], [4, 5, 6]], [[7, 8, 9]], "uT", 6, "session\u0001a", map);
        map[0] = 0;   // 调用方之后改自己的数组，不影响记下的通道

        Assert.Equal(1, generation);
        Assert.Equal(generation, set.Generation);
        Assert.Equal(2, set.Count);
        Assert.Equal("uT", set.Unit);
        Assert.Equal(6, set.ChannelCount);
        Assert.Equal("session\u0001a", set.SourceKey);
        Assert.Equal(new[] { 3, 1, 2 }, set.Map);
        var snapshot = set.Snapshot();
        Assert.Equal([[1d, 2, 3], [4d, 5, 6]], snapshot.First);
        Assert.Equal([[7d, 8, 9]], snapshot.Second);
        Assert.Equal(("uT", 6, generation), (snapshot.Unit, snapshot.ChannelCount, snapshot.Generation));

        // 导入文件：没有通道映射，默认不记来源。
        Assert.Equal(2, set.Replace([[1, 1, 1]], [], "nT", 3));
        Assert.Null(set.Map);
        Assert.Equal("", set.SourceKey);
        Assert.Empty(set.Snapshot().Second);
    }

    [Fact]
    public void ChangesWithAnOldGenerationAreIgnored()
    {
        var set = new CalibrationSampleSet();
        var old = set.Replace([], [], "nT", 3);
        Assert.Equal(1, set.TryAdd(old, [1, 2, 3]));

        var current = set.Replace([], [], "nT", 3);
        Assert.Equal(-1, set.TryAdd(old, [4, 5, 6]));
        Assert.Null(set.TryRecordPoint(old, 0, [4, 5, 6]));
        Assert.Null(set.TryUndoPoint(old));
        Assert.Equal(-1, set.TryClear(old));
        Assert.Equal(0, set.Count);

        Assert.Equal(1, set.TryAdd(current, [7, 8, 9]));
        set.Invalidate();   // 释放时作废：之后带这一批代号的追加也不生效
        Assert.Equal(-1, set.TryAdd(current, [1, 1, 1]));
        Assert.Equal(0, set.Count);
        Assert.Equal(current + 1, set.Generation);
    }

    private static double[] V(double v) => [v, v, v];

    private static void AssertPoints(CalibrationSampleSet set, params (int Point, double Value)[] expected)
    {
        var records = set.ManualPointRecords(out var last);
        Assert.Equal(expected, records.Select(r => (r.Point, r.Sample[0])));
        // 拟合用的两组样本与点号逐一对应。
        var snapshot = set.Snapshot();
        Assert.Equal(expected.Select(e => V(e.Value)), snapshot.First);
        Assert.Equal(expected.Select(e => V(e.Value * 10)), snapshot.Second);
        Assert.Equal(expected.Length, set.Count);
        if (expected.Length == 0) Assert.Null(last);
    }

    [Fact]
    public void RecordingSkippingReplacingAndUndoingKeepPointsAndBothGroupsAligned()
    {
        var set = new CalibrationSampleSet();
        var generation = set.Replace([], [], "nT", 6, manualPoints: true);
        ManualPointChange Record(int point, double v) => set.TryRecordPoint(generation, point, V(v), V(v * 10))!;

        Assert.Equal(new ManualPointChange(0, 0, 1, false), Record(0, 1));
        Record(1, 2);
        Assert.Equal(new ManualPointChange(5, 2, 3, false), Record(5, 3));   // 跳过 2～4
        Record(3, 4);                                                        // 换顺序
        AssertPoints(set, (0, 1), (1, 2), (5, 3), (3, 4));

        // 重录：替换该点的两组样本，不追加，也不影响其他点。
        Assert.Equal(new ManualPointChange(1, 1, 4, true), Record(1, 20));
        AssertPoints(set, (0, 1), (1, 20), (5, 3), (3, 4));
        set.ManualPointRecords(out var last);
        Assert.Equal(1, last);

        // 撤销重录：恢复原来的样本；再撤销则去掉最后加入的点。
        Assert.Equal(new ManualPointChange(1, 1, 4, true), set.TryUndoPoint(generation));
        AssertPoints(set, (0, 1), (1, 2), (5, 3), (3, 4));
        Assert.Equal(new ManualPointChange(3, 3, 3, false), set.TryUndoPoint(generation));
        AssertPoints(set, (0, 1), (1, 2), (5, 3));
        set.ManualPointRecords(out last);
        Assert.Equal(5, last);

        Assert.Equal(3, set.TryClear(generation));
        AssertPoints(set);
        Assert.Null(set.TryUndoPoint(generation));      // 没有可撤销的点
        Record(0, 7);                                   // 清空后同一批仍可继续记录
        AssertPoints(set, (0, 7));
        Assert.Equal("nT", set.Unit);
    }

    [Fact]
    public void ANewBatchForgetsRecordedPoints()
    {
        var set = new CalibrationSampleSet();
        var generation = set.Replace([], [], "nT", 6, manualPoints: true);
        set.TryRecordPoint(generation, 0, V(1), V(10));

        // 连续采集、导入文件或会话的样本没有点号，也不能按点撤销。
        generation = set.Replace([V(1), V(2)], [V(10), V(20)], "nT", 6);
        Assert.Empty(set.ManualPointRecords(out var last));
        Assert.Null(last);
        Assert.Null(set.TryUndoPoint(generation));
        Assert.Equal(2, set.Count);

        generation = set.Replace([], [], "nT", 6, manualPoints: true);
        set.TryRecordPoint(generation, 0, V(1), V(10));
        set.Invalidate();
        Assert.Empty(set.ManualPointRecords(out _));
        Assert.Null(set.TryUndoPoint(set.Generation));
    }

    [Fact]
    public void SnapshotIsACopy()
    {
        var set = new CalibrationSampleSet();
        var generation = set.Replace([[1, 2, 3]], [], "nT", 3);
        var snapshot = set.Snapshot();
        snapshot.First.Clear();
        set.TryAdd(generation, [4, 5, 6]);

        Assert.Empty(snapshot.First);
        Assert.Equal(2, set.Snapshot().First.Count);
    }

    [Fact]
    public async Task ConcurrentAddsAndSnapshotsStayConsistent()
    {
        var set = new CalibrationSampleSet();
        var generation = set.Replace([], [], "nT", 6);
        const int perWriter = 2000;
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < perWriter; i++) set.TryAdd(generation, [w, i, 0], [w, i, 1]);
        })).ToArray();
        while (!writers.All(t => t.IsCompleted))
        {
            var snapshot = set.Snapshot();
            Assert.Equal(snapshot.First.Count, snapshot.Second.Count);
        }
        await Task.WhenAll(writers);

        Assert.Equal(4 * perWriter, set.Count);
        var final = set.Snapshot();
        Assert.All(final.First.Zip(final.Second), pair => Assert.Equal(pair.First[..2], pair.Second[..2]));
    }
}
