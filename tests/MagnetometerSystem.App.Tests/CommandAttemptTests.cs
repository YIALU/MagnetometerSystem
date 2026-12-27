using System.Text;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using AppSettings = MagnetometerSystem.Infrastructure.Configuration.AppSettings;

namespace MagnetometerSystem.App.Tests;

/// <summary>每次发送尝试各自的本地结果、字节数和应答归属，以及 ERR 只记录一次（Issue #36 复核）。</summary>
public sealed class CommandAttemptTests
{
    private static DeviceCommand Stop => ProtocolConfig.CreateCtmbs3X2000().Commands.SelectMany(g => g.Commands).Single(c => c.Template == "stp");
    private static DeviceCommand SetRate => CommandCatalog.CreateDefault().Groups.SelectMany(g => g.Commands).Single(c => c.Name == "设置采样率 (ASCII)");
    private static DeviceCommand Expecting(string name, string response) =>
        new() { Name = name, Template = name, AppendNewline = false, ExpectedResponse = response };

    /// <summary>收到 ACK 之后，没有写出的尝试不能再显示上一条的 ACK 和字节数。</summary>
    [Theory]
    [InlineData("参数")]
    [InlineData("HEX")]
    [InlineData("应答定义")]
    [InlineData("断开")]
    public Task AttemptThatIsNotWritten_DoesNotShowThePreviousAck(string failure) => RunAsync(async (vm, device, _) =>
    {
        var acknowledged = Send(vm, Stop);
        device.Receive("$ack\n");
        await acknowledged;
        Assert.Contains("收到设备 ACK", vm.ResponseStatus);
        Assert.True(vm.LastSendByteCount > 0);

        switch (failure)
        {
            case "参数":
                vm.SelectedCommand = SetRate;
                vm.CurrentParameters.Single().Value = "n/a";
                await vm.SendSelectedCommandCommand.ExecuteAsync(null);
                break;
            case "HEX":
                vm.FreeIsHexMode = true; vm.FreeCommandText = "0G";
                await vm.SendFreeCommandCommand.ExecuteAsync(null);
                break;
            case "应答定义":
                await Send(vm, Expecting("BAD", "\\xZ"));
                break;
            default:
                device.IsConnected = false;
                await Send(vm, Expecting("X", "OK"));
                break;
        }

        Assert.Single(device.Sent);
        Assert.StartsWith(failure == "断开" ? "写出失败" : "未发送", vm.WriteStatus);
        Assert.Equal(0, vm.LastSendByteCount);
        Assert.DoesNotContain("ACK", vm.ResponseStatus);
        Assert.Contains("没有发送", vm.ResponseStatus);
    });

    [Fact]
    public Task AckOfAnEarlierCommand_IsNotShownForALaterAttemptThatWasRejected() => RunAsync(async (vm, device, _) =>
    {
        var waiting = Send(vm, Stop);
        vm.FreeIsHexMode = true; vm.FreeCommandText = "0G";
        await vm.SendFreeCommandCommand.ExecuteAsync(null);
        device.Receive("$ack\n");
        await waiting;

        Assert.StartsWith("未发送", vm.WriteStatus);
        Assert.Equal(0, vm.LastSendByteCount);
        Assert.DoesNotContain("ACK", vm.ResponseStatus);
        // 收发记录中，这个 ACK 仍归前一条命令。
        var ack = Assert.Single(Received(vm));
        Assert.StartsWith("设备返回 ACK", ack.Result);
        Assert.Equal(Stop.Name, ack.Command);
    });

