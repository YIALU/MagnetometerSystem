using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Dapper;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Processing;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Recording;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.App.Tests;

public partial class ShutdownUpdateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DisplayChangesAndFragmentedAckAreIndependentOfRawWrites(bool enabled) => WpfTestHost.RunAsync(async () =>
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var f = await Fixture.CreateAsync(raw: true, factory: new TcpFactory());
        await ShowWorkspaceAsync(f);
        var vm = f.Main.ConnectionVM;
        var chart = f.Main.RealtimeChartVM;
        var commands = f.Main.DeviceCommandVM;
        await commands.EnsureCatalogLoadedAsync();
        vm.SaveRawMessages = enabled;
        using var db = SqliteConnections.Open(f.Database.ConnectionString);
        const string schema = "SELECT sql FROM sqlite_master WHERE type='table' ORDER BY name";
        var tables = (await db.QueryAsync<string>(schema)).ToArray();
        var received = new ConcurrentQueue<double[]>();
        var displayed = new ConcurrentQueue<double[]>();
        f.Bus.ReadingReceived += r => received.Enqueue(r.ChannelValues);
        f.Bus.ProcessedReadingReceived += r => displayed.Enqueue(r.ChannelValues);
        using var peer = await OpenPeerAsync(f, listener, []);
        var stream = peer.GetStream();
        var id = f.Engine.SaveState.SessionId!;
        var bytes = new List<byte>();
        var rows = new List<double[]>();
        async Task Measure(int x)
        {
            var frame = Encoding.ASCII.GetBytes($"{x},2,3\n");
            bytes.AddRange(frame);
            rows.Add([x, 2, 3]);
            await stream.WriteAsync(frame);
            await WaitForAsync(() => displayed.Count == rows.Count, 10);
            await WpfTestHost.PumpAsync();
        }

        await Measure(1);
        chart.IsPaused = true;
        f.Main.WorkspaceLayout.ToggleFocusCommand.Execute(null);
        Assert.False(f.Main.WorkspaceLayout.DockOpen);
        await Measure(2);
        Assert.True(chart.IsPaused);
        f.Main.WorkspaceLayout.ToggleFocusCommand.Execute(null);
        chart.IsPaused = false;
        chart.IsFilterEnabled = true;
        chart.SelectedFilterType = FilterType.MovingAverage;
        chart.FilterWindowSize = 3;
        vm.ShowHex = true;
        await Measure(30);
        await WaitForAsync(() => string.Join(" ", vm.RawDataLines).Contains("33 30 2C 32 2C 33 0A"), 10);
        chart.RefreshPlot();
        Assert.True(chart.HasChartRenderer);
        Assert.True(chart.IsFilterEnabled);
        vm.ShowHex = false;
        vm.ActiveOrthogonalityProfile = null;
        vm.IsOrthogonalityCorrectionEnabled = true;
        await Measure(4);
        await WaitForAsync(() => vm.LastError.Contains("改正未应用"), 10);
        vm.IsOrthogonalityCorrectionEnabled = false;
        chart.IsFilterEnabled = false;
        f.Main.CurrentPage = AppPage.Data;
        await Measure(5);
        Assert.Equal(AppPage.Data, f.Main.CurrentPage);
        f.Main.CurrentPage = AppPage.Commands;
        await Measure(6);

        // 只在当前测试的写入器阻塞下一批 RX，测量队列未满时 ACK 必须先被命令页识别。
        using var resume = new ManualResetEventSlim();
        var entered = NewCompletion();
        if (enabled)
        {
            var receiver = typeof(AcquisitionEngine).GetField("_current", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(f.Engine)!;
            var file = Assert.IsType<RawFileRecorder>(receiver.GetType().GetProperty("Recording")!.GetValue(receiver));
            file.IoTimeout = TcpLimit + TcpLimit;
            file.BeforeIo = step =>
            {
                if (step == "rx") { entered.TrySetResult(); resume.Wait(TcpLimit); }
            };
        }
        try
        {
            var command = ProtocolConfig.CreateCtmbs3X2000().Commands[0].Commands[1];
            commands.SetProtocolCommands([new CommandGroup { Name = "CTMBS", Commands = [command] }]);
            commands.SelectedCommand = command;
            commands.ResponseTimeoutMs = 10000;
            var tx = Ctmbs3X2000FrameBuilder.BuildRequestBytes(command,
                command.Parameters.ToDictionary(p => p.Key, p => p.DefaultValue));
            var pending = commands.SendSelectedCommandCommand.ExecuteAsync(null);
            var wire = new byte[tx.Length];
            await stream.ReadExactlyAsync(wire).AsTask().WaitAsync(TcpLimit);
            Assert.Equal(tx, wire);
            await WaitForAsync(() => commands.WriteStatus.Contains("已写出"));
            int before = bytes.Count;
            await stream.WriteAsync("$a"u8.ToArray());
            await WaitForAsync(() => f.Engine.ReceivedBytes == before + 2);
            if (enabled) await entered.Task.WaitAsync(TcpLimit);
            await stream.WriteAsync("ck\n"u8.ToArray());
            bytes.AddRange("$ack\n"u8.ToArray());
            await pending.WaitAsync(TcpLimit);
            await WaitForAsync(() => commands.ResponseStatus.Contains("收到设备 ACK"));
            if (enabled) Assert.Equal(before, f.Engine.RawProgress!.Written);
        }
        finally { resume.Set(); }
        f.Main.CurrentPage = AppPage.Workspace;
        await Measure(7);
        await vm.StopAcquisitionAsync().WaitAsync(TcpLimit);
        Assert.Equal(rows.ToArray(), received.ToArray());
        Assert.Equal(rows.ToArray(), displayed.ToArray());
        Assert.Equal(bytes.Count, f.Engine.ReceivedBytes);
        var catalog = new RawRecordingCatalog(f.Database);
        if (enabled)
            await RecordingAcceptance.CheckAsync(f.Engine, f.Storage, id, vm.ProtocolConfig, rows.ToArray(), bytes.ToArray());
        else
        {
            Assert.Null(f.Engine.RawProgress);
            Assert.False(Directory.Exists(catalog.DefaultDirectory));
            Assert.Equal("未开启", catalog.Lookup(id).State);
            Assert.Single(Directory.GetFiles(catalog.CatalogDirectory));
        }
        Assert.Equal(tables, (await db.QueryAsync<string>(schema)).ToArray());
        var json = (await db.QueryAsync<string>("SELECT data FROM readings ORDER BY id")).ToArray();
        Assert.Equal(rows.Count, json.Length);
        for (int n = 0; n < json.Length; n++)
        {
            using var parsed = JsonDocument.Parse(json[n]);
            Assert.Equal(new[] { "isCalibrated", "isOrthoCorrected", "original", "values" },
                parsed.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.Equal(rows[n], parsed.RootElement.GetProperty("values").Deserialize<double[]>());
        }
    });
}
