using System.Text;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed partial class HeadlessAcquisitionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cct5EarlyRejectionStaysWithinTheDeliveredSegment(bool reconnect)
    {
        var recorder = Catalog.Create();
        var protocol = ProtocolConfig.CreateCct5Gradiometer();
        using var peer = await StartAsync([0xff, 0x5a, 0], protocol, recorder, reconnect: reconnect);
        if (reconnect)
        {
            peer.Close();
            using var next = await _listener.AcceptTcpClientAsync().WaitAsync(Limit);
            var valid = Convert.FromHexString("FF5AA1249165000000401C4600409C460060EA4600401C47" +
                "0050434700606A4700B8884700409C47C2A933");
            await next.GetStream().WriteAsync(valid);
            await WaitForBytesAsync(3 + valid.Length);
            await Engine.StopAsync().WaitAsync(Limit);
        }
        else await Engine.StopAsync().WaitAsync(Limit);

        Assert.True(recorder.Progress.Complete);
        var reader = new RawRecordingReader(recorder.Location);
        var report = reader.Scan();
        Assert.Null(report.FrameError);
        Assert.True(report.Complete);
        var frames = Frames(recorder.Location, Assert.Single(await _storage.GetSessionsAsync()).Id);
        var bad = Assert.Single(frames, f => f.Kind == RawFrameKind.Rejected);
        Assert.Equal((1L, 0L, 3), (bad.Segment, bad.Offset, bad.Length));
        Assert.Equal(frames, report.OriginalFrames);
        if (reconnect)
        {
            var good = Assert.Single(frames, f => f.Kind == RawFrameKind.Accepted);
            Assert.Equal((2L, 0L, protocol.TotalFrameLength), (good.Segment, good.Offset, good.Length));
        }

        // 模拟 v0.7.1 将定长候选的预计长度写入拒收行，兼容读取不能改写索引。
        var path = Path.Combine(recorder.Location, "frames.idx");
        var bytes = File.ReadAllBytes(path);
        const int row = RawIndex.HeaderSize;
        Assert.Equal(RawFrameKind.Rejected, frames[0].Kind);
        void Replace(RawFrameKind kind, long offset, int length)
        {
            BitConverter.GetBytes((int)kind).CopyTo(bytes, row);
            BitConverter.GetBytes(offset).CopyTo(bytes, row + 16);
            BitConverter.GetBytes(kind == RawFrameKind.Accepted ? 1L : 0).CopyTo(bytes, row + 24);
            BitConverter.GetBytes(length).CopyTo(bytes, row + 32);
            RawIndex.Seal(bytes.AsSpan(row, BitConverter.ToInt32(bytes, row + 4)));
            File.WriteAllBytes(path, bytes);
        }
        Replace(RawFrameKind.Rejected, 0, protocol.TotalFrameLength);
        var legacy = reader.Scan();
        Assert.True(legacy.Complete, legacy.FrameError);
        Assert.Equal(frames, legacy.OriginalFrames);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        foreach (var kind in Enum.GetValues<RawFrameKind>().Where(k => k != RawFrameKind.Rejected))
        {
            Replace(kind, 0, protocol.TotalFrameLength);
            Assert.NotNull(reader.Scan().FrameError);
        }
        foreach (var (at, length) in new[] { (-1, 43), (3, 43), (1, 43), (0, 0), (0, -1), (0, int.MaxValue) })
        {
            Replace(RawFrameKind.Rejected, at, length);
            Assert.NotNull(reader.Scan().FrameError);
        }
    }

    [Fact]
    public async Task OfflineWorkWhileReceivingCannotPublishSendOrModifyEitherSession()
    {
        var old = Catalog.Create();
        using (var first = await StartAsync("1,2,3\n4,5,6\n"u8.ToArray(), recorder: old))
            await Engine.StopAsync().WaitAsync(Limit);

        var session = Assert.Single(await _storage.GetSessionsAsync());
        var reference = (await _storage.GetReadingsAsync(session.Id)).OrderBy(r => r.Id).ToArray();
        await _storage.SaveCorrectedReadingsAsync(reference.Select(r =>
            CorrectedReading.FromOriginal(r, r.ChannelValues.Select(v => v + 10).ToArray(), "calibrated")));
        var corrections = await _storage.GetCorrectedReadingsAsync(session.Id);
        Assert.Equal(2, corrections.Count);
        var before = Directory.GetFiles(old.Location).ToDictionary(path => path, File.ReadAllBytes);
        _accepted.Clear();
        int displayed = 0;
        _bus.ProcessedReadingReceived += _ => Interlocked.Increment(ref displayed);
        var current = Catalog.Create();
        using var live = await StartAsync([], recorder: current);
        var input = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("7,8,9\n", 1000)));
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = Task.Run(() =>
        {
            var source = new RawRecordingReader(old.Location);
            var replay = OfflineRestoreEngine.Restore(source, source.ReadProtocol()!, _ =>
            {
                started.TrySetResult();
                Assert.True(release.Wait(Limit));
            });
            Assert.True(replay.Report.Complete);
            Assert.Equal(reference.Select(r => r.TimestampUtc), replay.Rows.Select(r => r.TimestampUtc));
            Assert.Equal(reference.Select(r => r.ChannelValues).ToArray(), replay.Rows.Select(r => r.Values).ToArray());
            OfflineCsvExporter.Save(source, replay, Path.Combine(_directory, "restored.csv"), true);
        });
        try
        {
            await started.Task.WaitAsync(Limit);
            await live.GetStream().WriteAsync(input);
            await WaitUntilAsync(() => Engine.SaveState.Accepted >= 1);
        }
        finally { release.Set(); }
        await job.WaitAsync(Limit);
        Assert.Equal(0, live.Available);
        await WaitForBytesAsync(input.Length);
        await Engine.StopAsync().WaitAsync(Limit);
        var second = Assert.Single(await _storage.GetSessionsAsync(), s => s.Id != session.Id);
        await CheckRowsAsync(second, Enumerable.Repeat(new double[] { 7, 8, 9 }, 1000).ToArray());
        Assert.Equal(1000, displayed);
        Assert.Equal(input, File.ReadAllBytes(Path.Combine(current.Location, "rx-0001.bin")));
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(old.Location).Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
        var after = (await _storage.GetReadingsAsync(session.Id)).OrderBy(r => r.Id).ToArray();
        Assert.Equal(reference.Select(r => (r.Id, r.TimestampUtc)), after.Select(r => (r.Id, r.TimestampUtc)));
        Assert.Equal(reference.Select(r => r.ChannelValues).ToArray(), after.Select(r => r.ChannelValues).ToArray());
        var correctedAfter = await _storage.GetCorrectedReadingsAsync(session.Id);
        Assert.Equal(corrections.Select(r => (r.OriginalReadingId, r.CorrectionProfileId, r.CorrectedAt)),
            correctedAfter.Select(r => (r.OriginalReadingId, r.CorrectionProfileId, r.CorrectedAt)));
        Assert.Equal(corrections.Select(r => r.CorrectedValues).ToArray(), correctedAfter.Select(r => r.CorrectedValues).ToArray());
        output.WriteLine($"OFFLINE-LIVE accepted={_accepted.Count} displayed={displayed} committed={second.TotalReadings} tx=0 oldRows={after.Length} corrections={corrections.Count} unchanged={before.Count}");
    }
}