    [Fact]
    public Task ReplyAfterAnEarlierTimeout_IsNotCreditedToTheNextCommand() => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Expecting("FIRST", "OK\\n"));
        var second = Send(vm, Expecting("SECOND", "OK\\n"));
        device.Receive("OK\n");
        await second.WaitAsync(TimeSpan.FromSeconds(3)); // 不能确定归属时不必等到超时

        Assert.Contains("不能确定", vm.ResponseStatus);
        Assert.Contains("FIRST", vm.ResponseStatus);
        Assert.DoesNotContain(Received(vm), e => e.Level == "ok");
    });

    [Fact]
    public Task EnoughRepliesForBothCommands_ConfirmTheSecond() => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Stop);
        var second = Send(vm, Stop);
        device.Receive("$ack\n$ack\n");
        await second;
        Assert.DoesNotContain("不能确定", vm.ResponseStatus);
        Assert.Contains("收到设备 ACK", vm.ResponseStatus);
    });

    [Fact]
    public Task LateReplyBeforeTheNextCommand_IsRecordedForTheTimedOutOne() => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Stop);
        device.Receive("$a"); device.Receive("ck\n");
        var late = Received(vm)[^1];
        Assert.Equal(Stop.Name, late.Command);
        Assert.Contains("迟到", late.Result);
        Assert.Contains("超时", vm.ResponseStatus);

        var second = Send(vm, Stop);
        device.Receive("$ack\n");
        await second;
        Assert.DoesNotContain("不能确定", vm.ResponseStatus);
        Assert.Equal("ok", Received(vm)[^1].Level);
    });

    /// <summary>几条命令的迟到应答可能一次收到，也可能分开收到：核销的条数不取决于怎样分包。</summary>
    [Theory]
    [InlineData("$ack\n$ack\n")]
    [InlineData("$ack\n$a", "ck\n")]
    [InlineData("$ack\n", "$ack\n")]
    public Task LateRepliesOfSeveralCommands_AreAllAccountedFor(params string[] received) => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Stop);
        await TimeOut(vm, Stop);
        foreach (var text in received) device.Receive(text);

        var next = Send(vm, Stop);
        device.Receive("$ack\n");
        await next;
        Assert.DoesNotContain("不能确定", vm.ResponseStatus);
        Assert.Equal("ok", Received(vm)[^1].Level);
    });

    [Fact]
    public Task DifferentExpectedReply_IsStillConfirmedAfterATimeout() => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Expecting("FIRST", "OK1\\n"));
        var second = Send(vm, Expecting("SECOND", "OK2\\n"));
        device.Receive("OK2\n");
        await second;
        Assert.DoesNotContain("不能确定", vm.ResponseStatus);
        Assert.Equal("ok", Received(vm)[^1].Level);
    });

    /// <summary>等待另一条命令时收到的、内容不同的迟到应答也要核销，并记在原来那条名下。</summary>
    [Theory]
    [InlineData("OK1\n", "OK2\n")]
    [InlineData("OK", "1\nOK2\n")]
    [InlineData("OK1\nOK2\n")]
    public Task LateReplyWhileAnotherCommandWaits_IsAccountedFor(params string[] received) => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Expecting("A", "OK1\\n"));
        var second = Send(vm, Expecting("B", "OK2\\n"));
        foreach (var text in received) device.Receive(text);
        await second;
        Assert.DoesNotContain("不能确定", vm.ResponseStatus);
        Assert.Equal(("B", "ok"), (Received(vm)[^1].Command, Received(vm)[^1].Level));
        if (received[0] == "OK1\n")
        {
            Assert.Equal("A", Received(vm)[0].Command);
            Assert.Contains("迟到", Received(vm)[0].Result);
        }

        var third = Send(vm, Expecting("C", "OK1\\n"));
        device.Receive("OK1\n");
        await third;
        Assert.DoesNotContain("不能确定", vm.ResponseStatus);
        Assert.Equal("ok", Received(vm)[^1].Level);
    });

    /// <summary>半条应答跨过下一次发送：无论两条命令的应答是否相同，都算给原来那条，后面的命令仍能确认。</summary>
    [Theory]
    [InlineData("OK2\\n", "1\nOK2\n")]
    [InlineData("OK1\\n", "1\nOK1\n")]
    public Task LateReplySplitAcrossTheNextSend_IsAccountedFor(string secondReply, string rest) => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Expecting("A", "OK1\\n"));
        device.Receive("OK");
        foreach (var (command, received) in new[] { (Expecting("B", secondReply), rest), (Expecting("C", "OK1\\n"), "OK1\n") })
        {
            var send = Send(vm, command);
            device.Receive(received);
            await send;
            Assert.DoesNotContain("不能确定", vm.ResponseStatus);
            Assert.Equal((command.Name, "ok"), (Received(vm)[^1].Command, Received(vm)[^1].Level));
        }
    });

    [Fact]
    public Task ReplySplitByItsOwnTimeout_IsAccountedFor() => RunAsync(async (vm, device, _) =>
    {
        vm.ResponseTimeoutMs = 200;
        var first = Send(vm, Expecting("A", "OK1\\n"));
        device.Receive("OK");
        await first;
        device.Receive("1\n");
        Assert.Contains("迟到", Received(vm)[^1].Result);

        vm.ResponseTimeoutMs = 20000;
        var second = Send(vm, Expecting("B", "OK1\\n"));
        device.Receive("OK1\n");
        await second;
        Assert.DoesNotContain("不能确定", vm.ResponseStatus);
    });

    /// <summary>没有配置应答的命令也可能引起同样的应答：不能据此认定之前那条已经答复。</summary>
    [Fact]
    public Task ReplyDuringACommandWithoutAnExpectedReply_LeavesTheDoubt() => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Expecting("A", "OK1\\n"));
        vm.ResponseTimeoutMs = 200;
        var free = Send(vm, Expecting("FREE", ""));
        device.Receive("OK1\n");
        await free;

        vm.ResponseTimeoutMs = 20000;
        var next = Send(vm, Expecting("B", "OK1\\n"));
        device.Receive("OK1\n");
        await next;
        Assert.Contains("不能确定", vm.ResponseStatus);
    });

    /// <summary>丢过一次应答后，不会让之后的命令永远不能确认。</summary>
    [Fact]
    public Task ReplyLongAfterATimeout_IsNoLongerInDoubt() => RunAsync(async (vm, device, _) =>
    {
        vm.LateReplyWindow = TimeSpan.Zero;
        await TimeOut(vm, Stop);
        await Task.Delay(5);
        var second = Send(vm, Stop);
        device.Receive("$ack\n");
        await second;
        Assert.DoesNotContain("不能确定", vm.ResponseStatus);
    });

    [Fact]
    public Task NewConnection_StartsWithoutThePreviousResult() => RunAsync(async (vm, device, bus) =>
    {
        var first = Send(vm, Stop);
        device.Receive("$ack\n");
        await first;
        await using var next = new FakeConnection();
        bus.PublishConnectionChanged(next);
        Assert.Equal(0, vm.LastSendByteCount);
        Assert.DoesNotContain("已写出", vm.WriteStatus);
        Assert.DoesNotContain("ACK", vm.ResponseStatus);
    });

    /// <summary>原编号 26：一次 $err 只标记收到它的那一条，之后的普通数据不再标成 ERR。</summary>
    [Fact]
    public Task ErrIsRecordedOncePerErrReceived() => RunAsync(async (vm, device, _) =>
    {
        var send = Send(vm, Stop);
        foreach (var text in new[] { "$err\n", "001\n", "002\n", "$er", "r\n", "003\n" }) device.Receive(text);
        Assert.Equal([true, false, false, false, true, false], Received(vm).Select(e => e.Result.Contains("ERR")));
        Assert.Equal(["warn", "", "", "", "warn", ""], Received(vm).Select(e => e.Level));
        Assert.Contains("ERR", vm.ResponseStatus);
        device.Receive("$ack\n");
        await send;
        Assert.StartsWith("设备返回 ACK", Received(vm)[^1].Result);
    });

    // ---- 夹具 ----

    private static Task RunAsync(Func<DeviceCommandViewModel, FakeConnection, DataBus, Task> test) => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus();
        await using var device = new FakeConnection();
        using var vm = new DeviceCommandViewModel(bus, new EmptyConfig()) { ResponseTimeoutMs = 20000 };
        bus.PublishConnectionChanged(device);
        await test(vm, device, bus);
    });

    private static Task Send(DeviceCommandViewModel vm, DeviceCommand command)
    {
        vm.SelectedCommand = command;
        return vm.SendSelectedCommandCommand.ExecuteAsync(null);
    }

    private static async Task TimeOut(DeviceCommandViewModel vm, DeviceCommand command)
    {
        vm.ResponseTimeoutMs = 20;
        await Send(vm, command);
        await WpfTestHost.PumpAsync();
        Assert.Contains("超时", vm.ResponseStatus);
        vm.ResponseTimeoutMs = 20000;
    }

    private static TrafficEntry[] Received(DeviceCommandViewModel vm)
    {
        vm.TrafficCopyText(); // 立即并入缓冲中的记录
        return vm.TrafficEntries.Where(e => e.Kind == TrafficKind.Rx).ToArray();
    }

    private sealed class FakeConnection : IDeviceConnection
    {
        public List<byte[]> Sent { get; } = [];
        public bool IsConnected { get; set; } = true;
        public ConnectionConfig Config { get; } = new();
        public event EventHandler<byte[]>? DataReceived;
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged { add { } remove { } }
        public void Receive(string text) => DataReceived?.Invoke(this, Encoding.ASCII.GetBytes(text));
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task SendAsync(byte[] data, CancellationToken ct = default) { Sent.Add([.. data]); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyConfig : IAppConfigService
    {
        public Task<T?> GetAsync<T>(string key) => Task.FromResult(default(T));
        public Task SetAsync<T>(string key, T value) => Task.CompletedTask;
        public Task<string?> GetRawAsync(string key) => Task.FromResult<string?>(null);
        public Task<bool> TrySetRawAsync(string key, string? expected, string json) => Task.FromResult(true);
        public Task<AppSettings> LoadSettingsAsync() => Task.FromResult(new AppSettings());
        public Task SaveSettingsAsync(AppSettings settings) => Task.CompletedTask;
    }
}
