using MagnetometerSystem.Core.Acquisition;
using System.IO;
using System.Reflection;
using System.Text;
using Dapper;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Tests;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

public class StorageFaultAcquisitionTests
{
    [Fact]
    public Task FirstSqliteFailureStopsProducerWhileDispatcherAndDisconnectAreBlocked() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        int faultCount = 0;
        int accepted = 0;
        var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Bus.AcquisitionFaulted += _ => { Interlocked.Increment(ref faultCount); fault.TrySetResult(); };
        fixture.Bus.ReadingReceived += _ => Interlocked.Increment(ref accepted);
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        await fixture.ExecuteAsync("CREATE TRIGGER fail_live_save BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'device disk failure'); END;");
        try
        {
            // Deliberately block the STA dispatcher. Production must stop independently of UI continuations.
#pragma warning disable xUnit1031 // Blocking the dedicated STA is the behavior under test, with a bounded timeout.
            Task.Run(async () =>
            {
                using (var blocker = new SqliteConnection(fixture.Database.ConnectionString))
                {
                    await blocker.OpenAsync();
                    using var transaction = blocker.BeginTransaction();
                    fixture.Transport.Feed("1,2,3\n4,5,6\n");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    while (Volatile.Read(ref accepted) < 2) await Task.Delay(5, timeout.Token);
                    Assert.Equal(2, Volatile.Read(ref accepted));
                    transaction.Rollback();
                }
                await fault.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await fixture.Transport.DisconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(fixture.Transport.IsConnected); // Physical disconnect is intentionally still waiting.
                long pending = fixture.Storage.WriteStatus.PendingReadings;
                Assert.Equal(2, fixture.Engine.SaveState.Accepted);
                byte[] packet = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("100,200,300\n", 100)));
                for (int i = 0; i < 1000; i++) fixture.Transport.Feed(packet);
                Assert.Equal(2, Volatile.Read(ref accepted));
                Assert.Equal(2, fixture.Engine.SaveState.Accepted);
                Assert.Equal(pending, fixture.Storage.WriteStatus.PendingReadings);
                Assert.Equal(1, Volatile.Read(ref faultCount));
            }).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
