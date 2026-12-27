using System.IO;
using System.Windows;
using System.Windows.Controls;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Infrastructure.Recording;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

public partial class ShutdownUpdateTests
{
    [Fact]
    public Task RecordingFailureShowsOneAlertAndLeavesTheExistingFileAlone() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        var banner = Assert.IsType<TextBlock>(fixture.Window.FindName("RawFailure"));
        var alerts = new List<string>();
        vm.RawFailureRaised += alerts.Add;
        Assert.True(vm.SaveRawMessages);
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.True(vm.IsAcquiring);
        Assert.False(vm.CanConfigureRaw);
        string path = Path.Combine(vm.RawOpenLocation, "rx-0001.bin");
        File.WriteAllBytes(path, [0x42]); // 测试连接只在 Feed 时发出第一个段界
        fixture.Connection.Feed("1,2,3\n");
        await WaitForAsync(() => !vm.IsAcquiring && alerts.Count > 0, 10);
        await WpfTestHost.PumpAsync();
        var alert = Assert.Single(alerts);
        Assert.StartsWith("原始报文写入失败，已停止采集", alert);
        Assert.Contains(vm.RawOpenLocation, alert);
        Assert.Contains("第 1 段，第 1 块，字节位置 0", banner.Text);
        Assert.Contains("6 字节未确认", banner.Text);
        Assert.Equal(Visibility.Visible, banner.Visibility);
        Assert.Contains("重新连接", banner.Text);
        Assert.Equal(new byte[] { 0x42 }, File.ReadAllBytes(path));
        Assert.True(vm.CanConfigureRaw);
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.NotEqual(Path.GetDirectoryName(path), vm.RawOpenLocation);
        Assert.Null(vm.RawFailure);
        fixture.Connection.Feed("4,5,6\n");
        await vm.StopAcquisitionAsync();
        await WpfTestHost.PumpAsync();
        Assert.Single(alerts);
        Assert.Equal(Visibility.Collapsed, banner.Visibility);
        Assert.Equal("4,5,6\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(vm.RawOpenLocation, "rx-0001.bin")));
    });

    [Fact]
    public Task LowSpaceStopsOnceAndFat32ConfirmationCanCancelBeforeCreatingASession() => WpfTestHost.RunAsync(async () =>
    {
        var dialogs = new FakeDialogService();
        long free = 2 * RawVolume.WarnBytes;
        await using var fixture = await Fixture.CreateAsync(raw: true, dialogs: dialogs,
            inspect: _ => new(Interlocked.Read(ref free), DriveType.Removable, "FAT32"));
        var vm = fixture.Main.ConnectionVM;
        int alerted = 0;
        vm.RawFailureRaised += _ => alerted++;
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.Empty(await fixture.Storage.GetSessionsAsync());
        var warning = Assert.Single(dialogs.Confirmations).Message;
        Assert.Contains("移动盘", warning);
        Assert.Contains("4 GB", warning);
        Assert.Equal(0, alerted);
        dialogs.ConfirmAnswer = true;
        await vm.ConnectCommand.ExecuteAsync(null);
        fixture.Connection.Feed("1,2,3\n");
        await WaitForAsync(() => vm.ParsedReadingCount == 1);
        Interlocked.Exchange(ref free, RawVolume.StopBytes - 1);
        await WaitForAsync(() => !vm.IsAcquiring && alerted > 0, 15);
        Assert.Equal(1, alerted);
        Assert.StartsWith("原始报文空间不足，已停止采集", vm.RawFailure);
        Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
    });

    [Fact]
    public Task StopDuringPreflightCannotReopenTheConnection() => WpfTestHost.RunAsync(async () =>
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await Fixture.CreateAsync(raw: true, inspect: _ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            return new(2 * RawVolume.WarnBytes, DriveType.Fixed, "NTFS");
        });
        var vm = fixture.Main.ConnectionVM;
        var connect = vm.ConnectCommand.ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.StopAcquisitionAsync();
        }
        finally { release.Set(); }
        await connect;
        Assert.False(vm.IsAcquiring);
        Assert.False(fixture.Connection.IsConnected);
        Assert.Empty(await fixture.Storage.GetSessionsAsync());
    });

    [Fact]
    public Task FailureDuringShutdownKeepsWindowOpenForTheSingleAlert() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        int alerts = 0;
        vm.RawFailureRaised += _ => alerts++;
        await vm.ConnectCommand.ExecuteAsync(null);
        File.WriteAllBytes(Path.Combine(vm.RawOpenLocation, "rx-0001.bin"), [0x42]);
        fixture.Connection.DisconnectFrame = "1,2,3\n";
        fixture.Settings.ReleaseSave.TrySetResult();
        await Assert.ThrowsAsync<RawRecordingException>(() => fixture.Window.PrepareForExitAsync());
        Assert.True(fixture.Window.IsEnabled);
        Assert.Equal(1, alerts);
        await fixture.Window.PrepareForExitAsync();
        Assert.Equal(1, alerts);
        fixture.Window.CancelExitPreparation();
    });

    [Fact]
    public Task BadDirectoryNeverSilentlyDisablesRecording() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        vm.RawDirectory = fixture.DatabasePath;
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.False(vm.IsAcquiring);
        Assert.True(vm.SaveRawMessages);
        Assert.Empty(await fixture.Storage.GetSessionsAsync());
        Assert.StartsWith("原始报文写入失败，未开始采集", vm.RawFailure);
        vm.SaveRawMessages = false;
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.True(vm.IsAcquiring);
        Assert.Contains("本次只保存读数", vm.RawSummary);
        fixture.Connection.Feed("1,2,3\n");
        await vm.StopAcquisitionAsync();
        var ended = Assert.Single(await fixture.Storage.GetSessionsAsync());
        Assert.Equal(1, ended.TotalReadings);
        Assert.Equal("未开启", new RawRecordingCatalog(fixture.Database).Lookup(ended.Id).State);
    });

    [Fact]
    public Task DeletionConfirmationIdentifiesTheRawDirectoryAndKeepsItDiscoverable() => WpfTestHost.RunAsync(async () =>
    {
        var dialogs = new FakeDialogService { ConfirmAnswer = true };
        await using var fixture = await Fixture.CreateAsync(raw: true, dialogs: dialogs);
        var vm = fixture.Main.ConnectionVM;
        var sessions = fixture.Main.SessionListVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        fixture.Connection.Feed("1,2,3\n");
        await vm.StopAcquisitionAsync();
        await sessions.RefreshSessionsCommand.ExecuteAsync(null);
        var ended = Assert.Single(await fixture.Storage.GetSessionsAsync());
        await WaitForAsync(() => sessions.RawAttachments.GetValueOrDefault(ended.Id)?.State == "完整");
        sessions.SelectedSession = sessions.Sessions.Single(s => s.Id == ended.Id);
        Assert.Equal(vm.RawOpenLocation, sessions.SelectedRaw!.Directory);
        await sessions.DeleteSessionCommand.ExecuteAsync(sessions.SelectedSession);
        var confirm = Assert.Single(dialogs.Confirmations).Message;
        Assert.Contains("位置登记将保留", confirm);
        Assert.Contains(vm.RawOpenLocation, confirm);
        Assert.Contains(ended.Id, confirm);
        Assert.Empty(await fixture.Storage.GetSessionsAsync());
        Assert.Equal("完整", new RawRecordingCatalog(fixture.Database).Lookup(ended.Id).State);
    });

    [Fact]
    public Task DisconnectTailIsReportedAsPreservedBeforeAndAfterDatabaseRetry() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        using var db = new SqliteConnection($"Data Source={fixture.DatabasePath}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;";
        command.ExecuteNonQuery();
        try
        {
            fixture.Connection.DisconnectFrame = "4,5,6\n";
            fixture.Connection.Feed("1,2,3\n");
            await WaitForAsync(() => fixture.Main.HasStorageError && vm.UnacceptedNotice?.Contains("已保存在原始报文里") == true, 10);
            Assert.Contains("6 字节", vm.UnacceptedNotice);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER refuse;";
            command.ExecuteNonQuery();
        }
        await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Contains("6 字节未接纳，已保存在原始报文里", vm.UnacceptedNotice);
        Assert.Equal("1,2,3\n4,5,6\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(vm.RawOpenLocation, "rx-0001.bin")));
        Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
    });

    [Fact]
    public void MixedCoverageDoesNotClaimThatUnconfirmedBytesWereSaved()
    {
        var text = ConnectionViewModel.DescribeUnaccepted(12, 30, new RawProgress("raw", 28, 22));
        Assert.Contains("4 字节已保存在原始报文里", text);
        Assert.Contains("8 字节尚未确认刷盘", text);
    }
}
