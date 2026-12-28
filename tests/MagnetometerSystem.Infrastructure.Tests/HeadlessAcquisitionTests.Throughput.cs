using System.Diagnostics;
using System.Text;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed partial class HeadlessAcquisitionTests
{
    // 与 TCP 走同一个接收入口。这里可以控制每次回调交付的字节数，不依赖操作系统的拆包方式。
    private sealed class PacedConnection : IConnectionFactory, IDeviceConnection
    {
        public event EventHandler<byte[]>? DataReceived;
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged;
        public event EventHandler<bool>? ReceiveSegmentChanged;
        public bool IsConnected { get; private set; }
        public ConnectionConfig Config { get; } = new();
        public IDeviceConnection Create(ConnectionConfig config) => this;
        public Task ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            ReceiveSegmentChanged?.Invoke(this, true);
            ConnectionStateChanged?.Invoke(this, true);
            return Task.CompletedTask;
        }
        public void Deliver(byte[] bytes) => DataReceived!.Invoke(this, bytes);
        public Task DisconnectAsync()
        {
            if (!IsConnected) return Task.CompletedTask;
            IsConnected = false;
            ReceiveSegmentChanged?.Invoke(this, false);
            ConnectionStateChanged?.Invoke(this, false);
            return Task.CompletedTask;
        }
        public Task SendAsync(byte[] data, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(100, true)]
    [InlineData(1000, false)]
    [InlineData(1000, true)]
    public Task PacedTcpThroughput(int rate, bool enabled) => MeasureAsync(rate, enabled, "tcp");

    [Theory]
    [InlineData(100, false, "byte")]
    [InlineData(100, true, "byte")]
    [InlineData(1000, false, "byte")]
    [InlineData(1000, true, "byte")]
    [InlineData(100, false, "batch")]
    [InlineData(100, true, "batch")]
    [InlineData(1000, false, "batch")]
    [InlineData(1000, true, "batch")]
    public Task PacedSimulatedThroughput(int rate, bool enabled, string shape) => MeasureAsync(rate, enabled, shape);

    private async Task MeasureAsync(int rate, bool enabled, string shape)
    {
        const int seconds = 5, width = 14;
        int count = rate * seconds;
        var input = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(100, count + 1)
            .Select(n => FormattableString.Invariant($"{n:D5}.00,2,3\r\n"))));
        Assert.Equal((count + 1) * width, input.Length);
        var file = Catalog.Create(enabled: enabled);
        var simulated = new PacedConnection();
        using var peer = shape == "tcp" ? await StartAsync(input[..width], recorder: file) : null;
        if (peer == null)
        {
            await Engine.StartAsync(simulated, simulated.Config, ProtocolConfig.CreateDefaultAsciiTriaxial(), 1000, file);
            simulated.Deliver(input[..width]);
        }
        await WaitUntilAsync(() => Engine.SaveState.Accepted == 1);
        // 首行只作预热。实测包括最后一块排空、提交、刷盘和收尾；文件大小包含首行。
        long callbacks = 0;
        _bus.CurrentConnection!.DataReceived += (_, _) => Interlocked.Increment(ref callbacks);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long peakRx = 0, peakRows = 0, peakRam = 0, peakManaged = 0;
        int group = shape == "batch" ? 10 : 1;
        var clock = Stopwatch.StartNew();
        for (int sent = 0; sent < count;)
        {
            if (clock.Elapsed.TotalSeconds * rate < sent + group) { await Task.Delay(1); continue; }
            int offset = (sent + 1) * width;
            if (peer != null) await peer.GetStream().WriteAsync(input.AsMemory(offset, width));
            else if (shape == "batch") simulated.Deliver(input[offset..(offset + group * width)]);
            else for (int n = 0; n < width; n++) simulated.Deliver([input[offset + n]]);
            sent += group;
            peakRx = Math.Max(peakRx, enabled ? Engine.ReceivedBytes - file.Progress.Written : 0);
            peakRows = Math.Max(peakRows, Engine.SaveState.Pending);
            peakRam = Math.Max(peakRam, Environment.WorkingSet);
            peakManaged = Math.Max(peakManaged, GC.GetTotalMemory(false));
        }
        await WaitForBytesAsync(input.Length);
        var stop = Stopwatch.StartNew();
        await Engine.StopAsync().WaitAsync(Limit);
        stop.Stop();
        var elapsed = clock.Elapsed.TotalSeconds;
        double cpuPercent = (process.TotalProcessorTime - cpu).TotalSeconds / elapsed * 100;
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, Enumerable.Range(100, count + 1).Select(n => new double[] { n, 2, 3 }).ToArray());
        Assert.True(callbacks > 0);
        if (peer == null) Assert.Equal(shape == "batch" ? count / group : count * width, callbacks);
        Assert.Equal(enabled ? "完整" : "未开启", Catalog.Lookup(session.Id).State);
        Assert.Equal(enabled, file.Progress.Complete);
        Assert.Equal(enabled ? input.Length : 0, file.Progress.Flushed);
        if (enabled)
        {
            Assert.Equal(callbacks + 1, file.Progress.LastSequence);
            Assert.Equal(input, File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin")));
        }
        long Size(string name) => enabled ? new FileInfo(Path.Combine(file.Location, name)).Length : 0;
        output.WriteLine($"RAW-BENCH rate={rate} enabled={enabled} source={shape} callbacks={callbacks} " +
            $"bytes/s={count * width / elapsed:F1} rows/s={(Engine.SaveState.Accepted - 1) / elapsed:F1} " +
            $"committed/s={(Engine.SaveState.Saved - 1) / elapsed:F1} cpuOneCore={cpuPercent:F1}% " +
            $"peakPendingBytes={peakRx} peakPendingRows={peakRows} peakRssMiB={peakRam / 1048576.0:F1} " +
            $"peakManagedMiB={peakManaged / 1048576.0:F1} stopMs={stop.Elapsed.TotalMilliseconds:F1} " +
            $"rx={Size("rx-0001.bin")} blocks={Size("blocks.idx")} frames={Size("frames.idx")} " +
            $"fileBytes={(enabled ? Directory.GetFiles(file.Location).Sum(path => new FileInfo(path).Length) : 0)}");
    }
}
