using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Infrastructure.Recording;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed partial class HeadlessAcquisitionTests
{
    [Theory]
    [InlineData("drain")]
    [InlineData("timeout")]
    [InlineData("stop")]
    public async Task FullQueueBehindRealFileWriterPreservesExactlyTheDeliveredPrefix(string action)
    {
        bool expire = action == "timeout";
        _instance = new AcquisitionEngine(_bus, _storage, _time, 5 * (ReceiveQueue.BlockOverhead + 1),
            expire ? TimeSpan.FromMilliseconds(300) : Limit);
        var file = Catalog.Create();
        file.IoTimeout = Limit + Limit;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        file.BeforeIo = step =>
        {
            if (step != "rx") return;
            entered.TrySetResult();
            release.Wait(Limit + Limit);
        };
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        using var peer = await StartAsync("1"u8.ToArray(), protocol, file);
        string id = Engine.SaveState.SessionId!;
        Task? stop = null;
        try
        {
            await entered.Task.WaitAsync(Limit);
            // 首字节卡在磁盘，随后五块占满预算，第七块已交付但在等空位。
            int sent = 1;
            foreach (byte b in ",2,3\n4"u8.ToArray())
            {
                await peer.GetStream().WriteAsync(new[] { b });
                await WaitForBytesAsync(++sent);
            }
            Assert.Equal(0, file.Progress.Written);
            Assert.Empty(_accepted);
            if (expire)
            {
                await WaitUntilAsync(() => Engine.IsStoppedUnsaved);
                Assert.Equal(AcquisitionFaultSource.ReceiveBacklog, Engine.ReceiveFault?.Source);
                Assert.Equal(7, Engine.ReceiveFault!.BlockSequence);
                Assert.Equal(6, Engine.ReceiveFault.ByteOffset);
            }
            if (action == "stop")
            {
                stop = Engine.StopAsync();
                await WaitUntilAsync(() => Engine.IsStoppedUnsaved);
                Assert.False(stop.IsCompleted);
            }
        }
        finally { release.Set(); }
        if (action == "drain")
        {
            await WaitUntilAsync(() => file.Progress.Written == 7);
            await peer.GetStream().WriteAsync(",5,6\n"u8.ToArray());
            await WaitForBytesAsync(12);
        }
        await (stop ?? Engine.StopAsync()).WaitAsync(Limit);
        if (expire)
        {
            Assert.Equal(1, Engine.UnacceptedBytes);
            Assert.Equal(1, Engine.SaveState.Saved);
            Assert.Equal("1,2,3\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin")));
            var report = new RawRecordingReader(file.Location).Scan();
            Assert.False(report.Complete);
            Assert.Equal(6, report.VerifiedBytes);
            Assert.Equal(1, report.MissingBytes);
        }
        else if (action == "stop")
            await RecordingAcceptance.CheckAsync(Engine, _storage, id, protocol, [[1, 2, 3]], "1,2,3\n4"u8.ToArray());
        else
            await RecordingAcceptance.CheckAsync(Engine, _storage, id, protocol,
                [[1, 2, 3], [4, 5, 6]], "1,2,3\n4,5,6\n"u8.ToArray());
    }
}
