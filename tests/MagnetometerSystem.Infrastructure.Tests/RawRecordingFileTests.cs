using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Tests;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.Infrastructure.Tests;

[Collection(ExclusiveTests.Name)]
public class RawRecordingFileTests
{
    private static RawSession Session() => new(Guid.NewGuid().ToString(), "测试", DateTime.UtcNow, "{}", 100);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovingTheDatabaseTreeKeepsLocalAndExternalAttachments(bool external)
    {
        using var tree = new Scratch();
        using var outside = new Scratch();
        using var moved = new Scratch();
        var session = Session();
        if (external) Directory.CreateDirectory(outside.Root);
        var file = tree.Catalog.Create(external ? outside.Root : null);
        await file.PrepareAsync(session);
        await file.AppendAsync(new(1, 1, session.StartedUtc, [0x00, 0xFF]));
        file.EndWriting();
        await file.CloseAsync(new(2, 0, 0, 0, "测试", null));
        Directory.Move(tree.Root, moved.Root);
        var item = moved.Catalog.Lookup(session.Id);
        Assert.Equal("完整", item.State);
        Assert.StartsWith(external ? outside.Root : moved.Root, item.Directory);
        Assert.Equal(new byte[] { 0x00, 0xFF }, File.ReadAllBytes(Path.Combine(item.Directory!, "rx-0001.bin")));
        var registered = JsonSerializer.Deserialize<RawAttachment>(File.ReadAllBytes(
            Path.Combine(moved.Catalog.CatalogDirectory, session.Id + ".json")))!;
        Assert.Equal(external, Path.IsPathFullyQualified(registered.Directory!));
    }

    [Fact]
    public async Task PreflightRefusesAnExistingDirectoryWithoutCreatePermission()
    {
        using var directory = new Scratch();
        var root = Directory.CreateDirectory(directory.Root);
        if (OperatingSystem.IsWindows())
        {
            // 只禁止在本次新建的空目录里创建文件，不影响读取、删除和父目录权限。
            using var user = WindowsIdentity.GetCurrent();
            var restricted = root.GetAccessControl();
            var deny = new FileSystemAccessRule(user.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
            restricted.AddAccessRule(deny);
            root.SetAccessControl(restricted);
            try { await Assert.ThrowsAsync<UnauthorizedAccessException>(() => directory.Catalog.CheckAsync(root.FullName)); }
            finally
            {
                // SetAccessControl 只持久化发生过修改的部分，传回未修改的旧快照不会撤销拒绝规则。
                restricted.RemoveAccessRuleSpecific(deny);
                root.SetAccessControl(restricted);
            }
        }
        else
        {
            var original = File.GetUnixFileMode(root.FullName);
            File.SetUnixFileMode(root.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { await Assert.ThrowsAsync<UnauthorizedAccessException>(() => directory.Catalog.CheckAsync(root.FullName)); }
            finally { File.SetUnixFileMode(root.FullName, original); }
        }
        Assert.Empty(root.GetFileSystemInfos());
        await directory.Catalog.CheckAsync(root.FullName);
    }

    [Fact]
    public async Task PreflightCannotCreateMissingCustomDirectories()
    {
        using var directory = new Scratch();
        Directory.CreateDirectory(directory.Root);
        string missing = Path.Combine(directory.Root, "missing");
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            directory.Catalog.CheckAsync(Path.Combine(missing, "nested")));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void AFailedLookupLogsTheSessionButNotItsPath()
    {
        using var directory = new Scratch();
        var session = Session();
        var catalog = directory.Catalog;
        var missing = Path.Combine(directory.Root, "unavailable");
        catalog.Register(new(session.Id, missing, "未完成"));
        using var output = new StringWriter();
        using var listener = new TextWriterTraceListener(TextWriter.Synchronized(output));
        Trace.Listeners.Add(listener);
        try { Assert.Equal("路径或清单失效", catalog.Lookup(session.Id).State); }
        finally { Trace.Listeners.Remove(listener); }
        Assert.Contains(session.Id, output.ToString());
        Assert.DoesNotContain(missing, output.ToString());
    }

    [Fact]
    public async Task FailedPreparationDoesNotLeaveAnEmptySessionDirectory()
    {
        using var directory = new Scratch();
        Directory.CreateDirectory(directory.Root);
        File.WriteAllText(directory.Catalog.CatalogDirectory, "existing");
        var file = directory.Catalog.Create();
        await Assert.ThrowsAsync<RawRecordingException>(() => file.PrepareAsync(Session()));
        Assert.False(Directory.Exists(file.Location));
    }

    [Fact]
    public async Task TransientManifestLockIsRetriedWithoutLeavingATemporaryFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new Scratch();
        var session = Session();
        var file = directory.Catalog.Create();
        await file.PrepareAsync(session);
        await file.AppendAsync(new(1, 1, DateTime.UtcNow, [0x42]));
        file.EndWriting();
        string manifest = Path.Combine(file.Location, "manifest.json");
        using var held = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
        var closing = file.CloseAsync(new(1, 0, 0, 0, "正常停止", null));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!closing.IsCompleted && !Directory.EnumerateFiles(file.Location, "manifest.json.*.tmp").Any())
            await Task.Delay(5, deadline.Token);
        await Task.Delay(30);
        held.Dispose();
        await closing;
        Assert.True(file.Progress.Complete);
        Assert.Equal("完整", directory.Catalog.Lookup(session.Id).State);
        Assert.Empty(Directory.GetFiles(file.Location, "*.tmp"));
    }

