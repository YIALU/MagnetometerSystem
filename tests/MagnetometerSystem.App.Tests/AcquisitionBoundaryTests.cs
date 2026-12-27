using MagnetometerSystem.Core.Acquisition;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Dapper;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>用相同的 TCP 输入和临时 SQLite 对照迁移前后的行为。等待接收回调，不用界面刷新推断字节已到达。</summary>
public class AcquisitionBoundaryTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ImmediateFirstFrameAndMixedInputKeepValuesAndOrder(bool binary) => WpfTestHost.RunAsync(async () =>
    {
        await using var run = await Loopback.CreateAsync();
        // 两种协议同样的三条有效读数，夹一条空列或坏 XOR，末尾留半帧。
        byte[] first, rest;
        if (binary)
        {
            run.Vm.ProtocolConfig = ProtocolConfig.CreateDefaultBinaryTriaxialSegments();
            first = Convert.FromHexString("AA550C0000C8420000004000004040390DAA55");
            rest = Convert.FromHexString("0C000080400000A0400000C040AC0D" +
                "AA550C0000F0C00000004100001041D30DAA550C000000000000304100004041830DAA55");
        }
        else
        {
            first = "00100.00,2,3\r\n4,"u8.ToArray();
            rest = ",6\r\n-7.5,8,9\n0,11,12\n13,14"u8.ToArray();
        }

        using var peer = await run.ConnectAsync(first);
        await run.WaitForBytesAsync(first.Length);
        await peer.GetStream().WriteAsync(rest);
        await run.WaitForBytesAsync(first.Length + rest.Length);
        await run.Vm.StopAcquisitionAsync().WaitAsync(Limit);
        await run.CheckRowsAsync([[100, 2, 3], [-7.5, 8, 9], [0, 11, 12]]);
        Assert.True(run.Vm.ParseErrorCount > 0);
    });

    [Fact]
    public Task ManualStopKeepsTheFinalByteAlreadyReadByTcp() => WpfTestHost.RunAsync(async () =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool released = false;
        using var release = new ManualResetEventSlim();
        await using var run = await Loopback.CreateAsync(bytes =>
        {
            // TCP 已读到最后一个字节，采集订阅者还没有接到这次通知。
            if (bytes.Length != 1 || bytes[0] != '\n') return;
            entered.TrySetResult();
            released = release.Wait(Limit + Limit);
        });
        using var peer = await run.ConnectAsync("1,2,3"u8.ToArray());
        run.Bus.CurrentConnection!.ConnectionStateChanged += (_, connected) =>
        {
            if (!connected) disconnected.TrySetResult();
        };
        await run.WaitForBytesAsync(5);
        Task stop;
        try
        {
            await peer.GetStream().WriteAsync("\n"u8.ToArray());
            await entered.Task.WaitAsync(Limit);
            stop = run.Vm.StopAcquisitionAsync();
            // 当前 TCP 在等待回调前先通知断开，这个通知不能清空尚未拼完的一帧。
            await disconnected.Task.WaitAsync(Limit);
            Assert.False(stop.IsCompleted);
        }
        finally { release.Set(); }
        await stop.WaitAsync(Limit);
        Assert.True(released);
        await run.CheckRowsAsync([[1, 2, 3]]);
    });

    [Fact]
    public Task SlowRawDataPanelDoesNotBlockTheNextReceiveCallback() => WpfTestHost.RunAsync(async () =>
    {
        await using var run = await Loopback.CreateAsync();
        using var peer = await run.ConnectAsync();
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var delivered = new ManualResetEventSlim();
        run.Bus.CurrentConnection!.DataReceived += (_, data) =>
        {
            if (data.Contains((byte)'\n')) delivered.Set();
        };
        // 在真实 Dispatcher 上更新列表时让对端补齐这一帧，最后一个订阅者应能在界面恢复前收到字节。
        run.Vm.RawDataLines.CollectionChanged += (_, _) =>
        {
            if (result.Task.IsCompleted) return;
            try
            {
                peer.GetStream().Write(",2,3\n"u8);
                result.TrySetResult(delivered.Wait(Limit));
            }
            catch (Exception error) { result.TrySetException(error); }
        };
        await peer.GetStream().WriteAsync("1"u8.ToArray());
        bool whileBusy = await result.Task.WaitAsync(Limit + Limit);
        await run.WaitForBytesAsync(6);
        await run.Vm.StopAcquisitionAsync().WaitAsync(Limit);
        await run.CheckRowsAsync([[1, 2, 3]]);
        Assert.True(whileBusy, "原始报文面板更新期间，下一块无法通过接收回调");
    });

    [Fact]
    public Task ConcurrentStopsWaitForOneTailAndOneSessionEnd() => WpfTestHost.RunAsync(async () =>
    {
        await using var run = await Loopback.CreateAsync();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ended = 0, stopped = 0;
        run.Bus.SessionEnded += _ => Interlocked.Increment(ref ended);
        run.Bus.AcquisitionStopped += () => Interlocked.Increment(ref stopped);
        run.Bus.AcquisitionStopping += () => { stopping.TrySetResult(); return release.Task; };
        using var peer = await run.ConnectAsync("1,2,3\n4,5,6\n"u8.ToArray());
        await run.WaitForBytesAsync(12);
        var first = run.Vm.StopAcquisitionAsync();
        try
        {
            await stopping.Task.WaitAsync(Limit);
            var second = run.Vm.StopAcquisitionAsync();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.True(run.Bus.IsLiveAcquisitionActive);
            release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(Limit);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(1, ended);
        Assert.Equal(1, stopped);
        await run.CheckRowsAsync([[1, 2, 3], [4, 5, 6]]);
    });

    [Fact]
    public Task SqliteFaultStopsTcpAndRetryOnlyCommitsTheMissingRow() => WpfTestHost.RunAsync(async () =>
    {
        await using var run = await Loopback.CreateAsync();
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Storage.WriteStatusChanged += s => { if (s.SavedReadings == 1) committed.TrySetResult(); };
        run.Bus.AcquisitionFaulted += _ => fault.TrySetResult();
        using var peer = await run.ConnectAsync("1,2,3\n"u8.ToArray());
        await committed.Task.WaitAsync(Limit);
        using var db = new SqliteConnection(run.Database.ConnectionString);
        await db.OpenAsync();
        await db.ExecuteAsync("CREATE TRIGGER fail_tail BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'tail'); END;");
        try
        {
            await peer.GetStream().WriteAsync("4,5,6\n"u8.ToArray());
            await fault.Task.WaitAsync(Limit);
            var eof = await peer.GetStream().ReadAsync(new byte[1].AsMemory()).AsTask().WaitAsync(Limit);
            Assert.Equal(0, eof);
            await Assert.ThrowsAsync<IOException>(() => run.Vm.StopAcquisitionAsync().WaitAsync(Limit));
            Assert.True(run.Bus.IsLiveAcquisitionActive);
            Assert.Equal(1, run.Storage.WriteStatus.SavedReadings);
            Assert.Equal(1, run.Storage.WriteStatus.PendingReadings);
            Assert.Null(Assert.Single(await run.Storage.GetSessionsAsync()).EndedAt);
        }
        finally
        {
            await db.ExecuteAsync("DROP TRIGGER fail_tail;");
            await run.Sessions.RetryStorageCommand.ExecuteAsync(null).WaitAsync(Limit);
        }
        await run.CheckRowsAsync([[1, 2, 3], [4, 5, 6]]);
    });

    private sealed class Loopback : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"acquisition-{Guid.NewGuid():N}.db");
        private readonly ConcurrentQueue<MagnetometerReading> _accepted = new();
        private long _received;
        public DataBus Bus { get; } = new();
        public DatabaseInitializer Database { get; private set; } = null!;
        public SqliteStorageService Storage { get; private set; } = null!;
        public SessionListViewModel Sessions { get; private set; } = null!;
        public ConnectionViewModel Vm { get; private set; } = null!;

        public static async Task<Loopback> CreateAsync(Action<byte[]>? beforeReceive = null)
        {
            var run = new Loopback();
            run.Database = new DatabaseInitializer(run._path);
            await run.Database.InitializeAsync();
            run.Storage = new SqliteStorageService(run.Database, run.Bus);
            var profiles = new SqliteCalibrationRepository(run.Database);
            var corrector = new OrthogonalityCorrector();
            var engine = new AcquisitionEngine(run.Bus, run.Storage);
            run.Sessions = new SessionListViewModel(run.Storage, new CsvExporter(run.Storage), engine, corrector, profiles);
            run._listener.Start();
            run.Vm = new ConnectionViewModel(new Factory(beforeReceive), engine, profiles)
            {
                SelectedConnectionType = ConnectionType.Tcp, IpAddress = "127.0.0.1",
                Port = ((IPEndPoint)run._listener.LocalEndpoint).Port,
            };
            run.Bus.ReadingReceived += run._accepted.Enqueue;
            run.Bus.ConnectionChanged += connection =>
            {
                if (connection != null)
                    connection.DataReceived += (_, data) => Interlocked.Add(ref run._received, data.Length);
            };
            return run;
        }

        public async Task<TcpClient> ConnectAsync(byte[]? first = null)
        {
            var accept = _listener.AcceptTcpClientAsync();
            var connect = Vm.ConnectCommand.ExecuteAsync(null);
            var peer = await accept.WaitAsync(Limit);
            try
            {
                if (first != null) await peer.GetStream().WriteAsync(first);
                await connect.WaitAsync(Limit);
                Assert.True(Vm.IsConnected, Vm.LastError);
                return peer;
            }
            catch { peer.Dispose(); throw; }
        }

        public async Task WaitForBytesAsync(long expected)
        {
            using var timeout = new CancellationTokenSource(Limit);
            while (Interlocked.Read(ref _received) < expected) await Task.Delay(5, timeout.Token);
            Assert.Equal(expected, Interlocked.Read(ref _received));
        }

        public async Task CheckRowsAsync(double[][] expected)
        {
            await WpfTestHost.PumpAsync();
            var session = Assert.Single(await Storage.GetSessionsAsync());
            Assert.NotNull(session.EndedAt);
            Assert.False(Bus.IsLiveAcquisitionActive);
            Assert.Equal(expected.Length, session.TotalReadings);
            Assert.Equal(expected.Length, Storage.WriteStatus.SavedReadings);
            Assert.Equal(0, Storage.WriteStatus.PendingReadings);
            Assert.Equal(expected, _accepted.Select(r => r.ChannelValues).ToArray());
            var rows = await Storage.GetReadingsAsync(session.Id);
            Assert.Equal(expected, rows.OrderBy(r => r.Id).Select(r => r.ChannelValues).ToArray());
        }

        public async ValueTask DisposeAsync()
        {
            try { await Vm.StopAcquisitionAsync().WaitAsync(Limit); }
            finally
            {
                _listener.Stop();
                Storage.Dispose();
                using (var connection = new SqliteConnection(Database.ConnectionString)) SqliteConnection.ClearPool(connection);
                foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
            }
        }
    }

    private sealed class Factory(Action<byte[]>? beforeReceive) : IConnectionFactory
    {
        public IDeviceConnection Create(ConnectionConfig config)
        {
            var connection = new TcpDeviceConnection(config);
            if (beforeReceive != null) connection.DataReceived += (_, data) => beforeReceive(data);
            return connection;
        }
    }
}
