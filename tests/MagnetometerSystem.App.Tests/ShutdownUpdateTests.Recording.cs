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
        Assert.Contains("6 字节没有写入，已丢失", banner.Text);
        Assert.DoesNotContain("待写", vm.RawSummary);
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
    public Task LowSpaceAndFat32AllowConfirmationOrCancelBeforeCreatingASession() => WpfTestHost.RunAsync(async () =>
    {
        var dialogs = new FakeDialogService();
        await using var fixture = await Fixture.CreateAsync(raw: true, dialogs: dialogs,
            inspect: _ => new(0, DriveType.Removable, "FAT32"));
        var vm = fixture.Main.ConnectionVM;
        var warnings = new List<string>();
        vm.RawWarningRaised += warnings.Add;
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.Empty(await fixture.Storage.GetSessionsAsync());
        var warning = Assert.Single(dialogs.Confirmations).Message;
        Assert.Contains("移动盘", warning);
        Assert.Contains("4 GB", warning);
        Assert.Contains("空间即将用完，写满后会停止采集，最后一批读数可能存不下", warning);
        dialogs.ConfirmAnswer = true;
        await vm.ConnectCommand.ExecuteAsync(null);
        fixture.Connection.Feed("1,2,3\n");
        await WaitForAsync(() => vm.ParsedReadingCount == 1);
        Assert.True(vm.IsAcquiring);
        Assert.Contains("空间即将用完", vm.RawWarning);
        Assert.Empty(warnings);
        await vm.StopAcquisitionAsync();
        Assert.Null(vm.RawFailure);
        Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
    });

    [Fact]
    public Task BothWarningsAreShownOnceAndRecoverWithoutStopping() => WpfTestHost.RunAsync(async () =>
    {
        long free = 2 * RawVolume.WarnBytes;
        await using var fixture = await Fixture.CreateAsync(raw: true,
            inspect: _ => new(Interlocked.Read(ref free), DriveType.Fixed, "NTFS"));
        var vm = fixture.Main.ConnectionVM;
        var banner = Assert.IsType<TextBlock>(fixture.Window.FindName("RawWarning"));
        var warnings = new List<string>();
        vm.RawWarningRaised += warnings.Add;
        await vm.ConnectCommand.ExecuteAsync(null);
        fixture.Connection.Feed("1,2,3\n");
        Interlocked.Exchange(ref free, 512L * 1048576);
        await WaitForAsync(() => banner.Text.Contains("512 MiB"), 15);
        Assert.Single(warnings);
        Interlocked.Exchange(ref free, 100L * 1048576);
        await WaitForAsync(() => banner.Text.Contains("100 MiB"), 15);
        Assert.Contains("空间即将用完，写满后会停止采集，最后一批读数可能存不下", banner.Text);
        Interlocked.Exchange(ref free, 2 * RawVolume.WarnBytes);
        await WaitForAsync(() => banner.Visibility == Visibility.Collapsed, 15);
        Interlocked.Exchange(ref free, 50L * 1048576);
        await WaitForAsync(() => banner.Text.Contains("50 MiB"), 15);
        Assert.Equal(2, warnings.Count);
        Assert.Null(vm.RawFailure);
        fixture.Connection.Feed("4,5,6\n");
        await vm.StopAcquisitionAsync();
        Assert.Equal(2, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
    });

    [Fact]
    public Task UnknownSpaceBlocksTheStartWithoutCreatingASession() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true, inspect: _ => throw new IOException("空间查询失败"));
        var vm = fixture.Main.ConnectionVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.Contains("空间查询失败", vm.RawFailure);
        Assert.False(fixture.Connection.IsConnected);
        Assert.Empty(await fixture.Storage.GetSessionsAsync());
    });

    [Fact]
    public Task ActiveSessionDoesNotReadAnOccupiedManifest() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        var sessions = fixture.Main.SessionListVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        var id = Assert.Single(await fixture.Storage.GetSessionsAsync()).Id;
        using var output = new StringWriter();
        using var listener = new System.Diagnostics.TextWriterTraceListener(TextWriter.Synchronized(output));
        using (var held = new FileStream(Path.Combine(vm.RawOpenLocation, "manifest.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            System.Diagnostics.Trace.Listeners.Add(listener);
            try
            {
                await sessions.RefreshSessionsCommand.ExecuteAsync(null);
                await WaitForAsync(() => sessions.RawAttachments.GetValueOrDefault(id)?.State == "保存中");
                Assert.DoesNotContain("原始报文登记不可用 " + id, output.ToString());
            }
            finally { System.Diagnostics.Trace.Listeners.Remove(listener); }
        }
        await vm.StopAcquisitionAsync();
    });

    [Fact]
    public Task ALockedManifestOnlyWarnsAndDoesNotBlockExit() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        var alerts = new List<string>();
        vm.RawFailureRaised += alerts.Add;
        await vm.ConnectCommand.ExecuteAsync(null);
        using var held = File.OpenRead(Path.Combine(vm.RawOpenLocation, "manifest.json"));
        fixture.Connection.Feed("1,2,3\n");
        fixture.Settings.ReleaseSave.TrySetResult();
        await fixture.Window.PrepareForExitAsync();
        await WpfTestHost.PumpAsync();
        Assert.Empty(alerts);
        Assert.Null(vm.RawFailure);
        Assert.Contains("已确认刷盘", vm.RawWarning);
        Assert.Contains("清单未更新", vm.RawWarning);
        Assert.DoesNotContain("写入失败", vm.RawWarning);
        Assert.Empty(Directory.GetFiles(vm.RawOpenLocation, "*.tmp"));
        Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
        fixture.Window.CancelExitPreparation();
    });

    [Fact]
    public Task FrameLockKeepsTheRawBytesAndRetryOnlyRepairsTheIndex() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        string path = Path.Combine(vm.RawOpenLocation, "frames.idx");
        using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            held.Lock(32, 40);
            fixture.Connection.Feed("1,2,3\n4,5,6\n");
            await WaitForAsync(() => !vm.IsAcquiring && vm.RawFailure != null, 15);
            Assert.Contains("帧索引写入失败", vm.RawFailure);
            Assert.Contains("帧索引字节位置 32", vm.RawFailure);
            Assert.Contains("原始报文完整", vm.RawFailure);
            Assert.Contains("另有 6 字节未形成读数，已在原始报文里", vm.RawFailure);
            Assert.True(vm.CanRetryFrameIndex);
        }
        await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.False(vm.CanRetryFrameIndex);
        Assert.Equal(72, new FileInfo(path).Length);
        Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
        Assert.Equal("1,2,3\n4,5,6\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(vm.RawOpenLocation, "rx-0001.bin")));
    });

    [Fact]
    public Task RealFileLockAndSqliteFullKeepThePendingTailUntilRetry() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true, inspect: _ => new(0, DriveType.Fixed, "NTFS"));
        var vm = fixture.Main.ConnectionVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        using var db = new SqliteConnection($"Data Source={fixture.DatabasePath}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE quota(id INTEGER PRIMARY KEY AUTOINCREMENT);
            INSERT INTO quota VALUES(9223372036854775807);
            CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN INSERT INTO quota VALUES(NULL); END;
            """;
        command.ExecuteNonQuery();
        string path = Path.Combine(vm.RawOpenLocation, "rx-0001.bin");
        var turn = fixture.Database.WriteTurns.Turn;
        try
        {
            await turn.WaitAsync();
            try
            {
                fixture.Connection.Feed("1,2,3\n");
                await WaitForAsync(() => fixture.Storage.WriteStatus.PendingReadings == 1, 10);
                using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                held.Lock(6, 6);
                fixture.Connection.Feed("4,5,6\n");
                await WaitForAsync(() => !fixture.Connection.IsConnected && vm.RawFailure != null, 10);
            }
            finally { turn.Release(); }
            await WaitForAsync(() => fixture.Main.HasStorageError && vm.StatusMessage.Contains("停止时保存没有完成"), 10);
            Assert.Contains("原始报文写入失败", vm.RawFailure);
            Assert.Contains("腾出空间后点“重试写入”", vm.RawFailure);
            Assert.Contains("不要关闭软件", vm.RawFailure);
            Assert.Equal(13, Assert.IsType<SqliteException>(fixture.Storage.WriteStatus.WriteFailure).SqliteErrorCode);
            Assert.Equal(1, fixture.Storage.WriteStatus.PendingReadings);
            var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
            Assert.Null(session.EndedAtUtc);
            Assert.Empty(await fixture.Storage.GetReadingsAsync(session.Id));
        }
        finally
        {
            command.CommandText = "DROP TRIGGER refuse;";
            command.ExecuteNonQuery();
        }
        await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.False(vm.IsAcquiring);
        Assert.Equal(0, fixture.Storage.WriteStatus.PendingReadings);
        Assert.DoesNotContain("重试写入", vm.RawFailure);
        var ended = Assert.Single(await fixture.Storage.GetSessionsAsync());
        Assert.NotNull(ended.EndedAtUtc);
        Assert.Equal([1d, 2, 3], Assert.Single(await fixture.Storage.GetReadingsAsync(ended.Id)).ChannelValues);
        Assert.Equal("1,2,3\n"u8.ToArray(), File.ReadAllBytes(path));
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
        var failure = await Assert.ThrowsAsync<RawRecordingException>(() => fixture.Window.PrepareForExitAsync());
        Assert.DoesNotContain(vm.RawOpenLocation, failure.ToString());
        Assert.Contains(Assert.Single(await fixture.Storage.GetSessionsAsync()).Id, failure.Message);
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

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public Task RefusedFramesAreInTheRawFileEvenWhenTheFaultNotificationIsLate(int count) =>
        WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        string input = "1,2,3\n4,5,6\n7,8,9\n"[..(6 * count)];
        using var db = new SqliteConnection($"Data Source={fixture.DatabasePath}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'test fault'); END;";
        command.ExecuteNonQuery();
        using var allowParser = new ManualResetEventSlim();
        using var allowNotification = new ManualResetEventSlim();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(10);
        fixture.Bus.ReadingReceived += _ => { first.TrySetResult(); allowParser.Wait(limit); };
        fixture.Engine.SaveChanged += () =>
        {
            if (fixture.Engine.SaveState.Failure != null && failure.TrySetResult()) allowNotification.Wait(limit);
        };
        fixture.Bus.ConnectionChanged += connection => { if (connection == null) drained.TrySetResult(); };
        var turn = fixture.Database.WriteTurns.Turn;
        try
        {
            Task stopping;
            await turn.WaitAsync();
            try
            {
                fixture.Connection.Feed(input);
                await first.Task.WaitAsync(limit);
                stopping = vm.StopAcquisitionAsync();
                await WaitForAsync(() => fixture.Engine.IsStoppedUnsaved);
            }
            finally { turn.Release(); }
            await failure.Task.WaitAsync(limit);
            allowParser.Set();
            await drained.Task.WaitAsync(limit);
            Assert.Equal(input.Length - 6, fixture.Engine.UnacceptedBytes);
            allowNotification.Set();
            await Assert.ThrowsAsync<IOException>(() => stopping.WaitAsync(limit));
            await WpfTestHost.PumpAsync();
            Assert.Contains($"{input.Length - 6} 字节未接纳，已在原始报文里", vm.UnacceptedNotice);
        }
        finally
        {
            allowParser.Set();
            allowNotification.Set();
            command.CommandText = "DROP TRIGGER refuse;";
            command.ExecuteNonQuery();
        }
        await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Contains($"{input.Length - 6} 字节未接纳，已在原始报文里", vm.UnacceptedNotice);
        Assert.Equal(0, fixture.Engine.ParseErrors);
        Assert.Equal(input, File.ReadAllText(Path.Combine(vm.RawOpenLocation, "rx-0001.bin")));
        Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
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
            await WaitForAsync(() => fixture.Main.HasStorageError && vm.UnacceptedNotice?.Contains("已在原始报文里") == true, 10);
            Assert.Contains("6 字节", vm.UnacceptedNotice);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER refuse;";
            command.ExecuteNonQuery();
        }
        await fixture.Main.SessionListVM.RetryStorageCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();
        Assert.Contains("6 字节未接纳，已在原始报文里", vm.UnacceptedNotice);
        Assert.Equal("1,2,3\n4,5,6\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(vm.RawOpenLocation, "rx-0001.bin")));
        Assert.Equal(1, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
    });

    [Fact]
    public void MixedCoverageDoesNotClaimThatUnconfirmedBytesWereSaved()
    {
        var text = ConnectionViewModel.DescribeUnaccepted(12, 30, new RawProgress("raw", 28, 22));
        Assert.Contains("4 字节已在原始报文里", text);
        Assert.Contains("2 字节没有写入，已丢失", text);
        Assert.Contains("6 字节已写入，未确认刷盘", text);
    }
}