    [Fact]
    public async Task TimedOutCheckpointCannotChangeTheClosedSessionWhenItFinallyReturns()
    {
        using var directory = new Scratch();
        var file = directory.Catalog.Create();
        await file.PrepareAsync(Session());
        await file.AppendAsync(new(1, 1, DateTime.UtcNow, [0x42]));
        using var release = new ManualResetEventSlim();
        file.BeforeIo = stage =>
        {
            if (stage == "flush") release.Wait(TimeSpan.FromSeconds(15));
        };
        file.IoTimeout = TimeSpan.FromSeconds(1);
        RawProgress stopped;
        try
        {
            var error = await Assert.ThrowsAsync<RawRecordingException>(() => file.CheckpointAsync().AsTask());
            Assert.True(error.DuringFlush);
            Assert.IsType<TimeoutException>(error.InnerException);
            file.EndWriting();
            await file.CloseAsync(new(1, 0, 0, 0, error.Message, null));
            stopped = file.Progress;
            Assert.False(stopped.Complete);
            Assert.Equal(0, stopped.Flushed);
            Assert.Equal(0, stopped.FlushedSequence);

            var next = directory.Catalog.Create();
            await next.PrepareAsync(Session());
            await next.AppendAsync(new(1, 1, DateTime.UtcNow, [0x43, 0x44]));
            next.EndWriting();
            await next.CloseAsync(new(2, 0, 0, 0, "正常停止", null));
            Assert.True(next.Progress.Complete);
            Assert.Equal(2, next.Progress.Flushed);
            Assert.NotEqual(file.Location, next.Location);
        }
        finally
        {
            release.Set();
            await file.Released.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(stopped, file.Progress);
    }

    [Fact]
    public async Task ASecondFlushConfirmsWrittenBytesWithoutHidingTheFirstError()
    {
        using var directory = new Scratch();
        var session = Session();
        var file = directory.Catalog.Create();
        await file.PrepareAsync(session);
        await file.AppendAsync(new(1, 1, DateTime.UtcNow, [0x42]));
        int flushes = 0;
        file.BeforeIo = step =>
        {
            if (step == "flush" && ++flushes == 1) throw new IOException("首次刷盘失败");
        };
        var failure = await Assert.ThrowsAsync<RawRecordingException>(() => file.CheckpointAsync().AsTask());
        file.EndWriting();
        await file.CloseAsync(new(1, 0, 0, 0, failure.Message, null));
        Assert.Equal(2, flushes);
        Assert.Equal(1, file.Progress.Flushed);
        var manifest = JsonSerializer.Deserialize<RawManifest>(File.ReadAllBytes(Path.Combine(file.Location, "manifest.json")))!;
        Assert.Equal("不完整", manifest.State);
        Assert.Contains("首次刷盘失败", manifest.End!.Reason);
    }

    [Fact]
    public async Task RetryingAnIndexCannotOverwriteAnotherSessionsManifest()
    {
        using var directory = new Scratch();
        var file = directory.Catalog.Create();
        var session = Session();
        await file.PrepareAsync(session);
        file.EndWriting();
        file.BeforeIo = step => { if (step == "frames") throw new IOException("帧索引占用"); };
        Assert.Throws<RawRecordingException>(() => file.IndexFrame(new(RawFrameKind.Accepted, 1, 0, 6, 1, "")));
        await file.CloseAsync(new(0, 0, 0, 0, "帧索引占用", null));
        Assert.True(file.Progress.FrameIndexPending);
        Directory.Move(file.Location, file.Location + "-moved");
        Directory.CreateDirectory(file.Location);
        string path = Path.Combine(file.Location, "manifest.json");
        File.WriteAllText(path, "unrelated");
        file.BeforeIo = null;
        await file.RetryCloseAsync(1);
        Assert.Equal("unrelated", File.ReadAllText(path));
        Assert.True(file.Progress.FrameIndexPending);
    }

    [Fact]
    public async Task AFrameIndexWriteCannotGrowTheRetryBufferWithoutLimit()
    {
        using var directory = new Scratch();
        var file = directory.Catalog.Create();
        await file.PrepareAsync(Session());
        file.EndWriting();
        try
        {
            Assert.Throws<RawRecordingException>(() =>
                file.IndexFrame(new(RawFrameKind.Rejected, 1, 0, 1, 0, new string('x', 128 * 1024))));
        }
        finally { await file.CloseAsync(new(0, 0, 0, 0, "索引过长", null)); }
    }

    [Fact]
    public async Task OccupiedSegmentIsNeverOverwritten()
    {
        using var directory = new Scratch();
        var catalog = directory.Catalog;
        var file = catalog.Create();
        var session = Session();
        await file.PrepareAsync(session);
        try
        {
            var path = Path.Combine(file.Location, "rx-0001.bin");
            using (var held = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                held.Write("existing"u8);
                await Assert.ThrowsAsync<RawRecordingException>(() =>
                    file.AppendAsync(new(1, 1, DateTime.UtcNow, [0x42])).AsTask());
            }
            Assert.Equal("existing"u8.ToArray(), File.ReadAllBytes(path));
            Assert.Equal(0, file.Progress.Written);
        }
        finally
        {
            file.EndWriting();
            await file.CloseAsync(new(1, 0, 0, 0, "独占冲突", null));
        }
        Assert.NotEqual("完整", catalog.Lookup(session.Id).State);
        await Assert.ThrowsAsync<RawRecordingException>(() => catalog.Create().PrepareAsync(session));
    }

    [Fact]
    public async Task MultipleBlocksKeepTheirBoundariesAndChecksums()
    {
        using var directory = new Scratch();
        var session = Session();
        var file = directory.Catalog.Create();
        await file.PrepareAsync(session);
        var batch = Enumerable.Range(1, 256).Select(n =>
            new ReceivedBlock(n, 1, session.StartedUtc.AddTicks(n), Enumerable.Repeat((byte)n, 1024).ToArray(), n)).ToArray();
        try
        {
            await file.AppendBatchAsync(batch);
            Assert.Equal(262144, file.Progress.Written);
            Assert.Equal(0, file.Progress.Flushed);
            await file.CheckpointAsync();
            Assert.Equal(262144, file.Progress.Flushed);
            file.EndWriting();
            int i = 0;
            await foreach (var read in file.ReadPublishedAsync())
            {
                var expected = batch[i++];
                Assert.Equal(expected.Sequence, read.Sequence);
                Assert.Equal(expected.ReceivedAtUtc, read.ReceivedAtUtc);
                Assert.Equal(expected.ElapsedTicks, read.ElapsedTicks);
                Assert.Equal(expected.Data.ToArray(), read.Data.ToArray());
            }
            Assert.Equal(batch.Length, i);
        }
        finally { await file.CloseAsync(new(262144, 0, 0, 0, "正常停止", null)); }
        var index = File.ReadAllBytes(Path.Combine(file.Location, "blocks.idx"));
        Assert.Equal("完整", directory.Catalog.Lookup(session.Id).State);
        File.WriteAllBytes(Path.Combine(file.Location, "blocks.idx"), index[..^1]);
        Assert.Equal("不完整", directory.Catalog.Lookup(session.Id).State);
        var row = index[^BlockRow.Size..];
        Assert.Equal(BlockKind.Stop, BlockRow.Read(row).Kind);
        Assert.Throws<InvalidDataException>(() => BlockRow.Read(row[..^1]));
        row[12] ^= 1;
        Assert.Throws<InvalidDataException>(() => BlockRow.Read(row));
    }

    // 用独立测试宿主运行真正的写入器。父进程只终止自己创建的子树，文件不经 Dispose 收尾。
    [Fact]
    public Task InterruptedWriteLeavesTheLastCheckpointAndAnIncompleteManifest() =>
        InterruptAsync(nameof(InterruptedWriteLeavesTheLastCheckpointAndAnIncompleteManifest), "abc"u8.ToArray(), "xyz"u8.ToArray());

    [Fact]
    public Task InterruptedWriteCanOnlyExportTheIndexedLine() =>
        InterruptAsync(nameof(InterruptedWriteCanOnlyExportTheIndexedLine), "1,2,3\n"u8.ToArray(), "4,5,6\n"u8.ToArray());

    private static async Task InterruptAsync(string test, byte[] prefix, byte[] tail)
    {
        const string key = "MAGNETOMETER_TEST_RAW_CHILD";
        if (Guid.TryParse(Environment.GetEnvironmentVariable(key), out var token))
        {
            var root = Scratch.PathFor(token);
            var file = Scratch.Open(root).Create();
            await file.PrepareAsync(Session() with { ProtocolJson = ProtocolConfig.CreateDefaultAsciiTriaxial().ToJson() });
            await file.AppendAsync(new(1, 1, DateTime.UtcNow, prefix));
            await file.CheckpointAsync();
            file.BeforeIo = stage =>
            {
                if (stage != "index") return;
                File.WriteAllText(Path.Combine(root, "pid.tmp"), Environment.ProcessId.ToString());
                File.Move(Path.Combine(root, "pid.tmp"), Path.Combine(root, "ready"));
                Thread.Sleep(TimeSpan.FromSeconds(60));
            };
            await file.AppendAsync(new(2, 1, DateTime.UtcNow, tail));
            throw new InvalidOperationException("父进程未按期终止测试写入器");
        }

        using var directory = new Scratch();
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            ArgumentList = { "vstest", typeof(RawRecordingFileTests).Assembly.Location,
                "--Tests:" + test }
        };
        start.Environment[key] = directory.Token.ToString();
        using var child = Process.Start(start)!;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (!File.Exists(Path.Combine(directory.Root, "ready")))
            {
                Assert.False(child.HasExited, "写入器未进入第二块的索引写入阶段");
                await Task.Delay(50, deadline.Token);
            }
            // dotnet vstest 是启动器，写文件的是它的子进程 testhost。
            // 等启动器退出不足以证明后者的文件句柄已释放。先取得写入进程句柄，再终止自己的测试树。
            int id = int.Parse(File.ReadAllText(Path.Combine(directory.Root, "ready")));
            using var writer = Process.GetProcessById(id);
            var exit = writer.WaitForExitAsync(deadline.Token);
            child.Kill(entireProcessTree: true);
            await exit;
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        var folder = Assert.Single(Directory.GetDirectories(directory.Catalog.DefaultDirectory));
        var manifest = JsonSerializer.Deserialize<RawManifest>(File.ReadAllBytes(Path.Combine(folder, "manifest.json")))!;
        Assert.Equal("未完成", manifest.State);
        Assert.Null(manifest.End);
        Assert.Equal(prefix.Concat(tail), File.ReadAllBytes(Path.Combine(folder, "rx-0001.bin")));
        var index = File.ReadAllBytes(Path.Combine(folder, "blocks.idx"));
        var last = BlockRow.Read(index[^BlockRow.Size..]);
        Assert.Equal(BlockKind.Checkpoint, last.Kind);
        Assert.Equal(1, last.Sequence);
        Assert.Equal(prefix.Length, last.Offset);

        var snapshot = RecordingAcceptance.Snapshot(folder);
        var candidate = Assert.Single(RawDirectoryScanner.Discover([directory.Catalog.DefaultDirectory], [], null));
        Assert.Equal("未正常结束", candidate.State);
        var reader = new RawRecordingReader(folder);
        var replay = OfflineRestoreEngine.Restore(reader, reader.ReadProtocol()!);
        Assert.False(replay.Report.Complete);
        Assert.Equal(prefix.Length, replay.Report.VerifiedBytes);
        Assert.Equal(tail.Length, replay.Report.UnindexedBytes);
        Assert.Equal(0, replay.Report.UncertainBytes);
        var view = reader.ReadBytes(1, prefix.Length, tail.Length);
        Assert.Equal(Convert.ToHexString(tail), view.Hex.Replace(" ", ""));
        OfflineCsvExporter.SaveReport(reader, replay.Report, Path.Combine(directory.Root, "report.json"));
        if (prefix[^1] == '\n')
        {
            Assert.Equal(@"4,5,6\n", view.Text);
            Assert.Equal([1d, 2, 3], Assert.Single(replay.Rows).Values);
            string csv = Path.Combine(directory.Root, "restored.csv");
            OfflineCsvExporter.Save(reader, replay, csv);
            Assert.EndsWith(",1,2,3", Assert.Single(File.ReadLines(csv).Skip(1)));
        }
        else Assert.Empty(replay.Rows);
        RecordingAcceptance.Unchanged(folder, snapshot);
    }

    private sealed class Scratch : IDisposable
    {
        public Guid Token { get; } = Guid.NewGuid();
        public static string PathFor(Guid token) => Path.Combine(Path.GetTempPath(), $"raw-tests-{token:N}");
        public string Root => PathFor(Token);
        public static RawRecordingCatalog Open(string root) => new(new DatabaseInitializer(Path.Combine(root, "test.db")));
        public RawRecordingCatalog Catalog => Open(Root);
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
