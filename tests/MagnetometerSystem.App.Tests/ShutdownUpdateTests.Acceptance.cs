using System.IO;
using System.Net;
using System.Net.Sockets;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.App.Tests;

public partial class ShutdownUpdateTests
{
    private static readonly TimeSpan TcpLimit = TimeSpan.FromSeconds(15);

    private sealed class TcpFactory(Action<byte[]>? beforeReceive = null) : IConnectionFactory
    {
        public IDeviceConnection Create(ConnectionConfig config)
        {
            var device = new TcpDeviceConnection(config);
            if (beforeReceive != null) device.DataReceived += (_, bytes) => beforeReceive(bytes);
            return device;
        }
    }

    private static async Task ShowWorkspaceAsync(Fixture f)
    {
        f.Main.IsInitialized = true;
        f.Window.ShowInTaskbar = false;
        f.Window.ShowActivated = false;
        f.Window.Left = f.Window.Top = -10000;
        f.Window.Show();
        await WpfTestHost.PumpAsync();
    }

    private static async Task<TcpClient> OpenPeerAsync(Fixture f, TcpListener listener, byte[] first,
        ProtocolConfig? protocol = null)
    {
        var vm = f.Main.ConnectionVM;
        vm.ProtocolConfig = protocol ?? ProtocolConfig.CreateDefaultAsciiTriaxial();
        vm.SelectedConnectionType = ConnectionType.Tcp;
        vm.IpAddress = "127.0.0.1";
        vm.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepting = listener.AcceptTcpClientAsync();
        var connecting = vm.ConnectCommand.ExecuteAsync(null);
        using var timeout = new CancellationTokenSource(TcpLimit);
        if (await Task.WhenAny(connecting, accepting).WaitAsync(timeout.Token) == connecting)
        {
            await connecting;
            Assert.True(vm.IsConnected, vm.LastError);
        }
        var peer = await accepting.WaitAsync(timeout.Token);
        try
        {
            if (first.Length > 0) await peer.GetStream().WriteAsync(first, timeout.Token);
            await connecting.WaitAsync(timeout.Token);
            Assert.True(vm.IsConnected, vm.LastError);
            await WaitForAsync(() => f.Engine.ReceivedBytes == first.Length, 10);
            return peer;
        }
        catch { peer.Dispose(); throw; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LastTcpByteInFlightReachesDiskBeforeWindowExitOrConcurrentStops(bool exit) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var entered = NewCompletion();
            var closing = NewCompletion();
            using var release = new ManualResetEventSlim();
            await using var f = await Fixture.CreateAsync(raw: true, factory: new TcpFactory(bytes =>
            {
                if (bytes.Length != 1 || bytes[0] != '\n') return;
                entered.TrySetResult();
                release.Wait(TcpLimit);
            }));
            await ShowWorkspaceAsync(f);
            using var peer = await OpenPeerAsync(f, listener, "1,2,3\n4,5,6"u8.ToArray());
            string id = f.Engine.SaveState.SessionId!;
            var protocol = f.Main.ConnectionVM.ProtocolConfig;
            f.Bus.CurrentConnection!.ConnectionStateChanged += (_, connected) =>
            {
                if (!connected) closing.TrySetResult();
            };
            Task? stops = null;
            try
            {
                await peer.GetStream().WriteAsync("\n"u8.ToArray());
                await entered.Task.WaitAsync(TcpLimit);
                if (exit) f.Window.Close();
                else stops = Task.WhenAll(f.Main.ConnectionVM.StopAcquisitionAsync(), f.Engine.StopAsync());
                await closing.Task.WaitAsync(TcpLimit);
                Assert.True(f.Window.IsVisible);
                Assert.False(f.Settings.SaveEntered.Task.IsCompleted);
                if (stops != null) Assert.False(stops.IsCompleted);
            }
            finally { release.Set(); }
            if (stops != null) await stops.WaitAsync(TcpLimit);
            else
            {
                await f.Settings.SaveEntered.Task.WaitAsync(TcpLimit);
                f.Settings.ReleaseSave.TrySetResult();
                await WaitForAsync(() => !f.Window.IsVisible, 10);
            }
            await RecordingAcceptance.CheckAsync(f.Engine, f.Storage, id, protocol,
                [[1, 2, 3], [4, 5, 6]], "1,2,3\n4,5,6\n"u8.ToArray());
            var old = f.Engine.RawProgress!.Directory;
            using (File.Open(Path.Combine(old, "rx-0001.bin"), FileMode.Open, FileAccess.Read, FileShare.None)) { }
            if (exit) return;
            var snapshot = RecordingAcceptance.Snapshot(old);
            using var again = await OpenPeerAsync(f, listener, "7,8,9\n10,"u8.ToArray());
            string next = f.Engine.SaveState.SessionId!;
            Assert.NotEqual(id, next);
            await f.Engine.StopAsync().WaitAsync(TcpLimit);
            Assert.NotEqual(old, f.Engine.RawProgress!.Directory);
            await RecordingAcceptance.CheckAsync(f.Engine, f.Storage, next, protocol, [[7, 8, 9]], "7,8,9\n10,"u8.ToArray());
            RecordingAcceptance.Unchanged(old, snapshot);
            Assert.Equal(2, (await f.Storage.GetReadingsAsync(id)).Count);
        });
}