#pragma warning restore xUnit1031

            fixture.Transport.ReleaseDisconnect.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => fixture.ConnectionVm.StopAcquisitionAsync());
            Assert.False(fixture.Transport.IsConnected);
            Assert.Null(fixture.Bus.CurrentConnection);
            Assert.Equal(2, fixture.Engine.SaveState.Accepted);
            Assert.Equal(1_200_000, fixture.Engine.UnacceptedBytes);
            await WpfTestHost.PumpAsync();
            string gap = $"{1_200_000:N0} 字节";
            Assert.Contains(gap, fixture.ConnectionVm.StatusMessage);
            Assert.Contains("没有保存", fixture.ConnectionVm.StatusMessage);
            Assert.DoesNotContain("已接收数据保留", fixture.ConnectionVm.StatusMessage);
            Assert.Equal(2, fixture.Storage.WriteStatus.PendingReadings);
            Assert.NotNull(fixture.Sessions.ActiveSessionId);
            Assert.Null(Assert.Single(await fixture.Storage.GetSessionsAsync()).EndedAt);
            Assert.Equal(1, faultCount); // Fault handling must not automatically retry the failed database write.
            await fixture.ExecuteAsync("DROP TRIGGER fail_live_save;");
            await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
            await fixture.ConnectionVm.StopAcquisitionAsync();
            await WpfTestHost.PumpAsync();
            Assert.Contains(gap, fixture.ConnectionVm.StatusMessage);
            Assert.Contains("没有保存", fixture.ConnectionVm.StatusMessage);
            Assert.Equal(1_200_000, fixture.Engine.UnacceptedBytes);
            var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
            Assert.NotNull(session.EndedAt);
            Assert.Equal(2, session.TotalReadings);
            Assert.Equal(new[] { 1d, 4d }, (await fixture.Storage.GetReadingsAsync(session.Id)).Select(r => r.ChannelValues[0]));
            Assert.Equal(0, fixture.Storage.WriteStatus.PendingReadings);
            Assert.Null(fixture.Sessions.ActiveSessionId);
        }
        finally
        {
            fixture.Transport.ReleaseDisconnect.TrySetResult();
            await fixture.ExecuteAsync("DROP TRIGGER IF EXISTS fail_live_save;");
            await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StorageRetryCompletesStopOnceAndNextClickStartsNewSession(bool retryDuringDisconnect) => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        int stopped = 0;
        fixture.Bus.AcquisitionStopped += () => stopped++;
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        string originalSession = fixture.Sessions.ActiveSessionId!;
        await fixture.ExecuteAsync("CREATE TRIGGER fail_recovery_save BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'retry still fails'); END;");
        try
        {
            fixture.Transport.Feed("1,2,3\n");
            await fixture.Transport.DisconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (!retryDuringDisconnect)
            {
                fixture.Transport.ReleaseDisconnect.TrySetResult();
                await Assert.ThrowsAsync<IOException>(() => fixture.ConnectionVm.StopAcquisitionAsync());
            }

            await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
            await WpfTestHost.PumpAsync();
            Assert.Equal(0, stopped);
            Assert.True(fixture.ConnectionVm.IsAcquiring);
            Assert.Equal(originalSession, fixture.Sessions.ActiveSessionId);
            Assert.NotNull(fixture.Sessions.StorageError);
            Assert.Equal(1, fixture.Storage.WriteStatus.PendingReadings);
            Assert.Null(Assert.Single(await fixture.Storage.GetSessionsAsync()).EndedAt);
            Assert.DoesNotContain("会话已保存", fixture.ConnectionVm.StatusMessage);

            await fixture.ExecuteAsync("DROP TRIGGER fail_recovery_save;");
            var retry = fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
            if (retryDuringDisconnect)
            {
                // Fault stop owns the connection gate while physical disconnect waits.
                // Recovery must release the session gate before waiting for that owner.
                await Assert.ThrowsAsync<TimeoutException>(() => retry.WaitAsync(TimeSpan.FromMilliseconds(100)));
                fixture.Transport.ReleaseDisconnect.TrySetResult();
            }
            await retry.WaitAsync(TimeSpan.FromSeconds(3));
            await WpfTestHost.PumpAsync();
            Assert.Equal(1, stopped);
            Assert.False(fixture.ConnectionVm.IsAcquiring);
            Assert.False(fixture.ConnectionVm.IsConnected);
            Assert.Null(fixture.Bus.CurrentConnection);
            Assert.Null(fixture.Sessions.ActiveSessionId);
            Assert.Null(fixture.Sessions.StorageError);
            Assert.Empty(fixture.ConnectionVm.LastError);
            Assert.Contains("会话已保存", fixture.ConnectionVm.StatusMessage);
            Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
            Assert.NotNull(Assert.Single(await fixture.Storage.GetSessionsAsync()).EndedAt);

            await fixture.Engine.RetryAsync();
            Assert.Equal(1, stopped); // Repeated completion is idempotent.
            await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null); // Exactly one click.
            string nextSession = fixture.Sessions.ActiveSessionId!;
            Assert.NotNull(nextSession);
            Assert.NotEqual(originalSession, nextSession);
            Assert.True(fixture.ConnectionVm.IsConnected);
            Assert.True(fixture.ConnectionVm.IsAcquiring);
            await fixture.Engine.RetryAsync();
            Assert.Equal(1, stopped); // A stale session cannot stop the new acquisition.
            Assert.True(fixture.ConnectionVm.IsAcquiring);
            fixture.Transport.Feed("7,8,9\n");
            await fixture.ConnectionVm.StopAcquisitionAsync();
            Assert.Equal(2, stopped);
            Assert.Equal(7, Assert.Single(await fixture.Storage.GetReadingsAsync(nextSession)).ChannelValues[0]);
            Assert.Equal(1, Assert.Single(await fixture.Storage.GetReadingsAsync(originalSession)).ChannelValues[0]);
        }
        finally
        {
            fixture.Transport.ReleaseDisconnect.TrySetResult();
            await fixture.ExecuteAsync("DROP TRIGGER IF EXISTS fail_recovery_save;");
            await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
        }
    });

    [Fact]
    public Task FaultRaisedDuringOnePacketStopsItsRemainingFramesAndPreservesAcceptedTail() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        int accepted = 0;
        int displayed = 0;
        fixture.Bus.ProcessedReadingReceived += _ => displayed++;
        fixture.Bus.ReadingReceived += _ =>
        {
            if (++accepted == 3) fixture.Bus.PublishAcquisitionFault(new IOException("consumer cannot save"));
        };
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        fixture.Transport.Feed(string.Concat(Enumerable.Repeat("1,2,3\n", 100)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Volatile.Read(ref displayed) < 3 || fixture.ConnectionVm.ParsedReadingCount < 3)
            await Task.Delay(5, deadline.Token);
        Assert.Equal(3, accepted);
        Assert.Equal(3, fixture.Sessions.ActiveSessionReadingCount);
        Assert.Equal(3, displayed); // The fault happened after the third reading was accepted.
        await WpfTestHost.PumpAsync();
        Assert.Equal(3, fixture.ConnectionVm.ParsedReadingCount);
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.ConnectionVm.StopAcquisitionAsync();
        var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
        Assert.Equal(3, session.TotalReadings);
        Assert.Equal(3, (await fixture.Storage.GetReadingsAsync(session.Id)).Count);
        Assert.Equal(0, fixture.Storage.WriteStatus.PendingReadings);
    });

    [Fact]
    public Task SqliteFaultBetweenParserReturnAndAdmission_DoesNotCountOrDisplayTheRejectedReading() => WpfTestHost.RunAsync(async () =>
    {
        DelayedFirstWriteStorage? gatedStorage = null;
        await using var fixture = await Fixture.CreateAsync(storage => gatedStorage = new DelayedFirstWriteStorage(storage));
        var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Bus.AcquisitionFaulted += _ => fault.TrySetResult();
        var raw = new System.Collections.Concurrent.ConcurrentQueue<MagnetometerReading>();
        var displayed = new System.Collections.Concurrent.ConcurrentQueue<MagnetometerReading>();
        fixture.Bus.ReadingReceived += raw.Enqueue;
        fixture.Bus.ProcessedReadingReceived += displayed.Enqueue;
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        string firstSession = fixture.Sessions.ActiveSessionId!;
        await fixture.ExecuteAsync("CREATE TRIGGER fail_admission_save BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'admission disk failure'); END;");
        var parserField = fixture.Receiver.GetType().GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var parser = new PauseSecondReadingParser((IDataParser)parserField.GetValue(fixture.Receiver)!);
        parserField.SetValue(fixture.Receiver, parser);
        Task receive = Task.CompletedTask;
        try
        {
            receive = Task.Run(() => fixture.Transport.Feed("1,2,3\n4,5,6\n"));
            await gatedStorage!.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await parser.SecondParsed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // The connection already checked its receive flag for the second frame. Its parser
            // now holds that valid frame while the FIRST accepted batch fails in real SQLite.
            Assert.Single(raw);
            Assert.Single(displayed);
            gatedStorage.ReleaseWrite.TrySetResult();
            await fault.Task.WaitAsync(TimeSpan.FromSeconds(3));
            parser.ReleaseSecond.Set();
            await receive.WaitAsync(TimeSpan.FromSeconds(3));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (fixture.ConnectionVm.ParsedReadingCount < 1) await Task.Delay(5, deadline.Token);
            await WpfTestHost.PumpAsync();

            Assert.Equal(1, fixture.Sessions.ActiveSessionReadingCount);
            Assert.Equal(1, fixture.ConnectionVm.ParsedReadingCount);
            Assert.Equal(new double[] { 1, 2, 3 }, Assert.Single(raw).ChannelValues);
            Assert.Equal(new double[] { 1, 2, 3 }, Assert.Single(displayed).ChannelValues);
            Assert.Equal(1, fixture.Storage.WriteStatus.PendingReadings);
            fixture.Transport.Feed("100,200,300\n");
            fixture.Transport.ReleaseDisconnect.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => fixture.ConnectionVm.StopAcquisitionAsync());
            Assert.Single(raw);
            Assert.Single(displayed);
            await fixture.ExecuteAsync("DROP TRIGGER fail_admission_save;");
            await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
            Assert.Equal(new double[] { 1, 2, 3 }, Assert.Single(await fixture.Storage.GetReadingsAsync(firstSession)).ChannelValues);
            Assert.Null(fixture.Sessions.ActiveSessionId);
            Assert.Equal(0, fixture.Storage.WriteStatus.PendingReadings);

            await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(3));
            string nextSession = fixture.Sessions.ActiveSessionId!;
            Assert.NotEqual(firstSession, nextSession);
            fixture.Transport.Feed("7,8,9\n");
            await fixture.ConnectionVm.StopAcquisitionAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new double[] { 7, 8, 9 }, Assert.Single(await fixture.Storage.GetReadingsAsync(nextSession)).ChannelValues);
        }
        finally
        {
            gatedStorage!.ReleaseWrite.TrySetResult();
            parser.ReleaseSecond.Set();
            await receive.WaitAsync(TimeSpan.FromSeconds(3));
            fixture.Transport.ReleaseDisconnect.TrySetResult();
            await fixture.ExecuteAsync("DROP TRIGGER IF EXISTS fail_admission_save;");
            await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
        }
    });

    [Fact]
    public Task DelayedFaultWorkFromPreviousSessionCannotStopNewAcquisition() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        var oldReceiver = fixture.Receiver;
        var session = typeof(AcquisitionEngine).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Engine)!;
        var delayedWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = (Task)session.GetType()
            .GetMethod("ObserveWriteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, [delayedWrite.Task, fixture.Sessions.ActiveSessionId])!;
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.ConnectionVm.StopAcquisitionAsync();
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        string? nextSession = fixture.Sessions.ActiveSessionId;
        Assert.NotNull(nextSession);
        Assert.True(fixture.Transport.IsConnected);

        // Replay captured fault work after recovery/reconnect. Reusing the transport
        // means connection identity alone is insufficient to protect the new session.
        var oldCleanup = (Task)typeof(AcquisitionEngine)
            .GetMethod("StopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Engine, [oldReceiver])!;
        await oldCleanup;
        delayedWrite.TrySetException(new IOException("late error from previous session"));
        await observer;
        await WpfTestHost.PumpAsync();
        Assert.True(fixture.Transport.IsConnected);
        Assert.True(fixture.Sessions.IsRecording);
        Assert.Equal(nextSession, fixture.Sessions.ActiveSessionId);
        Assert.Null(fixture.Sessions.StorageError);
        fixture.Transport.Feed("7,8,9\n");
        await fixture.ConnectionVm.StopAcquisitionAsync();
        Assert.Equal(7, Assert.Single(await fixture.Storage.GetReadingsAsync(nextSession!)).ChannelValues[0]);
    });

    [Fact]
    public Task FaultStopAwaitsTimerCallbackThatHasTakenTailButNotEnqueuedIt() => WpfTestHost.RunAsync(async () =>
    {
        BlockingEnqueueStorage? wrapper = null;
        await using var fixture = await Fixture.CreateAsync(storage => wrapper = new BlockingEnqueueStorage(storage));
        try
        {
            await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
            fixture.Transport.Feed("1,2,3\n4,5,6\n");
            await wrapper!.TailEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // The timer has removed the second reading from the local buffer, but
            // the storage service has not accepted it yet. Empty queues aren't enough.
            fixture.Transport.ReleaseDisconnect.TrySetResult();
            fixture.Bus.PublishAcquisitionFault(new IOException("critical consumer stopped"));
            var stop = fixture.ConnectionVm.StopAcquisitionAsync();
            await Assert.ThrowsAsync<TimeoutException>(() => stop.WaitAsync(TimeSpan.FromMilliseconds(100)));
            Assert.NotNull(fixture.Sessions.ActiveSessionId);
            Assert.Null(Assert.Single(await fixture.Storage.GetSessionsAsync()).EndedAt);
            wrapper.ReleaseEnqueue.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
            Assert.NotNull(session.EndedAt);
            Assert.Equal(2, session.TotalReadings);
            Assert.Equal(new[] { 1d, 4d }, (await fixture.Storage.GetReadingsAsync(session.Id)).Select(r => r.ChannelValues[0]));
        }
        finally { wrapper?.ReleaseEnqueue.Set(); }
    });

    private sealed class PauseSecondReadingParser(IDataParser inner) : IDataParser, IDisposable
    {
        private int _parsed;
        public TaskCompletionSource SecondParsed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseSecond { get; } = new(false);
        public long ConsumedBytes => inner.ConsumedBytes;
        public void Feed(byte[] data, int offset, int count, DateTime at) => inner.Feed(data, offset, count, at);
        public void Feed(byte[] data, int offset, int count) => inner.Feed(data, offset, count);
        public bool TryParse(out MagnetometerReading? reading)
        {
            if (!inner.TryParse(out reading)) return false;
            if (Interlocked.Increment(ref _parsed) == 2)
            {
                SecondParsed.TrySetResult();
                if (!ReleaseSecond.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("second parser reading barrier");
            }
            return true;
        }
        public void Reset() => inner.Reset();
        public void Dispose() => ReleaseSecond.Dispose();
    }

    private sealed class DelayedFirstWriteStorage(IDataStorageService inner) : IDataStorageService
    {
        private int _calls;
        public TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public StorageWriteStatus WriteStatus => inner.WriteStatus;
        public event Action<StorageWriteStatus>? WriteStatusChanged { add => inner.WriteStatusChanged += value; remove => inner.WriteStatusChanged -= value; }
        public async Task SaveReadingsAsync(IEnumerable<MagnetometerReading> readings)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                WriteEntered.TrySetResult();
                await ReleaseWrite.Task;
            }
            await inner.SaveReadingsAsync(readings);
        }
        public Task<string> StartSessionAsync(string name, SensorConfig config, ConnectionConfig connection) => inner.StartSessionAsync(name, config, connection);
        public Task EndSessionAsync(string id, DateTime? stoppedAtUtc = null) => inner.EndSessionAsync(id, stoppedAtUtc);
        public Task WaitForPendingWritesAsync(int timeoutMs = 5000) => inner.WaitForPendingWritesAsync(timeoutMs);
        public Task RetryPendingWritesAsync() => inner.RetryPendingWritesAsync();
        public Task<IReadOnlyList<SessionInfo>> GetSessionsAsync() => inner.GetSessionsAsync();
        public Task<IReadOnlyList<MagnetometerReading>> GetReadingsAsync(string id, DateTime? startTime = null, DateTime? endTime = null) => inner.GetReadingsAsync(id, startTime, endTime);
        public Task<ReadingPage> GetReadingsPageAsync(string id, DateTime startTime, DateTime endTime, ReadingPageCursor? after, int limit, long maxReadings = long.MaxValue, CancellationToken ct = default) => inner.GetReadingsPageAsync(id, startTime, endTime, after, limit, maxReadings, ct);
        public Task DeleteSessionAsync(string id, long? expectedReadings = null, IProgress<SessionDeletionProgress>? progress = null) => inner.DeleteSessionAsync(id, expectedReadings, progress);
        public Task<SessionDeletionInfo> GetSessionDeletionInfoAsync(string id) => inner.GetSessionDeletionInfoAsync(id);
        public Task<SessionDeletionInfo> RecoverSessionAsync(string id) => inner.RecoverSessionAsync(id);
        public Task UpdateSessionAsync(string id, string name, string? notes) => inner.UpdateSessionAsync(id, name, notes);
        public Task SaveCorrectedReadingsAsync(IEnumerable<CorrectedReading> readings) => inner.SaveCorrectedReadingsAsync(readings);
        public Task<IReadOnlyList<CorrectedReading>> GetCorrectedReadingsAsync(string id, string? profile = null) => inner.GetCorrectedReadingsAsync(id, profile);
        public Task<IReadOnlyList<string>> GetCorrectionVersionIdsAsync(string id) => inner.GetCorrectionVersionIdsAsync(id);
        public Task DeleteCorrectedReadingsAsync(string id, string? profile = null) => inner.DeleteCorrectedReadingsAsync(id, profile);
        public Task<bool> HasCorrectedReadingsAsync(string id) => inner.HasCorrectedReadingsAsync(id);
    }

    private sealed class BlockingEnqueueStorage(IDataStorageService inner) : IDataStorageService
    {
        private int _saveCalls;
        public TaskCompletionSource TailEnqueueEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseEnqueue { get; } = new(false);
        public StorageWriteStatus WriteStatus => inner.WriteStatus;
        public event Action<StorageWriteStatus>? WriteStatusChanged { add => inner.WriteStatusChanged += value; remove => inner.WriteStatusChanged -= value; }
        public Task SaveReadingsAsync(IEnumerable<MagnetometerReading> readings)
        {
            if (Interlocked.Increment(ref _saveCalls) == 2)
            {
                TailEnqueueEntered.TrySetResult();
                if (!ReleaseEnqueue.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("test enqueue barrier");
            }
            return inner.SaveReadingsAsync(readings);
        }
        public Task<string> StartSessionAsync(string name, SensorConfig config, ConnectionConfig connection) => inner.StartSessionAsync(name, config, connection);
        public Task EndSessionAsync(string id, DateTime? stoppedAtUtc = null) => inner.EndSessionAsync(id, stoppedAtUtc);
        public Task WaitForPendingWritesAsync(int timeoutMs = 5000) => inner.WaitForPendingWritesAsync(timeoutMs);
        public Task RetryPendingWritesAsync() => inner.RetryPendingWritesAsync();
        public Task<IReadOnlyList<SessionInfo>> GetSessionsAsync() => inner.GetSessionsAsync();
        public Task<IReadOnlyList<MagnetometerReading>> GetReadingsAsync(string id, DateTime? startTime = null, DateTime? endTime = null) => inner.GetReadingsAsync(id, startTime, endTime);
        public Task<ReadingPage> GetReadingsPageAsync(string id, DateTime startTime, DateTime endTime, ReadingPageCursor? after, int limit, long maxReadings = long.MaxValue, CancellationToken ct = default) => inner.GetReadingsPageAsync(id, startTime, endTime, after, limit, maxReadings, ct);
        public Task DeleteSessionAsync(string id, long? expectedReadings = null, IProgress<SessionDeletionProgress>? progress = null) => inner.DeleteSessionAsync(id, expectedReadings, progress);
        public Task<SessionDeletionInfo> GetSessionDeletionInfoAsync(string id) => inner.GetSessionDeletionInfoAsync(id);
        public Task<SessionDeletionInfo> RecoverSessionAsync(string id) => inner.RecoverSessionAsync(id);
        public Task UpdateSessionAsync(string id, string name, string? notes) => inner.UpdateSessionAsync(id, name, notes);
        public Task SaveCorrectedReadingsAsync(IEnumerable<CorrectedReading> readings) => inner.SaveCorrectedReadingsAsync(readings);
        public Task<IReadOnlyList<CorrectedReading>> GetCorrectedReadingsAsync(string id, string? profile = null) => inner.GetCorrectedReadingsAsync(id, profile);
        public Task<IReadOnlyList<string>> GetCorrectionVersionIdsAsync(string id) => inner.GetCorrectionVersionIdsAsync(id);
        public Task DeleteCorrectedReadingsAsync(string id, string? profile = null) => inner.DeleteCorrectedReadingsAsync(id, profile);
        public Task<bool> HasCorrectedReadingsAsync(string id) => inner.HasCorrectedReadingsAsync(id);
    }

    [Fact]
    public Task AnotherProgramHoldsTheDatabase_AcquisitionContinuesAndTheWaitIsShown() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        int sent = 0;
        var shown = new HashSet<string>();
        using (fixture.OccupyDatabase())
        {
            // 以前约 6.6 秒后停止采集。
            for (var held = System.Diagnostics.Stopwatch.StartNew(); held.Elapsed < TimeSpan.FromSeconds(8); await Task.Delay(50))
            {
                fixture.Transport.Feed($"{sent++},0,0\n");
                shown.Add(fixture.Sessions.StorageStatus);
            }
            Assert.Null(fixture.Sessions.StorageError);
            Assert.True(fixture.Transport.IsConnected);
            Assert.True(fixture.Sessions.IsRecording);
        }
        Assert.Contains(shown, text => text.Contains("数据库正忙") && text.Contains("条待写"));
        for (var until = DateTime.UtcNow.AddSeconds(10); fixture.Sessions.StorageStatus.Contains("数据库正忙") && DateTime.UtcNow < until;)
            await Task.Delay(20);
        Assert.DoesNotContain("数据库正忙", fixture.Sessions.StorageStatus);

        fixture.Transport.Feed($"{sent++},0,0\n");
        await fixture.ConnectionVm.StopAcquisitionAsync();
        await fixture.AssertSessionCompleteAsync(sent);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task StoppingWhileTheDatabaseIsBusy_EndsTheSessionOnceSaved(bool releasedWhileStopping) => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        using (var occupied = fixture.OccupyDatabase())
        {
            fixture.Transport.Feed("0,0,0\n1,0,0\n");
            for (var until = DateTime.UtcNow.AddSeconds(10); !fixture.Sessions.IsDatabaseBusy && DateTime.UtcNow < until;) await Task.Delay(20);
            Assert.True(fixture.Sessions.IsDatabaseBusy);
            fixture.Transport.Feed("2,0,0\n"); // 停止时还在缓冲中的尾批
            var stopping = fixture.ConnectionVm.StopAcquisitionAsync();
            if (releasedWhileStopping)
            {
                await Task.Delay(100);
                Assert.False(stopping.IsCompleted);
                occupied.Dispose();
                await stopping;
            }
            else
            {
                // 仍被占用：约 5 秒后报告，不等满采集中的 60 秒；数据保留，会话不当成已结束。
                var error = await Assert.ThrowsAnyAsync<Exception>(() => stopping).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.True(error is TimeoutException or IOException or SqliteException, error.ToString());
                Assert.NotNull(fixture.Sessions.ActiveSessionId);
                for (var until = DateTime.UtcNow.AddSeconds(10); fixture.Storage.WriteStatus.LastError == null && DateTime.UtcNow < until;) await Task.Delay(20);
                await WpfTestHost.PumpAsync();
                Assert.NotNull(fixture.Sessions.StorageError);
                Assert.Equal(3, fixture.Storage.WriteStatus.PendingReadings);
            }
        }
        if (!releasedWhileStopping)
        {
            await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
            Assert.Null(fixture.Sessions.ActiveSessionId);
        }
        await fixture.AssertSessionCompleteAsync(3);
    });

    [Fact]
    public Task StopThatCannotSave_SaysSo_AndTheSessionEndsWhenAcquisitionStopped() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        var shown = new System.Collections.Concurrent.ConcurrentQueue<string>(); // 故障停止在后台线程更新状态
        fixture.ConnectionVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionViewModel.StatusMessage)) shown.Enqueue(fixture.ConnectionVm.StatusMessage);
        };
        DateTime stopped;
        using (fixture.OccupyDatabase())
        {
            fixture.Transport.Feed("0,0,0\n1,0,0\n2,0"); // 末尾是正常停止时的残帧
            stopped = DateTime.UtcNow;
            await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null); // 已连接时这个按钮是“停止并断开”
            for (var until = DateTime.UtcNow.AddSeconds(10); fixture.Sessions.StorageError?.Contains("占用") != true && DateTime.UtcNow < until;) await Task.Delay(20);
            Assert.Equal(1, fixture.Engine.ParseErrors);
            Assert.Equal(0, fixture.Engine.UnacceptedBytes);
            Assert.Null(fixture.ConnectionVm.UnacceptedNotice);
            Assert.DoesNotContain(shown, text => text.Contains("没有保存"));
            Assert.DoesNotContain(shown, text => text.Contains("连接失败"));
            Assert.Contains(shown, text => text.Contains("停止时保存没有完成") && text.Contains("数据仍保留") && text.Contains("重试"));
            Assert.Contains("占用", fixture.Sessions.StorageError);
            Assert.DoesNotContain("SQLite", fixture.Sessions.StorageError);
            Assert.DoesNotContain(shown, text => text.Contains("SQLite"));
        }
        Assert.True(DateTime.UtcNow - stopped > TimeSpan.FromSeconds(4)); // 停止约 5 秒后才报告失败
        await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        await fixture.AssertSessionCompleteAsync(2);
        Assert.Null(fixture.ConnectionVm.UnacceptedNotice);
        Assert.Contains("会话已保存", fixture.ConnectionVm.StatusMessage);
        Assert.Empty(fixture.ConnectionVm.LastError);
        var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
        var last = (await fixture.Storage.GetReadingsAsync(session.Id)).Max(r => r.Timestamp).ToUniversalTime();
        Assert.InRange(session.EndedAtUtc!.Value, last, stopped.AddSeconds(3));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OnlyEndingTheSessionMeetsTheLock_StopWaitsForIt_OrReportsOnceInTime(bool released) => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        fixture.Transport.Feed("0,0,0\n1,0,0\n");
        for (var until = DateTime.UtcNow.AddSeconds(10); fixture.Storage.WriteStatus.SavedReadings < 2 && DateTime.UtcNow < until;) await Task.Delay(20);
        Assert.Equal(2, fixture.Storage.WriteStatus.SavedReadings);
        using (var occupied = fixture.OccupyDatabase())
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var stopping = fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
            if (released)
            {
                await Task.Delay(3000); // 以前最多等 2 秒，停止时连试两次
                Assert.Null(fixture.Sessions.StorageError);
                occupied.Dispose();
            }
            await stopping;
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"用了 {clock.Elapsed.TotalSeconds:F1} 秒");
            await WpfTestHost.PumpAsync();
            if (!released)
            {
                Assert.Contains("停止时保存没有完成", fixture.ConnectionVm.StatusMessage);
                Assert.Contains("占用", fixture.Sessions.StorageError);
            }
        }
        if (!released) await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Null(fixture.Sessions.ActiveSessionId);
        Assert.Contains("会话已保存", fixture.ConnectionVm.StatusMessage);
        Assert.Empty(fixture.ConnectionVm.LastError);
        await fixture.AssertSessionCompleteAsync(2);
    });

    [Fact]
    public Task SessionStoppedByASaveFailure_EndsWhenItStoppedAccepting_NotWhenRetried() => WpfTestHost.RunAsync(async () =>
    {
        var clock = new ManualClock();
        await using var fixture = await Fixture.CreateAsync(clock: clock);
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        await fixture.ExecuteAsync("CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;");
        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Bus.AcquisitionFaulted += error => fault.TrySetResult(error);
        fixture.Engine.StateChanged += () =>
        {
            if (fixture.Engine.StopError is { } error) stopped.TrySetResult(error);
        };
        var stoppedAt = clock.UtcNow;
        try
        {
            fixture.Transport.Feed("0,0,0\n");
            var cause = await fault.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await fixture.Transport.DisconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(fixture.Engine.SaveState.Recording);
            Assert.Contains("disk failure", cause.Message);
            clock.Advance(TimeSpan.FromMinutes(5));
            fixture.Transport.ReleaseDisconnect.TrySetResult();

            // 等自动收尾明确报错后再检查，避免只看见断开前的首次通知。
            Assert.Same(cause, await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Same(cause, fixture.Engine.SaveState.Failure);
            await WpfTestHost.PumpAsync();
            Assert.Contains("disk failure", fixture.Sessions.StorageError);
            Assert.Contains("disk failure", fixture.ConnectionVm.LastError);
            Assert.DoesNotContain("读数尚未全部保存", fixture.ConnectionVm.LastError);

            // 重试时底层写入状态会先清空，又可能遇到别的错误。最初的原因留到成功为止。
            await fixture.ExecuteAsync("DROP TRIGGER refuse; CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'retry failure'); END;");
            await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
            Assert.Same(cause, fixture.Engine.SaveState.Failure);
            Assert.Contains("disk failure", fixture.Sessions.StorageError);
        }
        finally
        {
            fixture.Transport.ReleaseDisconnect.TrySetResult();
            await fixture.ExecuteAsync("DROP TRIGGER IF EXISTS refuse;");
        }
        clock.Advance(TimeSpan.FromMinutes(10));
        await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        await fixture.AssertSessionCompleteAsync(1);
        Assert.Null(fixture.Sessions.StorageError);
        Assert.Empty(fixture.ConnectionVm.LastError);
        Assert.Equal(stoppedAt, Assert.Single(await fixture.Storage.GetSessionsAsync()).EndedAtUtc);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UnpluggedPortIsClosedAgainImmediatelyOnManualAndAutomaticStops(bool automatic) => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        fixture.Transport.FailDisconnectOnce = true;
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Bus.AcquisitionStopped += () => end.TrySetResult();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Bus.ReadingReceived += _ => accepted.TrySetResult();
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        fixture.Transport.Feed("0,1,2\n");
        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (automatic) fixture.Bus.PublishAcquisitionFault(new IOException("停收"));
        else await fixture.Engine.StopAsync();
        await end.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, fixture.Transport.DisconnectCalls);
        Assert.False(fixture.Engine.IsActive);
        Assert.Null(fixture.Engine.StopError);
        await fixture.AssertSessionCompleteAsync(1);
    });

    [Fact]
    public Task RejectedSessionCreationOnlyReportsConnectionFailureAndCannotBeRetriedAsPendingData() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.ExecuteAsync("CREATE TRIGGER refuse_session BEFORE INSERT ON sessions BEGIN SELECT RAISE(FAIL, 'session unavailable'); END;");
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Contains("连接失败", fixture.ConnectionVm.LastError);
        Assert.Contains("session unavailable", fixture.ConnectionVm.LastError);
        Assert.False(fixture.Transport.IsConnected);
        Assert.Null(fixture.Sessions.ActiveSessionId);
        Assert.Null(fixture.Sessions.StorageError);
        Assert.Null(fixture.Engine.SaveState.Failure);
        Assert.Equal(AcquisitionFaultSource.Database, fixture.Engine.DatabaseFault?.Source);
        Assert.Null(fixture.Engine.ConnectionFault);
        await fixture.Sessions.RetryStorageCommand.ExecuteAsync(null);
        Assert.Empty(await fixture.Storage.GetSessionsAsync());
    });

    [Fact]
    public Task SessionTraceIncludesChannelsConnectionChangesFailureRecoveryAndTotals() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        using var output = new StringWriter();
        using var trace = new System.Diagnostics.TextWriterTraceListener(TextWriter.Synchronized(output));
        System.Diagnostics.Trace.Listeners.Add(trace);
        try
        {
            await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
            string id = Assert.IsType<string>(fixture.Engine.SaveState.SessionId);
            fixture.Transport.ChangeState(false);
            fixture.Transport.ChangeState(true);
            await fixture.ExecuteAsync("CREATE TRIGGER fail_trace BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;");
            fixture.Transport.Feed("0,1,2\n");
            await fixture.Transport.DisconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<IOException>(() => fixture.Engine.StopAsync());
            await fixture.ExecuteAsync("DROP TRIGGER fail_trace;");
            await fixture.Engine.RetryAsync();
            trace.Flush();
            var log = output.ToString();
            Assert.Contains("采集会话已创建 " + id, log);
            Assert.Contains("通道", log);
            Assert.Contains("X", log);
            Assert.Contains("Z", log);
            Assert.Contains("连接状态: 已断开", log);
            Assert.Equal(2, log.Split("连接状态: 已连接").Length - 1);
            Assert.Contains("重试保存会话 " + id, log);
            Assert.Contains("重试保存完成", log);
            Assert.Contains("采集会话已结束 " + id, log);
            Assert.Contains("接纳 1 条，已提交 1 条", log);
        }
        finally
        {
            System.Diagnostics.Trace.Listeners.Remove(trace);
            await fixture.ExecuteAsync("DROP TRIGGER IF EXISTS fail_trace;");
        }
    });

    [Fact]
    public Task OversizedBlockShowsTheTotalUnacceptedBytesAfterTheFinalCallback() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(receiveCapacity: ReceiveQueue.BlockOverhead + 6);
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        fixture.Transport.Feed("10,0,0\n"); // 7 字节，无法入队
        await fixture.Transport.DisconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Transport.Feed("2,0,0\n"); // 断开前仍有 6 字节到达
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.Engine.StopAsync();
        await WpfTestHost.PumpAsync();
        Assert.Equal(AcquisitionFaultSource.ReceiveBacklog, fixture.Engine.ReceiveFault?.Source);
        Assert.Equal(13, fixture.Engine.UnacceptedBytes);
        Assert.Contains("13 字节", fixture.ConnectionVm.StatusMessage);
        Assert.Contains("13 字节", fixture.ConnectionVm.UnacceptedNotice);
        await fixture.AssertSessionCompleteAsync(0);
    });

    [Fact]
    public Task PreviewExceptionStopsAndStillClosesTheAcceptedTail() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        var field = fixture.Receiver.GetType().GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(fixture.Receiver, new BrokenPreview((IDataParser)field.GetValue(fixture.Receiver)!));
        fixture.Transport.Feed("0,1,2\n3,4");
        await fixture.Transport.DisconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Engine.StopAsync();
        await WpfTestHost.PumpAsync();
        Assert.Equal(3, fixture.Engine.UnacceptedBytes);
        Assert.Contains("3 字节", fixture.ConnectionVm.StatusMessage);
        Assert.Contains("3 字节", fixture.ConnectionVm.UnacceptedNotice);
        Assert.Contains("诊断读取异常", fixture.Engine.ReceiveFault?.Reason);
        Assert.Contains("诊断读取异常", fixture.ConnectionVm.StatusMessage);
        Assert.Equal(AcquisitionFaultSource.Processing, fixture.Engine.ReceiveFault?.Source);
        Assert.Equal(9, fixture.Engine.ReceivedBytes);
        Assert.Equal(6, ((IDataParser)field.GetValue(fixture.Receiver)!).ConsumedBytes);
        Assert.Equal(1, fixture.Engine.ParseErrors);
        Assert.Equal(1, fixture.Engine.SaveState.Accepted);
        Assert.Equal(1, fixture.Engine.SaveState.Saved);
        Assert.Equal(0, fixture.Engine.SaveState.Pending);
        Assert.Equal(1, fixture.ConnectionVm.ParsedReadingCount);
        Assert.Equal(1, fixture.ConnectionVm.ParseErrorCount);
        Assert.Equal(0, fixture.ConnectionVm.DroppedParseRecords);
        Assert.False(fixture.Engine.IsActive);
        await fixture.AssertSessionCompleteAsync(1);
        var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
        Assert.Equal([0d, 1, 2], Assert.Single(await fixture.Storage.GetReadingsAsync(session.Id)).ChannelValues);
    });

    [Fact]
    public Task PreviewFailurePreservesEveryCompleteFrameAndCountsTheLateTailOnce() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync();
        var raw = new List<MagnetometerReading>();
        var display = new List<MagnetometerReading>();
        fixture.Bus.ReadingReceived += raw.Add;
        fixture.Bus.ProcessedReadingReceived += display.Add;
        await fixture.ConnectionVm.ConnectCommand.ExecuteAsync(null);
        var field = fixture.Receiver.GetType().GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(fixture.Receiver, new BrokenPreview((IDataParser)field.GetValue(fixture.Receiver)!));
        // 两个完整帧和第三帧的前三字节。诊断出错触发停收，断开完成前还会有尾块到达。
        fixture.Transport.Feed("0,1,2\n1,2,3\n2,3");
        await fixture.Transport.DisconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Transport.Feed(",4\n");
        fixture.Transport.ReleaseDisconnect.TrySetResult();
        await fixture.Engine.StopAsync();
        await WpfTestHost.PumpAsync();

        Assert.Equal(18, fixture.Engine.ReceivedBytes);
        Assert.Equal(6, fixture.Engine.UnacceptedBytes);
        Assert.Equal(1, fixture.Engine.ParseErrors);
        Assert.Equal(2, fixture.Engine.ReceiveFault?.AcceptedReadings);
        Assert.Equal(2, fixture.Engine.SaveState.Accepted);
        Assert.Equal(2, fixture.Engine.SaveState.Saved);
        Assert.Equal(0, fixture.Storage.WriteStatus.PendingReadings);
        Assert.Equal(1, fixture.Transport.DisconnectCalls);
        Assert.Contains("6 字节", fixture.ConnectionVm.UnacceptedNotice);
        await fixture.AssertSessionCompleteAsync(2);
        var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
        var saved = await fixture.Storage.GetReadingsAsync(session.Id);
        Assert.Equal(new long[] { 0, 6 }, raw.Select(r => r.ReceiveOffset));
        foreach (var rows in new IEnumerable<MagnetometerReading>[] { raw, display, saved.OrderBy(r => r.Id) })
        {
            Assert.Equal([0d, 1, 2, 1, 2, 3], rows.SelectMany(r => r.ChannelValues));
            Assert.All(rows, r => Assert.False(r.IsOrthogonalityCorrected));
        }
    });

    private sealed class BrokenPreview(IDataParser inner) : IDataParser, IParserDiagnostics
    {
        public long RejectedFrameCount => 0;
        public string? LastError => null;
        public ParseRecordLog Records => throw new InvalidOperationException("诊断读取异常");
        public long ConsumedBytes => inner.ConsumedBytes;
        public void Feed(byte[] data, int offset, int count) => inner.Feed(data, offset, count);
        public void Feed(byte[] data, int offset, int count, DateTime at) => inner.Feed(data, offset, count, at);
        public bool TryParse(out MagnetometerReading? reading) => inner.TryParse(out reading);
        public void Reset() => inner.Reset();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required DatabaseInitializer Database { get; init; }
        public required SqliteStorageService Storage { get; init; }
        public required DataBus Bus { get; init; }
        public required SessionListViewModel Sessions { get; init; }
        public required ConnectionViewModel ConnectionVm { get; init; }
        public required AcquisitionEngine Engine { get; init; }
        public object Receiver => typeof(AcquisitionEngine).GetField("_current", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Engine)!;
        public required DelayedDisconnectConnection Transport { get; init; }
        private string DatabasePath { get; init; } = "";

        public static async Task<Fixture> CreateAsync(Func<SqliteStorageService, IDataStorageService>? decorateStorage = null,
            TimeProvider? clock = null, long receiveCapacity = ReceiveQueue.DefaultCapacity)
        {
            string path = Path.Combine(Path.GetTempPath(), $"acquisition-fault-{Guid.NewGuid():N}.db");
            var database = new DatabaseInitializer(path);
            await database.InitializeAsync();
            var bus = new DataBus { Clock = new AcquisitionClock(clock) };
            var storage = new SqliteStorageService(database, bus);
            var profiles = new SqliteCalibrationRepository(database);
            var corrector = new OrthogonalityCorrector();
            var decorated = decorateStorage?.Invoke(storage) ?? storage;
            var engine = new AcquisitionEngine(bus, decorated, clock ?? TimeProvider.System, receiveCapacity, TimeSpan.FromSeconds(10));
            var sessions = new SessionListViewModel(decorated, new CsvExporter(storage), engine, corrector, profiles);
            var transport = new DelayedDisconnectConnection();
            var connectionVm = new ConnectionViewModel(new Factory(transport), engine, profiles);
            return new Fixture { Database = database, DatabasePath = path, Bus = bus, Storage = storage,
                Sessions = sessions, ConnectionVm = connectionVm, Engine = engine, Transport = transport };
        }

        public async Task ExecuteAsync(string sql)
        {
            using var connection = new SqliteConnection(Database.ConnectionString);
            await connection.OpenAsync();
            await connection.ExecuteAsync(sql);
        }

        /// <summary>另一个程序占着数据库写锁，释放时回滚。</summary>
        public IDisposable OccupyDatabase()
        {
            var connection = new SqliteConnection($"Data Source={DatabasePath}");
            connection.Open();
            connection.BeginTransaction();
            return connection;
        }

        /// <summary>会话已结束，条数正确；第一个通道是序号，核对无缺漏、无重复、顺序不变。</summary>
        public async Task AssertSessionCompleteAsync(int sent)
        {
            var session = Assert.Single(await Storage.GetSessionsAsync());
            Assert.NotNull(session.EndedAt);
            Assert.Equal(sent, session.TotalReadings);
            Assert.Equal(Enumerable.Range(0, sent).Select(i => (double)i),
                (await Storage.GetReadingsAsync(session.Id)).OrderBy(r => r.Id).Select(r => r.ChannelValues[0]));
        }

        public async ValueTask DisposeAsync()
        {
            Transport.ReleaseDisconnect.TrySetResult();
            await Sessions.RetryStorageCommand.ExecuteAsync(null);
            await ConnectionVm.StopAcquisitionAsync();
            Storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(DatabasePath + suffix);
        }
    }

    private sealed class Factory(DelayedDisconnectConnection transport) : IConnectionFactory
    {
        public IDeviceConnection Create(ConnectionConfig config) => transport;
    }

    private sealed class DelayedDisconnectConnection : IDeviceConnection
    {
        public event EventHandler<byte[]>? DataReceived;
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged;
        public bool IsConnected { get; private set; }
        public ConnectionConfig Config { get; } = new();
        public int DisconnectCalls { get; private set; }
        public bool FailDisconnectOnce { get; set; }
        public void ChangeState(bool connected) { IsConnected = connected; ConnectionStateChanged?.Invoke(this, connected); }
        public TaskCompletionSource DisconnectEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDisconnect { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ConnectAsync(CancellationToken ct = default) { IsConnected = true; ConnectionStateChanged?.Invoke(this, true); return Task.CompletedTask; }
        public async Task DisconnectAsync()
        {
            DisconnectEntered.TrySetResult();
            await ReleaseDisconnect.Task.ConfigureAwait(false);
            if (++DisconnectCalls == 1 && FailDisconnectOnce) throw new IOException("端口已被拔出");
            IsConnected = false;
            ConnectionStateChanged?.Invoke(this, false);
        }
        public Task SendAsync(byte[] data, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Feed(string text) => Feed(Encoding.ASCII.GetBytes(text));
        public void Feed(byte[] bytes) => DataReceived?.Invoke(this, bytes);
    }
}
