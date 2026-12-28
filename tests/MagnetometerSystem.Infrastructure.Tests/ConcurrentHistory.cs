using System.IO;
using System.Text;
using Dapper;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.Tests;

/// <summary>实时流、历史批量改正、分页、两条 CSV 路径共用同一个数据库和实际采集的历史目录。</summary>
internal static class ConcurrentHistory
{
    private const int Count = 6001;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    public static byte[] Input() => Encoding.ASCII.GetBytes(string.Concat(
        Enumerable.Range(1, Count).Select(n => $"{n},2,3\n")));

    public static ProtocolConfig LiveProtocol()
    {
        var p = ProtocolConfig.CreateDefaultAsciiTriaxial();
        p.FieldMappings[0].ChannelIndex = 2;
        p.FieldMappings[2].ChannelIndex = 0;
        p.FieldMappings[2].Name = "Temp";
        p.FieldMappings[2].Unit = "°C";
        return p;
    }

    // IProgress<T> 直接在导出任务内运行，不能用异步投递到 UI 的通知证明任务仍在进行。
    private sealed class ExportPause(Action pause) : IProgress<double>
    {
        public void Report(double value) { if (value is > 0 and < 1) pause(); }
    }

    public static async Task RunAsync(DatabaseInitializer database, SqliteStorageService storage,
        AcquisitionEngine engine, string historyId, string directory, Func<Task> sendLive)
    {
        var original = await storage.GetReadingsAsync(historyId);
        Assert.Equal(Count, original.Count);
        Assert.Equal(Enumerable.Range(1, Count).Select(n => (double)n), original.Select(r => r.ChannelValues[0]));
        var old = await storage.GetCorrectedReadingsAsync(historyId, "v1");
        Assert.Single(old);
        var snapshot = RecordingAcceptance.Snapshot(directory);
        var root = Path.GetDirectoryName(database.DatabasePath)!;
        var raw = Path.Combine(root, "history.csv");
        var corrected = Path.Combine(root, "corrected.csv");
        var offline = Path.Combine(root, "replay.csv");
        var exporter = new CsvExporter(storage);
        var pageReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var csvReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offlineReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        void Pause(TaskCompletionSource ready)
        {
            if (ready.TrySetResult() && !release.Wait(Limit)) throw new TimeoutException("实时采集没有推进");
        }

        var query = Task.Run(async () =>
        {
            ReadingPageCursor? after = null;
            var ids = new List<long>();
            do
            {
                var page = await storage.GetReadingsPageAsync(historyId, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc),
                    DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc), after, 400);
                ids.AddRange(page.Readings.Select(r => r.Id));
                after = page.Next;
                if (after != null && pageReady.TrySetResult()) await resume.Task.WaitAsync(Limit);
            } while (after != null);
            Assert.Equal(original.Select(r => r.Id), ids);
        });
        var export = Task.Run(() => exporter.ExportAsync(historyId, raw, new ExportOptions { IncludeUnits = true },
            new ExportPause(() => Pause(csvReady))));
        var replay = Task.Run(() =>
        {
            var reader = new RawRecordingReader(directory);
            var preview = OfflineRestoreEngine.Restore(reader, reader.ReadProtocol()!, row =>
            {
                if (row.Ordinal == 1) Pause(offlineReady);
            });
            Assert.Equal(Count, preview.Valid);
            OfflineCsvExporter.Save(reader, preview, offline, true);
        });
        Task correction = Task.CompletedTask;
        try
        {
            await Task.WhenAll(pageReady.Task, csvReady.Task, offlineReady.Task).WaitAsync(Limit);
            // 等到 v2 已写入第一批但尚未发布，才允许实时输入。用同一查询确认事务实际交错。
            using var witness = SqliteConnections.Open(database.ConnectionString);
            var live = engine.SaveState.SessionId!;
            const string building = """
                SELECT EXISTS(SELECT 1 FROM correction_generations
                    WHERE session_id=@historyId AND version_id='v2' AND state='building')
                AND EXISTS(SELECT 1 FROM corrected_readings
                    WHERE session_id=@historyId AND correction_profile_id='v2')
                """;
            correction = storage.SaveCorrectedReadingsAsync(original.Select(r => CorrectedReading.FromOriginal(r,
                [r.ChannelValues[0] + 10, 2, 3], "v2")));
            using var timeout = new CancellationTokenSource(Limit);
            while (await witness.ExecuteScalarAsync<int>(building, new { historyId }) == 0)
            {
                Assert.False(correction.IsCompleted, "未观察到分批写库阶段");
                await Task.Delay(1, timeout.Token);
            }
            await sendLive();
            while (engine.SaveState.Saved == 0) await Task.Delay(1, timeout.Token);
            Assert.Equal(1, await witness.ExecuteScalarAsync<int>(building +
                " AND EXISTS(SELECT 1 FROM readings WHERE session_id=@live)", new { historyId, live }));
            Assert.True(engine.ReceivedBytes > 0);
            Assert.True(engine.RawProgress!.Written > 0);
            Assert.False(query.IsCompleted || export.IsCompleted || replay.IsCompleted);
        }
        finally
        {
            release.Set();
            resume.TrySetResult();
            await Task.WhenAll(correction, query, export, replay).WaitAsync(Limit);
        }

        await exporter.ExportAsync(historyId, corrected, new ExportOptions
        {
            IncludeUnits = true, Source = ExportDataSource.Corrected, CorrectionProfileId = "v2"
        });
        var rawCsv = File.ReadAllLines(raw);
        var newCsv = File.ReadAllLines(corrected);
        var restored = File.ReadAllLines(offline);
        const string header = "Timestamp,X [nT],Y [nT],Z [nT]";
        Assert.Equal(header, rawCsv[0]);
        Assert.Equal(header + ",CorrectionVersion", newCsv[0]);
        Assert.Equal(header + ",ReceivedUtc,ElapsedTicks,DeviceUtc,Segment,BlockSequence,Offset,Length", restored[0]);
        Assert.All(new[] { rawCsv, newCsv, restored }, lines => Assert.Equal(Count + 1, lines.Length));
        var after = await storage.GetReadingsAsync(historyId);
        Assert.Equal(original.Select(r => (r.Id, r.TimestampUtc)), after.Select(r => (r.Id, r.TimestampUtc)));
        for (int n = 1; n <= Count; n++)
        {
            Assert.Equal(original[n - 1].ChannelValues, after[n - 1].ChannelValues);
            Assert.EndsWith($",{n},2,3", rawCsv[n]);
            Assert.EndsWith($",{n + 10},2,3,v2", newCsv[n]);
            Assert.StartsWith($"{original[n - 1].TimestampUtc:O},{n},2,3,", restored[n]);
        }
        var unchanged = Assert.Single(await storage.GetCorrectedReadingsAsync(historyId, "v1"));
        Assert.Equal(old[0].Id, unchanged.Id);
        Assert.Equal(old[0].CorrectedAt, unchanged.CorrectedAt);
        Assert.Equal(old[0].CorrectedValues, unchanged.CorrectedValues);
        RecordingAcceptance.Unchanged(directory, snapshot);
    }
}
