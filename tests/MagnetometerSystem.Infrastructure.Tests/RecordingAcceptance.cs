using System.IO;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.Tests;

/// <summary>只用于小样本，期望字节与读数由发送端给出。避免拿另一次解析当作唯一判据。</summary>
internal static class RecordingAcceptance
{
    public static Dictionary<string, byte[]> Snapshot(string directory) =>
        Directory.GetFiles(directory).ToDictionary(path => path, File.ReadAllBytes);

    public static void Unchanged(string directory, Dictionary<string, byte[]> snapshot)
    {
        Assert.Equal(snapshot.Keys.Order(), Directory.GetFiles(directory).Order());
        foreach (var (path, bytes) in snapshot) Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    public static async Task<SessionInfo> CheckAsync(AcquisitionEngine engine, IDataStorageService storage,
        string id, ProtocolConfig protocol, double[][] expected, params byte[][] segments)
    {
        Assert.False(engine.IsActive);
        Assert.Null(engine.ReceiveFault);
        Assert.Null(engine.DatabaseFault);
        Assert.Equal(segments.Sum(x => (long)x.Length), engine.ReceivedBytes);
        var saved = engine.SaveState;
        Assert.Equal(expected.Length, saved.Accepted);
        Assert.Equal(saved.Accepted, saved.Saved);
        Assert.Equal(0, saved.Pending);
        Assert.Equal(0, storage.WriteStatus.PendingReadings);
        var session = Assert.Single(await storage.GetSessionsAsync(), s => s.Id == id);
        Assert.NotNull(session.EndedAtUtc);
        Assert.Equal(expected.Length, session.TotalReadings);
        Assert.Equal(protocol.DerivedChannelNames, session.ChannelNames);
        Assert.Equal(protocol.DerivedChannelUnits, session.ChannelUnits);
        var rows = (await storage.GetReadingsAsync(id)).OrderBy(x => x.Id).ToArray();
        Assert.Equal(expected, rows.Select(x => x.ChannelValues).ToArray());
        Assert.All(rows, x => Assert.False(x.IsOrthogonalityCorrected));

        var file = Assert.IsType<RawProgress>(engine.RawProgress);
        Assert.True(file.Complete);
        Assert.Equal(engine.ReceivedBytes, file.Written);
        Assert.Equal(file.Written, file.Flushed);
        Assert.Equal(file.LastSequence, file.FlushedSequence);
        Assert.Equal(segments.Length, Directory.GetFiles(file.Directory, "rx-*.bin").Length);
        for (int n = 0; n < segments.Length; n++)
            Assert.Equal(segments[n], File.ReadAllBytes(Path.Combine(file.Directory, $"rx-{n + 1:D4}.bin")));

        long sequence = 0;
        var source = new RawRecordingReader(file.Directory);
        var report = source.Scan(block =>
        {
            Assert.Equal(++sequence, block.Sequence);
            Assert.Equal(segments[checked((int)block.Segment - 1)].AsSpan(checked((int)block.Offset), block.Count).ToArray(),
                block.Buffer.AsSpan(0, block.Count).ToArray());
        });
        Assert.True(report.Complete, string.Join(", ", report.Problems));
        Assert.Equal(Guid.Parse(id), report.SessionId);
        Assert.Equal(file.LastSequence, sequence);
        Assert.Equal(file.Flushed, report.VerifiedBytes);
        Assert.Equal(saved.Accepted, report.Accepted);
        Assert.Equal(saved.Saved, report.Saved);
        Assert.Equal(segments.Length, report.Segments.Count);
        Assert.All(report.Segments, s => Assert.True(s.Ended && s.Verified == s.Bytes && s.Checkpoint == s.Bytes));
        return session;
    }
}
