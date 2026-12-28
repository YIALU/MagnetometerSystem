using System.Text;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed partial class OfflineRestoreTests
{
    [Fact]
    public async Task SameFileNewMappingsAndAllRejectedNeverTouchSource()
    {
        await MakeAsync();
        var before = Snapshot();
        var config = Source.ReadProtocol()!;
        foreach (var (scale, shift, x) in new[] { (1d, 0d, 100d), (0.1, 0, 10), (0.1, -2, 8) })
        {
            config.FieldMappings[0].Scale = scale;
            config.FieldMappings[0].Offset = shift;
            var result = OfflineRestoreEngine.Restore(Source, config);
            Assert.Equal(2, result.Valid);
            Assert.Equal(1, result.Rejected);
            Assert.Equal([0L, 14L], result.Rows.Select(r => r.Offset).ToArray());
            Assert.Equal([14, 9], result.Rows.Select(r => r.Length).ToArray());
            Assert.All(result.Rows, r => Assert.Equal([x, 2, 3], r.Values));
            var bad = Assert.Single(result.Diagnostics);
            Assert.Equal(23, bad.Offset);
            Assert.Equal(8, bad.Length);
            Assert.Contains("为空", bad.Reason);
            Assert.Equal(@"100,,3\r\n", Source.ReadBytes(bad.Segment, bad.Offset, bad.Length).Text);
            Unchanged(before);
        }
        config.AsciiDelimiter = ";";
        var rejected = OfflineRestoreEngine.Restore(Source, config);
        Assert.Equal(0, rejected.Valid);
        Assert.Equal(3, rejected.Rejected);
        Assert.Equal(2, OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!).Valid);
        Unchanged(before);
    }

    [Fact]
    public async Task ARelocatedReadOnlyCopyReplaysSingleBytesAndRandomSplitsAtTheRightTick()
    {
        var rng = new Random(214);
        var blocks = new List<ReceivedBlock>();
        var bytes = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(Lines, 12)));
        for (int at = 0; at < bytes.Length;)
        {
            int n = Math.Min(at < Lines.Length ? 1 : rng.Next(1, 25), bytes.Length - at);
            blocks.Add(new(blocks.Count + 1, 1, Start.AddSeconds(blocks.Count), bytes[at..(at + n)], at));
            at += n;
        }
        await MakeAsync(null, blocks.ToArray());
        var moved = Path.Combine(_root, "moved");
        Directory.Move(_dir, moved);
        _dir = moved;
        var before = Snapshot();
        try
        {
            foreach (string path in before.Keys) File.SetAttributes(path, FileAttributes.ReadOnly);
            var replay = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
            Assert.True(replay.Report.Complete);
            Assert.Equal(24, replay.Valid);
            Assert.Equal(12, replay.Rejected);
            foreach (var row in replay.Rows)
            {
                long end = row.Offset + row.Length;
                var stamp = blocks.First(b => b.ElapsedTicks + b.Data.Length >= end);
                Assert.Equal(stamp.Sequence, row.BlockSequence);
                Assert.Equal(stamp.ReceivedAtUtc, row.ReceivedUtc);
                Assert.Equal(stamp.ElapsedTicks, row.ElapsedTicks);
                Assert.Equal([100d, 2, 3], row.Values);
            }
            Unchanged(before);
        }
        finally { foreach (string path in before.Keys) File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public async Task PreviewUsesBlockContainingLastByteAndCannotJoinAcrossDisconnect()
    {
        await MakeAsync(null, new(1, 1, Start, "1,2,"u8.ToArray(), 5),
            new(2, 1, Start.AddSeconds(1), "3\n4,5,6\n7,"u8.ToArray(), 6),
            new(0, 1, Start.AddSeconds(1), [], 6),
            new(3, 2, Start.AddSeconds(1), "8,9\n1,2,3\n"u8.ToArray(), 7),
            new(4, 2, Start, "4,5,6\n"u8.ToArray(), 8));
        var result = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        Assert.True(result.Report.Complete);
        Assert.Equal(4, result.Valid);
        Assert.Equal(1, result.Partial);
        Assert.Equal(1, result.Rejected);
        var received = Start.AddSeconds(1);
        Assert.Equal(new[] { received, received.AddTicks(1), received.AddTicks(2), Start },
            result.Rows.Select(r => r.TimestampUtc));
        Assert.Equal([2L, 2, 3, 4], result.Rows.Select(r => r.BlockSequence).ToArray());
        Assert.Equal(6, result.Rows[0].ElapsedTicks);
        Assert.Equal(2, result.Rows[2].Segment);
        Assert.Equal(4, result.Rows[2].Offset);
    }

    [Theory]
    [InlineData("235959", 0, -1)]
    [InlineData("000000", -1, 0)]
    [InlineData("120000", 0, 43200)]
    [InlineData("000000", 43200, 0)]
    public async Task DeviceDateIsResolvedRelativeToFrameEndNotAnalysisDay(string clock, int delta, int expected)
    {
        var payload = $" {clock} SC01 STATION 07 4 3125 3124 3123 3129 1.23 2.34 3.45 4.56";
        int length = payload.Length + 2;
        var frame = Encoding.ASCII.GetBytes("$" + length + "\n" + length + payload + "\nack\n");
        var received = Start.Date.AddSeconds(delta);
        await MakeAsync(ProtocolConfig.CreateCtmbs3X2000(),
            new(1, 1, received.AddDays(-1), frame[..^1], 5), new(2, 1, received, frame[^1..], 6));
        var row = Assert.Single(OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!).Rows);
        Assert.Equal(received, row.ReceivedUtc);
        Assert.Equal(Start.Date.AddSeconds(expected), row.DeviceUtc);
        Assert.Equal(row.DeviceUtc, row.TimestampUtc);
    }

    [Fact]
    public async Task InvalidFrameIndexDoesNotSuppressReparseOrAllowUnindexedTail()
    {
        await MakeAsync();
        Corrupt(FileAt("frames.idx"), 50);
        File.AppendAllText(FileAt("rx-0001.bin"), "4,5,6\n");
        var result = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        Assert.False(result.Report.Complete);
        Assert.Equal(6, result.Report.UnindexedBytes);
        Assert.Equal(2, result.Valid);
        Assert.NotNull(result.Report.FrameError);
    }

    [Fact]
    public async Task EarlyBinaryRejectionReportsOnlyBytesAlreadyDelivered()
    {
        await MakeAsync(ProtocolConfig.CreateCct5Gradiometer(),
            new ReceivedBlock(1, 1, Start, [0xff, 0x5a, 0]));
        var result = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        Assert.Equal(0, result.Valid);
        var bad = Assert.Single(result.Diagnostics, item => item.Kind == "拒收");
        Assert.Equal(3, bad.Length);
        Assert.Equal("FF 5A 00", Source.ReadBytes(bad.Segment, bad.Offset, bad.Length).Hex);
    }

    [Fact]
    public async Task BinaryRejectionDoesNotPreventResynchronization()
    {
        var good = Convert.FromHexString("AA550C0000C8420000004000004040390D");
        var bad = good.ToArray();
        bad[^2] ^= 1;
        await MakeAsync(ProtocolConfig.CreateDefaultBinaryTriaxialSegments(),
            new ReceivedBlock(1, 1, Start, [0, 255, ..bad, ..good]));
        var result = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        Assert.True(result.Rejected > 0);
        Assert.Equal(2 + bad.Length, Assert.Single(result.Rows).Offset);
        Assert.Contains(result.Diagnostics, d => d.Offset == 2 && d.Length == bad.Length);
    }
}
