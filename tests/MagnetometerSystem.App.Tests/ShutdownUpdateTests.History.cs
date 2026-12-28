using System.Net;
using System.Net.Sockets;
using System.Text;
using Dapper;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.App.Tests;

public partial class ShutdownUpdateTests
{
    private static async Task PlaybackIsBlockedAsync(Fixture f)
    {
        var history = f.Main.HistoryPlaybackVM;
        Assert.NotNull(history.LoadedSession);
        Assert.False(history.PlayCommand.CanExecute(null));
        var index = history.CurrentIndex;
        await history.PlayCommand.ExecuteAsync(null);
        history.SeekTo(.5);
        Assert.Equal(index, history.CurrentIndex);
        Assert.False(history.IsPlaying);
        Assert.False(f.Bus.IsPlaybackMode);
    }

    [Fact]
    public Task HistoryJobsCannotReplayIntoLiveDataAndPlaybackAfterStopOnlyDisplays() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            await using var f = await Fixture.CreateAsync(raw: true, factory: new TcpFactory());
            await ShowWorkspaceAsync(f);
            using (var peer = await OpenPeerAsync(f, listener, ConcurrentHistory.Input()))
                await f.Main.ConnectionVM.StopAcquisitionAsync();
            var id = Assert.Single(await f.Storage.GetSessionsAsync()).Id;
            var old = f.Engine.RawProgress!.Directory;
            var row = (await f.Storage.GetReadingsAsync(id)).First();
            await f.Storage.SaveCorrectedReadingsAsync([CorrectedReading.FromOriginal(row, [11, 2, 3], "v1")]);
            var history = f.Main.HistoryPlaybackVM;
            await history.LoadSessionByIdAsync(id);
            Assert.True(history.PlayCommand.CanExecute(null));

            int accepted = 0, displayed = 0;
            f.Bus.ReadingReceived += _ => Interlocked.Increment(ref accepted);
            f.Bus.ProcessedReadingReceived += _ => Interlocked.Increment(ref displayed);
            var protocol = ConcurrentHistory.LiveProtocol();
            using var live = await OpenPeerAsync(f, listener, [], protocol);
            var current = f.Engine.SaveState.SessionId!;
            const int count = 501;
            var inputs = Enumerable.Range(7001, count).ToArray();
            var expected = inputs.Select(n => new double[] { 9, 8, n }).ToArray();
            var data = Encoding.ASCII.GetBytes(string.Concat(inputs.Select(n => $"{n},8,9\n")));
            await ConcurrentHistory.RunAsync(f.Database, f.Storage, f.Engine, id, old, async () =>
            {
                await PlaybackIsBlockedAsync(f);
                Assert.Equal(0, Volatile.Read(ref displayed));
                await live.GetStream().WriteAsync(data);
            });
            await WaitForAsync(() => f.Engine.SaveState.Saved == count, 10);
            await PlaybackIsBlockedAsync(f);
            Assert.Equal(0, live.Available);
            await f.Main.ConnectionVM.StopAcquisitionAsync();
            await RecordingAcceptance.CheckAsync(f.Engine, f.Storage, current, protocol, expected, data);
            Assert.Equal(count, accepted);
            Assert.Equal(count, displayed);
            var directory = f.Engine.RawProgress!.Directory;
            var before = RecordingAcceptance.Snapshot(directory);
            var original = RecordingAcceptance.Snapshot(old);
            Assert.True(history.PlayCommand.CanExecute(null));
            await history.PlayCommand.ExecuteAsync(null);
            history.SeekTo(.5);
            Assert.True(f.Bus.IsPlaybackMode);
            Assert.True(displayed > count);
            history.StopCommand.Execute(null);
            Assert.False(f.Bus.IsPlaybackMode);
            Assert.Equal(count, accepted);
            Assert.Equal(2, (await f.Storage.GetSessionsAsync()).Count);
            await RecordingAcceptance.CheckAsync(f.Engine, f.Storage, current, protocol, expected, data);
            RecordingAcceptance.Unchanged(directory, before);
            RecordingAcceptance.Unchanged(old, original);
        });

    [Fact]
    public Task ReconnectAndUnsavedTailBothExcludePlayAndSeekUntilRetry() =>
        WpfTestHost.RunAsync(async () =>
        {
            await using var f = await Fixture.CreateAsync(raw: true);
            var vm = f.Main.ConnectionVM;
            await vm.ConnectCommand.ExecuteAsync(null);
            f.Connection.Feed("1,2,3\n4,5,6\n");
            await vm.StopAcquisitionAsync();
            var history = f.Main.HistoryPlaybackVM;
            await history.LoadSessionByIdAsync(Assert.Single(await f.Storage.GetSessionsAsync()).Id);
            Assert.True(history.PlayCommand.CanExecute(null));
            await vm.ConnectCommand.ExecuteAsync(null);
            var current = f.Engine.SaveState.SessionId!;
            f.Connection.ChangeState(false);
            Assert.NotNull(f.Bus.CurrentConnection);
            Assert.False(f.Bus.CurrentConnection.IsConnected);
            await PlaybackIsBlockedAsync(f);
            f.Connection.ChangeState(true);
            using var db = SqliteConnections.Open(f.Database.ConnectionString);
            await db.ExecuteAsync("CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;");
            try
            {
                f.Connection.Feed("7,8,9\n");
                await WaitForAsync(() => f.Main.HasStorageError && f.Engine.StopError != null, 10);
                Assert.Null(f.Bus.CurrentConnection);
                Assert.True(f.Bus.IsLiveAcquisitionActive);
                await PlaybackIsBlockedAsync(f);
            }
            finally { await db.ExecuteAsync("DROP TRIGGER refuse;"); }
            var directory = f.Engine.RawProgress!.Directory;
            var snapshot = RecordingAcceptance.Snapshot(directory);
            await f.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
            Assert.True(history.PlayCommand.CanExecute(null));
            Assert.Equal([7d, 8, 9], Assert.Single(await f.Storage.GetReadingsAsync(current)).ChannelValues);
            RecordingAcceptance.Unchanged(directory, snapshot);
        });
}
