using System.Collections.Concurrent;
using System.Reflection;
using Dapper;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Recording;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed partial class HeadlessAcquisitionTests
{
    // 只观察真实解析器的入口。接纳或事件数为零本身并不能证明解析器还没见到这批字节。
    private sealed class FeedObserver(IDataParser inner, Action<int> observe) : IDataParser, IParserDiagnostics
    {
        private IParserDiagnostics Diagnostics => (IParserDiagnostics)inner;
        public long RejectedFrameCount => Diagnostics.RejectedFrameCount;
        public string? LastError => Diagnostics.LastError;
        public ParseRecordLog? Records => Diagnostics.Records;
        public long ConsumedBytes => inner.ConsumedBytes;
        public long IncompleteFrameOffset => inner.IncompleteFrameOffset;
        public void Feed(byte[] data, int offset, int count) { observe(count); inner.Feed(data, offset, count); }
        public void Feed(byte[] data, int offset, int count, DateTime receivedAtUtc)
        {
            observe(count);
            inner.Feed(data, offset, count, receivedAtUtc);
        }
        public bool TryParse(out MagnetometerReading? reading) => inner.TryParse(out reading);
        public void Reset() => inner.Reset();
    }

    [Theory]
    [InlineData("rx")]
    [InlineData("index")]
    public async Task OnlyWrittenBlocksReachFeedAndFlushIsIndependent(string stage)
    {
        var file = Catalog.Create();
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        byte[] first = "1,2,3\n"u8.ToArray();
        byte[] rest = "4,,6\n7,8,9\n"u8.ToArray();
        using var peer = await StartAsync(first, protocol, file);
        string id = Engine.SaveState.SessionId!;
        await WaitUntilAsync(() => Engine.SaveState.Saved == 1);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var receiver = typeof(AcquisitionEngine).GetField("_current", flags)!.GetValue(Engine)!;
        var field = receiver.GetType().GetField("_parser", flags)!;
        var observations = new ConcurrentQueue<(int Bytes, long Written)>();
        field.SetValue(receiver, new FeedObserver((IDataParser)field.GetValue(receiver)!,
            n => observations.Enqueue((n, file.Progress.Written))));

        using var append = new ManualResetEventSlim();
        using var flush = new ManualResetEventSlim();
        var appending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        file.BeforeIo = step =>
        {
            if (step == stage)
            {
                appending.TrySetResult();
                append.Wait(Limit);
            }
            if (step == "flush" && file.Progress.Written == first.Length + rest.Length)
            {
                flushing.TrySetResult();
                flush.Wait(Limit);
            }
        };
        try
        {
            await peer.GetStream().WriteAsync(rest);
            await appending.Task.WaitAsync(Limit);
            await WaitForBytesAsync(first.Length + rest.Length);
            Assert.Empty(observations);
            Assert.Equal(0, Engine.ParseErrors);
            Assert.Equal(first.Length, file.Progress.Written);
            Assert.Single(_accepted);
            append.Set();
            await flushing.Task.WaitAsync(Limit);
            await WaitUntilAsync(() => Engine.SaveState.Accepted == 2 && Engine.ParseErrors == 1);
            Assert.True(file.Progress.Flushed < file.Progress.Written);
            int through = first.Length;
            foreach (var (bytes, written) in observations)
            {
                through += bytes;
                Assert.True(through <= written);
            }
            Assert.Equal(Engine.ReceivedBytes, through);
        }
        finally { append.Set(); flush.Set(); }
        await Engine.StopAsync().WaitAsync(Limit);
        await RecordingAcceptance.CheckAsync(Engine, _storage, id, protocol, [[1, 2, 3], [7, 8, 9]], [.. first, .. rest]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqliteWriteLockSeparatesAcceptedFromCommittedWhileRecording(bool expire)
    {
        if (expire)
        {
            _storage.Dispose();
            _storage = new SqliteStorageService(_database, _bus, new StorageBusyLimits(
                TimeSpan.FromSeconds(2), StorageBusyLimits.Default.PendingBytes));
        }
        var file = Catalog.Create();
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), protocol, file);
        string id = Engine.SaveState.SessionId!;
        await WaitUntilAsync(() => Engine.SaveState.Saved == 1);
        using var reader = SqliteConnections.Open(_database.ConnectionString);
        using (var blocker = SqliteConnections.Open(_database.ConnectionString))
        using (blocker.BeginTransaction())
        {
            await peer.GetStream().WriteAsync("4,5,6\n7,8,9\n"u8.ToArray());
            await WaitUntilAsync(() => Engine.SaveState.DatabaseBusy && Engine.SaveState.Accepted == 3);
            var status = Engine.SaveState;
            Assert.True(status.Recording);
            Assert.Equal(1, status.Saved);
            Assert.Equal(2, status.Pending);
            Assert.Equal(1, await reader.ExecuteScalarAsync<long>("SELECT count(*) FROM readings"));
            Assert.Equal(18, file.Progress.Written);
            if (expire) await WaitUntilAsync(() => Engine.StopError != null);
        }
        if (expire)
        {
            await Assert.ThrowsAsync<IOException>(() => Engine.StopAsync().WaitAsync(Limit));
            Assert.Equal(1, Engine.SaveState.Saved);
            Assert.Equal(2, Engine.SaveState.Pending);
            Assert.True(file.Progress.Complete);
            var before = RecordingAcceptance.Snapshot(file.Location);
            await Engine.RetryAsync().WaitAsync(Limit);
            RecordingAcceptance.Unchanged(file.Location, before);
            // 仅数据库重试。清单仍记录第一次收尾时的提交数。
            var report = new RawRecordingReader(file.Location).Scan();
            Assert.True(report.Complete);
            Assert.Equal(1, report.Saved);
            Assert.Equal(3, report.Accepted);
            Assert.Equal("1,2,3\n4,5,6\n7,8,9\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin")));
        }
        else
        {
            await WaitUntilAsync(() => Engine.SaveState.Saved == 3);
            Assert.Equal(3, await reader.ExecuteScalarAsync<long>("SELECT count(*) FROM readings"));
            await Engine.StopAsync().WaitAsync(Limit);
            await RecordingAcceptance.CheckAsync(Engine, _storage, id, protocol,
                [[1, 2, 3], [4, 5, 6], [7, 8, 9]], "1,2,3\n4,5,6\n7,8,9\n"u8.ToArray());
        }
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), [[1, 2, 3], [4, 5, 6], [7, 8, 9]]);
    }
}
