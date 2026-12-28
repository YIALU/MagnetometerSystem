using System.Text;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed partial class HeadlessAcquisitionTests
{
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
