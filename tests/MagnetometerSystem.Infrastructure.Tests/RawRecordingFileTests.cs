using System.Diagnostics;
using System.Text.Json;
using MagnetometerSystem.Core.Acquisition;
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
    public async Task InterruptedWriteLeavesTheLastCheckpointAndAnIncompleteManifest()
    {
        const string key = "MAGNETOMETER_TEST_RAW_CHILD";
        if (Guid.TryParse(Environment.GetEnvironmentVariable(key), out var token))
        {
            var root = Scratch.PathFor(token);
            var file = Scratch.Open(root).Create();
            await file.PrepareAsync(Session());
            await file.AppendAsync(new(1, 1, DateTime.UtcNow, "abc"u8.ToArray()));
            await file.CheckpointAsync();
            file.BeforeIo = stage =>
            {
                if (stage != "index") return;
                File.WriteAllText(Path.Combine(root, "pid.tmp"), Environment.ProcessId.ToString());
                File.Move(Path.Combine(root, "pid.tmp"), Path.Combine(root, "ready"));
                Thread.Sleep(TimeSpan.FromSeconds(60));
            };
            await file.AppendAsync(new(2, 1, DateTime.UtcNow, "xyz"u8.ToArray()));
            throw new InvalidOperationException("父进程未按期终止测试写入器");
        }

        using var directory = new Scratch();
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            ArgumentList = { "vstest", typeof(RawRecordingFileTests).Assembly.Location,
                "--Tests:" + nameof(InterruptedWriteLeavesTheLastCheckpointAndAnIncompleteManifest) }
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
        Assert.Equal("abcxyz"u8.ToArray(), File.ReadAllBytes(Path.Combine(folder, "rx-0001.bin")));
        var index = File.ReadAllBytes(Path.Combine(folder, "blocks.idx"));
        var last = BlockRow.Read(index[^BlockRow.Size..]);
        Assert.Equal(BlockKind.Checkpoint, last.Kind);
        Assert.Equal(1, last.Sequence);
        Assert.Equal(3, last.Offset);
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
