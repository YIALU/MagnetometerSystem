using System.IO;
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

    /// <summary>
    /// 前一条命令刚超时，30 秒内收到的匹配应答一律不能确定属于哪一条：与应答是否相同、收到几个、怎样分包都无关。
    /// </summary>
    [Theory]
    [InlineData("OK\\n", "OK\\n", "OK\n")]
    [InlineData("OK\\n", "OK\\n", "OK\nOK\n")]
    [InlineData("OK\\n", "OK\\n", "O", "K\nOK\n")]
    [InlineData("OKOK", "OK", "OKOK")]              // 前一条的完整应答里有两个后一条的应答
    [InlineData("OK1\\n", "OK2\\n", "OK2\n")]
    [InlineData("OK1\\n", "OK2\\n", "OK1\n", "OK2\n")]
    [InlineData("", "OK\\n", "OK\n")]               // 前一条没有配置应答，但设备仍可能答复它
    public Task ReplySoonAfterAnEarlierTimeout_IsAlwaysInDoubt(string firstReply, string secondReply, params string[] received) => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Expecting("FIRST", firstReply));
        var second = Send(vm, Expecting("SECOND", secondReply));
        foreach (var text in received) device.Receive(text);
        await second.WaitAsync(TimeSpan.FromSeconds(3)); // 不能确定归属时不必等到超时

        Assert.Contains("不能确定属于哪一条", vm.ResponseStatus);
        Assert.Contains("“FIRST”", vm.ResponseStatus);
        Assert.Contains("超时", vm.ResponseStatus);
        Assert.Equal("warn", Received(vm)[^1].Level);
        Assert.DoesNotContain(Received(vm), e => e.Level == "ok");
    });

    [Fact]
    public Task CtmbsCommandWithItsOwnExpectedReply_IsAlsoInDoubt() => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Expecting("A", "OK"));
        var command = Stop;
        command.ExpectedResponse = "OK";
        var send = Send(vm, command);
        device.Receive("OK");
        await send;
        Assert.Contains("不能确定", vm.ResponseStatus);
    });

    /// <summary>等待别的命令时到达的字节，不能用来认定后来超时的命令已经答复。</summary>
    [Fact]
    public Task BytesReceivedBeforeACommandWasSent_DoNotSettleIt() => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Expecting("A", "A1"));
        var b = Send(vm, Expecting("B", "B1"));
        device.Receive("B1C1");
        await b;
        await TimeOut(vm, Expecting("C", "C1"));
        var d = Send(vm, Expecting("D", "C1"));
        device.Receive("C1");
        await d;
        Assert.Contains("不能确定", vm.ResponseStatus);
        Assert.Contains("“C”", vm.ResponseStatus);
    });

    /// <summary>空闲时收到的数据不改变结论；提示里写的是真正超时的那条，不是收到过应答的那条。</summary>
    [Fact]
    public Task DoubtLastsForTheWholeWindow_AndNamesTheCommandThatTimedOut() => RunAsync(async (vm, device, _) =>
    {
        await TimeOut(vm, Stop);
        device.Receive("$ack\n");
        Assert.Contains("超时", vm.ResponseStatus);
        for (int i = 0; i < 2; i++)
        {
            var next = Send(vm, Expecting($"NEXT{i}", "OK"));
            device.Receive("OK");
            await next;
            Assert.Contains("不能确定", vm.ResponseStatus);
            Assert.Contains($"“{Stop.Name}”", vm.ResponseStatus);
            Assert.DoesNotContain("“NEXT0”", vm.ResponseStatus);
        }
    });

    [Fact]
    public Task ReplyAfterAnInterruptedWrite_IsInDoubtForThatReason() => RunAsync(async (vm, device, _) =>
    {
        device.SendError = new IOException("线缆松动");
        await Send(vm, Expecting("A", "OK"));
        Assert.StartsWith("写出失败", vm.WriteStatus);
        device.SendError = null;
        var next = Send(vm, Expecting("B", "OK"));
        device.Receive("OK");
        await next;
        Assert.Contains("不能确定", vm.ResponseStatus);
        Assert.Contains("“A”", vm.ResponseStatus);
        Assert.DoesNotContain("超时", vm.ResponseStatus);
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

    /// <summary>应答跨过 30 秒窗口才收全：只要有一个字节在窗口内收到，仍不能确定；窗口内收到的无关字节不算。</summary>
    [Theory]
    [InlineData("O", "K", true)]
    [InlineData("x", "OK", false)]
    public Task ReplyThatStartsInsideTheWindow_IsStillInDoubt(string inside, string after, bool inDoubt) => RunAsync(async (vm, device, _) =>
    {
        vm.LateReplyWindow = TimeSpan.FromSeconds(2);
        await TimeOut(vm, Expecting("A", "OK"));
        var second = Send(vm, Expecting("B", "OK"));
        device.Receive(inside);
        await Task.Delay(2300);
        device.Receive(after);
        await second;
        Assert.Equal(inDoubt, vm.ResponseStatus.Contains("不能确定属于哪一条"));
        Assert.Equal(inDoubt ? "warn" : "ok", Received(vm)[^1].Level);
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
        public Exception? SendError { get; set; }
        public Task SendAsync(byte[] data, CancellationToken ct = default)
        {
            Sent.Add([.. data]);
            return SendError is null ? Task.CompletedTask : Task.FromException(SendError);
        }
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
