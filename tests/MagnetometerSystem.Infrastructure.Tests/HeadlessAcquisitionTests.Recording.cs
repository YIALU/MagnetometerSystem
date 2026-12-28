using System.Diagnostics;
using System.IO.Hashing;
using System.Net;
using System.Text.Json;
using Dapper;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Recording;
using Xunit.Abstractions;

namespace MagnetometerSystem.Infrastructure.Tests;

[Collection(ExclusiveTests.Name)]
public sealed partial class HeadlessAcquisitionTests(ITestOutputHelper output)
{
    private RawRecordingCatalog Catalog => new(_database);

    private static List<BlockRow> Blocks(string directory, string id)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, "blocks.idx"));
        Assert.Equal(RawIndex.Header("MSB1", Guid.Parse(id)), bytes[..RawIndex.HeaderSize]);
        var rows = new List<BlockRow>();
        long sequence = 0, elapsed = 0;
        for (int at = RawIndex.HeaderSize; at < bytes.Length; at += BlockRow.Size)
        {
            var row = BlockRow.Read(bytes.AsSpan(at, BlockRow.Size));
            rows.Add(row);
            if (row.Kind != BlockKind.Data) continue;
            Assert.Equal(++sequence, row.Sequence);
            Assert.True(elapsed <= row.ElapsedTicks);
            elapsed = row.ElapsedTicks;
            var rx = File.ReadAllBytes(Path.Combine(directory, $"rx-{row.Segment:D4}.bin"));
            Assert.Equal(Crc32.HashToUInt32(rx.AsSpan((int)row.Offset, row.Count)), row.Checksum);
        }
        Assert.Equal(BlockKind.Stop, rows[^1].Kind);
        return rows;
    }

    private static List<RawFrame> Frames(string directory, string id)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, "frames.idx"));
        Assert.Equal(RawIndex.Header("MSF1", Guid.Parse(id)), bytes[..RawIndex.HeaderSize]);
        var result = new List<RawFrame>();
        for (int at = RawIndex.HeaderSize; at < bytes.Length;)
        {
            int size = BitConverter.ToInt32(bytes, at + 4);
            Assert.True(size >= 40 && RawIndex.Verified(bytes.AsSpan(at, size)));
            result.Add(new((RawFrameKind)BitConverter.ToInt32(bytes, at), BitConverter.ToInt64(bytes, at + 8),
                BitConverter.ToInt64(bytes, at + 16), BitConverter.ToInt32(bytes, at + 32),
                BitConverter.ToInt64(bytes, at + 24), System.Text.Encoding.UTF8.GetString(bytes, at + 36, size - 40)));
            at += size;
        }
        return result;
    }

    [Theory]
    [InlineData(1, 0, 100)]
    [InlineData(0.1, 0, 10)]
    [InlineData(0.1, -2, 8)]
    public async Task RxIsIdenticalWithDifferentFrozenScales(double scale, double offset, double x)
    {
        var file = Catalog.Create();
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        protocol.FieldMappings[0].Scale = scale;
        protocol.FieldMappings[0].Offset = offset;
        var bytes = "00100.00,2,3\r\n"u8.ToArray();
        using var peer = await StartAsync(bytes, protocol, file);
        protocol.FieldMappings[0].Scale = -1;
        await WaitUntilAsync(() => Engine.SaveState.Accepted == 1);
        Assert.Equal(bytes.Length, file.Progress.Written);
        await WaitUntilAsync(() => file.Progress.Flushed == bytes.Length);
        await Engine.StopAsync().WaitAsync(Limit);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, [[x, 2, 3]]);
        Assert.True(file.Progress.Complete);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin")));
        var snapshot = ProtocolConfig.FromJson(File.ReadAllText(Path.Combine(file.Location, "protocol.json")));
        Assert.Equal(scale, snapshot!.FieldMappings[0].Scale);
        Assert.Equal(14, Assert.Single(Frames(file.Location, session.Id)).Length);
        Assert.Equal(14, Blocks(file.Location, session.Id).Sum(b => b.Count));
        Assert.Matches(@"^\d{8}-\d{6}_" + session.Id, Path.GetFileName(file.Location));
        var path = Path.Combine(Catalog.CatalogDirectory, session.Id + ".json");
        var item = JsonSerializer.Deserialize<RawAttachment>(File.ReadAllText(path))!;
        Assert.False(Path.IsPathRooted(item.Directory));
        Assert.Equal(file.Location, Catalog.Lookup(session.Id).Directory);
        await _storage.DeleteSessionAsync(session.Id);
        Assert.Equal("完整", Catalog.Lookup(session.Id).State);
        var moved = file.Location + "-moved";
        Directory.Move(file.Location, moved);
        Assert.Equal("路径或清单失效", Catalog.Lookup(session.Id).State);
        Assert.Throws<InvalidDataException>(() => Catalog.Relink(Guid.NewGuid().ToString(), moved));
        Assert.Equal(moved, Catalog.Relink(session.Id, moved).Directory);
    }

    [Fact]
    public async Task CrProtocolPartialIndexStartsAfterThePairedLf()
    {
        var file = Catalog.Create();
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        protocol.AsciiLineEnding = "\r";
        using var peer = await StartAsync("1,2,3\r\n7,8"u8.ToArray(), protocol, file);
        await Engine.StopAsync().WaitAsync(Limit);

        var session = Assert.Single(await _storage.GetSessionsAsync());
        var partial = Assert.Single(Frames(file.Location, session.Id), f => f.Kind == RawFrameKind.Partial);
        var bytes = File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin"));
        Assert.Equal("7,8"u8.ToArray(), bytes.AsSpan((int)partial.Offset, partial.Length).ToArray());
    }

    [Fact]
    public async Task SlowParserDoesNotBlockFileOrJoinFramesAcrossTcpReconnect()
    {
        var file = Catalog.Create();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bus.ReadingReceived += _ => { entered.TrySetResult(); release.Wait(Limit + Limit); };
        var first = "1,2,3\n4,5,"u8.ToArray();
        var second = "6\n#test\n7,8,9\n10,"u8.ToArray();
        var start = _time.UtcNow;
        try
        {
            using (var peer = await StartAsync(first, recorder: file, reconnect: true))
                await entered.Task.WaitAsync(Limit);
            using var again = await _listener.AcceptTcpClientAsync().WaitAsync(Limit);
            _time.Advance(TimeSpan.FromSeconds(2));
            _time.Jump(TimeSpan.FromHours(-8));
            await again.GetStream().WriteAsync(second);
            await WaitUntilAsync(() => file.Progress.Flushed == first.Length + second.Length);
            Assert.Single(_accepted);
            Assert.Equal(first, File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin")));
            // 第二段仍在写入，读取者也要允许现有写句柄继续使用。
            using var live = new FileStream(Path.Combine(file.Location, "rx-0002.bin"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var captured = new byte[second.Length];
            await live.ReadExactlyAsync(captured);
            Assert.Equal(second.Length, live.Length);
            Assert.Equal(second, captured);
        }
        finally { release.Set(); }
        await Engine.StopAsync().WaitAsync(Limit);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, [[1, 2, 3], [7, 8, 9]]);
        var rows = Blocks(file.Location, session.Id);
        Assert.Equal(2, rows.Count(r => r.Kind == BlockKind.Begin));
        Assert.Equal(2, rows.Count(r => r.Kind == BlockKind.End));
        Assert.Equal(TimeSpan.FromHours(-8).Ticks, Assert.Single(rows, r => r.Kind == BlockKind.ClockJump).ElapsedTicks);
        Assert.Equal(start.AddSeconds(2).Ticks, rows.Last(r => r.Kind == BlockKind.Data).UtcTicks);
        Assert.Equal(new[] { RawFrameKind.Accepted, RawFrameKind.Partial, RawFrameKind.Rejected, RawFrameKind.Skipped,
            RawFrameKind.Accepted, RawFrameKind.Partial }, Frames(file.Location, session.Id).Select(f => f.Kind));
        var last = Frames(file.Location, session.Id)[4];
        Assert.Equal(new RawFrame(RawFrameKind.Accepted, 2, 8, 6, 2, ""), last);
        var source = new RawRecordingReader(file.Location);
        var replay = OfflineRestoreEngine.Restore(source, source.ReadProtocol()!);
        Assert.True(replay.Report.Complete);
        Assert.Equal(2, replay.Partial);
        Assert.Equal(1, replay.Rejected);
        Assert.Equal(_accepted.Select(r => r.TimestampUtc), replay.Rows.Select(r => r.TimestampUtc));
        Assert.Equal(_accepted.Select(r => r.ChannelValues).ToArray(), replay.Rows.Select(r => r.Values).ToArray());
        Assert.Equal(TimeSpan.FromHours(-8).Ticks, Assert.Single(replay.Report.ClockJumps).AdjustmentTicks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FrameOffsetsPointToTheProtocolBytesEvenAfterResynchronization(bool ctmbs)
    {
        var file = Catalog.Create();
        var protocol = ctmbs ? ProtocolConfig.CreateCtmbs3X2000() : ProtocolConfig.CreateDefaultBinaryTriaxialSegments();
        var prefix = ctmbs ? "$ack\n$bad\n"u8.ToArray() :
            Convert.FromHexString("0001AA550C000080400000A0400000C040AC0D");
        var valid = ctmbs ? "$72\n72 120000 SC01 X122PWZK0000 07 4 3125 3124 3123 3129 1.23 2.34 3.45 4.56\nack\n"u8.ToArray() :
            Convert.FromHexString("AA550C0000C8420000004000004040390D");
        byte[] data = [.. prefix, .. valid, .. valid];
        using var peer = await StartAsync(data[..(prefix.Length + 3)], protocol, file);
        await peer.GetStream().WriteAsync(data.AsMemory(prefix.Length + 3));
        await WaitForBytesAsync(data.Length);
        await Engine.StopAsync().WaitAsync(Limit);
        Assert.Null(Engine.ReceiveFault);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        var frames = Frames(file.Location, session.Id);
        Assert.Contains(frames, f => f.Kind == RawFrameKind.Rejected && f.Offset == (ctmbs ? 5 : 2));
        var good = frames.Where(f => f.Kind == RawFrameKind.Accepted).ToArray();
        Assert.Equal(2, good.Length);
        Assert.Equal(2, session.TotalReadings);
        for (int n = 0; n < good.Length; n++)
        {
            Assert.Equal(n + 1, good[n].Ordinal);
            Assert.Equal(prefix.Length + n * valid.Length, good[n].Offset);
            Assert.Equal(valid, data.AsSpan((int)good[n].Offset, good[n].Length).ToArray());
        }
    }

    [Fact]
    public async Task NoValidReadingsStillPreservesRxAndDoesNotCopyTx()
    {
        var file = Catalog.Create();
        var bytes = "$ack\n$err\n1,,3\r\nnoise\n4,5"u8.ToArray();
        using var peer = await StartAsync(bytes, recorder: file);
        await _bus.CurrentConnection!.SendAsync("command"u8.ToArray());
        var tx = new byte[7];
        await peer.GetStream().ReadExactlyAsync(tx).AsTask().WaitAsync(Limit);
        Assert.Equal("command"u8.ToArray(), tx);
        await Engine.StopAsync().WaitAsync(Limit);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, []);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin")));
        var frames = Frames(file.Location, session.Id);
        Assert.Equal(RawFrameKind.Partial, frames[^1].Kind);
        Assert.Equal(bytes.Length, frames.Sum(f => f.Length));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8192)]
    public async Task SingleBytesRandomSplitsAndStickyFramesPreserveBinaryNoise(int maxChunk)
    {
        var file = Catalog.Create();
        var random = new Random(60);
        var valid = Convert.FromHexString("AA550C0000C8420000004000004040390D");
        var invalid = Convert.FromHexString("AA550C000080400000A0400000C040AC0D");
        byte[] bytes = [0x00, 0xFF, .. valid, .. invalid, .. valid, 0xAA, 0x55];
        int sent = Math.Min(maxChunk, bytes.Length);
        using var peer = await StartAsync(bytes[..sent], ProtocolConfig.CreateDefaultBinaryTriaxialSegments(), file);
        while (sent < bytes.Length)
        {
            int length = Math.Min(bytes.Length - sent, random.Next(1, maxChunk + 1));
            await peer.GetStream().WriteAsync(bytes.AsMemory(sent, length));
            sent += length;
            await WaitForBytesAsync(sent);
        }
        await Engine.StopAsync().WaitAsync(Limit);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, [[100, 2, 3], [100, 2, 3]]);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin")));
        var rows = Blocks(file.Location, session.Id);
        if (maxChunk == 1) Assert.Equal(bytes.Length, rows.Count(b => b.Kind == BlockKind.Data));
        var frames = Frames(file.Location, session.Id);
        Assert.Equal(RawFrameKind.Partial, frames[^1].Kind);
        Assert.Equal(2, frames[^1].Length);
    }

    [Fact]
    public async Task ShortWriteCannotReachMeasurementParser()
    {
        var file = Catalog.Create();
        file.WriteRx = (stream, data) => stream.Write(data.Span[..^1]);
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: file);
        await WaitUntilAsync(() => !Engine.IsActive);
        Assert.Equal(AcquisitionFaultSource.Recording, Engine.ReceiveFault?.Source);
        Assert.Contains("长度不足", Engine.ReceiveFault!.Reason);
        Assert.Equal(5, file.Progress.Written);
        Assert.Equal(5, file.Progress.Flushed);
        Assert.Empty(_accepted);
        Assert.Equal(0, Engine.SaveState.Saved);
        Assert.False(file.Progress.Complete);
    }

    [Fact]
    public async Task BlockIndexCompletesBeforeParsingEvenWhenTheFirstAppendIsSlow()
    {
        var file = Catalog.Create();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        file.BeforeIo = step =>
        {
            if (step != "index") return;
            entered.TrySetResult();
            release.Wait(Limit);
        };
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: file);
        try
        {
            await entered.Task.WaitAsync(Limit);
            Assert.Equal(0, file.Progress.Written);
            Assert.Empty(_accepted);
            Assert.True(File.Exists(Path.Combine(file.Location, "rx-0001.bin")));
            await peer.GetStream().WriteAsync("4,5,6\n"u8.ToArray());
            await WaitForBytesAsync(12);
            Assert.Empty(_accepted);
        }
        finally { release.Set(); }
        await Engine.StopAsync().WaitAsync(Limit);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), [[1, 2, 3], [4, 5, 6]]);
    }

    [Theory]
    [InlineData("rx")]
    [InlineData("index")]
    [InlineData("flush")]
    [InlineData("frames")]
    public async Task IoFailureStopsAndProtectsAcceptedPrefix(string operation)
    {
        var file = Catalog.Create();
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: file);
        await WaitUntilAsync(() => Engine.SaveState.Accepted == 1 && file.Progress.Flushed == 6);
        file.BeforeIo = step =>
        {
            if (step == operation) throw operation == "rx"
                ? new UnauthorizedAccessException("权限被拒绝") : new IOException("空间已用尽");
        };
        await peer.GetStream().WriteAsync("4,5,6\n"u8.ToArray());
        if (operation == "frames")
        {
            await WaitForBytesAsync(12);
            await Engine.StopAsync().WaitAsync(Limit);
        }
        await WaitUntilAsync(() => !Engine.IsActive);
        Assert.Equal(AcquisitionFaultSource.Recording, Engine.ReceiveFault?.Source);
        Assert.Equal(file.Location, Engine.ReceiveFault?.Location);
        if (operation == "flush")
        {
            Assert.Equal(6, Engine.ReceiveFault!.ByteOffset);
            Assert.Equal(file.Progress.FlushedSequence + 1, Engine.ReceiveFault.BlockSequence);
            Assert.Contains("刷盘失败", Engine.ReceiveFault.Reason);
        }
        Assert.Equal(operation is "rx" or "index" ? 1 : 2, Engine.SaveState.Accepted);
        Assert.Equal(Engine.SaveState.Accepted, Engine.SaveState.Saved);
        Assert.False(file.Progress.Complete);
        Assert.Equal(operation is "frames" or "index" ? 12 : 6, file.Progress.Flushed);
        Assert.NotEqual("完整", Catalog.Lookup(Assert.Single(await _storage.GetSessionsAsync()).Id).State);
    }

    [Fact]
    public async Task StuckDriveIsIsolatedAndLateReturnCannotPublishBytes()
    {
        var file = Catalog.Create();
        using var release = new ManualResetEventSlim();
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        file.BeforeIo = step =>
        {
            if (step != "rx") return;
            release.Wait(Limit + Limit);
            returned.TrySetResult();
        };
        file.IoTimeout = TimeSpan.FromSeconds(1);
        try
        {
            using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: file);
            await WaitUntilAsync(() => !Engine.IsActive);
            Assert.Contains("未完成", Engine.ReceiveFault!.Reason);
            Assert.Equal(0, Engine.SaveState.Accepted);
            var next = Catalog.Create();
            using var second = await StartAsync("4,5,6\n"u8.ToArray(), recorder: next);
            await WaitUntilAsync(() => Engine.SaveState.Accepted == 1);
            release.Set();
            await file.Released.WaitAsync(Limit);
            await second.GetStream().WriteAsync("7,8,9\n"u8.ToArray());
            await WaitForBytesAsync(12);
            await Engine.StopAsync().WaitAsync(Limit);
            Assert.Null(Engine.ReceiveFault);
            Assert.Equal(2, Engine.SaveState.Saved);
            Assert.Equal("4,5,6\n7,8,9\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(next.Location, "rx-0001.bin")));
        }
        finally { release.Set(); }
        await returned.Task.WaitAsync(Limit);
        await file.Released.WaitAsync(Limit);
        Assert.False(file.Progress.Complete);
        Assert.Equal(0, file.Progress.Written);
    }

    [Fact]
    public async Task AStuckFrameIndexDoesNotHideFlushedRxOrPromiseARetry()
    {
        var file = Catalog.Create();
        using var release = new ManualResetEventSlim();
        file.BeforeIo = stage =>
        {
            if (stage == "frames") release.Wait(Limit + Limit);
        };
        file.IoTimeout = TimeSpan.FromSeconds(1);
        try
        {
            using var peer = await StartAsync("1,2,3\n4,5,6\n"u8.ToArray(), recorder: file);
            await WaitUntilAsync(() => !Engine.IsActive);
            Assert.True(file.Progress.FrameIndexFailed);
            Assert.Equal((long)RawIndex.HeaderSize, Engine.ReceiveFault?.FrameIndexOffset);
            Assert.False(file.Progress.FrameIndexPending);
            Assert.Equal(12, file.Progress.Flushed);
            Assert.Equal(6, Engine.UnacceptedBytes);
            Assert.Equal(1, Engine.SaveState.Saved);
        }
        finally
        {
            release.Set();
            await file.Released.WaitAsync(Limit);
        }
        Assert.False(file.Progress.Complete);
    }

    [Fact]
    public async Task LowSpaceAndUnavailableEstimatesCannotStopWrites()
    {
        long available = 0;
        var catalog = new RawRecordingCatalog(_database)
        {
            Inspect = _ => Interlocked.Read(ref available) is var free && free >= 0
                ? new(free, DriveType.Removable, "FAT32") : throw new IOException("暂时无法查询")
        };
        var file = catalog.Create();
        file.SpaceInterval = TimeSpan.Zero;
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: file);
        await WaitUntilAsync(() => Engine.SaveState.Accepted == 1);
        Assert.Contains("最后一批读数可能存不下", file.Progress.Warning);
        Interlocked.Exchange(ref available, -1);
        await WaitUntilAsync(() => file.Progress.FreeBytes == -1);
        Interlocked.Exchange(ref available, 2 * RawVolume.WarnBytes);
        await WaitUntilAsync(() => file.Progress.FreeBytes == 2 * RawVolume.WarnBytes);
        Assert.Null(file.Progress.Warning);
        await peer.GetStream().WriteAsync("4,5,6\n"u8.ToArray());
        await WaitForBytesAsync(12);
        await Engine.StopAsync().WaitAsync(Limit);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), [[1, 2, 3], [4, 5, 6]]);
        Assert.True(file.Progress.Complete);
    }

    [Fact]
    public void WarningsUseTheWholeAvailableSpaceAndStrictThresholds()
    {
        var volume = new RawVolume(1800_000_000, DriveType.Fixed, "FAT32");
        Assert.Null(volume.SpaceWarning(1_000_000));
        Assert.Contains("30 分钟", volume.SpaceWarning(1_000_001));
        Assert.Contains("4 GB", volume.MediaWarning(500, 1000));
        Assert.Contains("分钟", volume.MediaWarning(500, 1000));
        Assert.Null((volume with { Available = RawVolume.WarnBytes }).SpaceWarning(0));
        Assert.Equal(RawSpaceLevel.Low, (volume with { Available = RawVolume.CriticalBytes }).Level(0));
        Assert.Equal(RawSpaceLevel.Critical, (volume with { Available = RawVolume.CriticalBytes - 1 }).Level(0));
    }

    [Fact]
    public async Task DamagedRxNeverReachesTheParser()
    {
        var file = Catalog.Create();
        file.WriteRx = (stream, data) =>
        {
            var bytes = data.ToArray();
            bytes[0] ^= 1;
            stream.Write(bytes);
        };
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: file);
        await WaitUntilAsync(() => !Engine.IsActive);
        Assert.Contains("CRC32", Engine.ReceiveFault!.Reason);
        Assert.Empty(_accepted);
        Assert.Equal("不完整", Catalog.Lookup(Assert.Single(await _storage.GetSessionsAsync()).Id).State);
    }

    [Fact]
    public async Task ConnectionFailureWithoutBytesIsNotACompleteRecording()
    {
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _listener.Stop();
        var file = Catalog.Create();
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() => Engine.StartAsync(new ConnectionFactory(),
            new ConnectionConfig { Type = ConnectionType.Tcp, IpAddress = "127.0.0.1", Port = port, AutoReconnect = false },
            ProtocolConfig.CreateDefaultAsciiTriaxial(), 100, file));
        Assert.False(file.Progress.Complete);
        Assert.Equal("未收到数据", Catalog.Lookup(Assert.Single(await _storage.GetSessionsAsync()).Id).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiskQuotaOnRxFramesAndSqliteIsRetriedWithoutDuplicates(bool indexStillFull)
    {
        var file = Catalog.Create();
        file.FrameInterval = TimeSpan.MaxValue;
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: file);
        await WaitUntilAsync(() => Engine.SaveState.Saved == 1);
        using var db = SqliteConnections.Open(_database.ConnectionString);
        // 自增号达到上限时，SQLite 在实际事务中返回 SQLITE_FULL，不需要填满宿主磁盘。
        await db.ExecuteAsync("""
            CREATE TABLE quota(id INTEGER PRIMARY KEY AUTOINCREMENT);
            INSERT INTO quota VALUES(9223372036854775807);
            CREATE TRIGGER limit_tail BEFORE INSERT ON readings BEGIN INSERT INTO quota VALUES(NULL); END;
            """);
        var id = Engine.SaveState.SessionId!;
        var turn = _database.WriteTurns.Turn;
        await turn.WaitAsync();
        try
        {
            // 下一行先接纳并排队。以后的原文没有配额，帧索引只够写半行。
            await peer.GetStream().WriteAsync("4,5,6\n"u8.ToArray());
            await WaitUntilAsync(() => _storage.WriteStatus.PendingReadings == 1);
            file.WriteRx = (stream, data) => WriteWithinLimit(stream, data, 12);
            file.WriteFrames = (stream, data) => WriteWithinLimit(stream, data, RawIndex.HeaderSize + 60);
            await peer.GetStream().WriteAsync("7,8,9\n"u8.ToArray());
            await WaitUntilAsync(() => Engine.ReceiveFault != null);
        }
        finally { turn.Release(); }

        try
        {
            await WaitUntilAsync(() => Engine.StopError != null && file.Progress.FrameIndexPending);
            Assert.Equal(1, Engine.SaveState.Pending);
            Assert.Equal(13, Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(_storage.WriteStatus.WriteFailure).SqliteErrorCode);
            Assert.Equal(12, file.Progress.Flushed);
            Assert.Equal(12, Engine.ReceiveFault!.ByteOffset);
            Assert.Contains("rx-0001.bin", Engine.ReceiveFault.Reason);
            Assert.Equal("不完整", Catalog.Lookup(id).State);
            await Assert.ThrowsAnyAsync<Exception>(() => Engine.RetryAsync().WaitAsync(Limit));
            Assert.Equal(1, Engine.SaveState.Pending);
        }
        finally { await db.ExecuteAsync("DROP TRIGGER limit_tail;"); }

        if (!indexStillFull) file.WriteFrames = (stream, data) => stream.Write(data.Span);
        await Engine.RetryAsync().WaitAsync(Limit);
        Assert.False(Engine.IsActive);
        Assert.Equal(0, Engine.SaveState.Pending);
        Assert.Equal(2, Engine.SaveState.Saved);
        Assert.NotNull(Assert.Single(await _storage.GetSessionsAsync()).EndedAtUtc);
        Assert.Equal(new double[] { 1, 4 }, (await _storage.GetReadingsAsync(id)).Select(r => r.ChannelValues[0]));
        Assert.Equal("1,2,3\n4,5,6\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(file.Location, "rx-0001.bin")));
        var manifest = JsonSerializer.Deserialize<RawManifest>(File.ReadAllBytes(Path.Combine(file.Location, "manifest.json")))!;
        Assert.Equal("不完整", manifest.State);
        Assert.Equal(12, manifest.End!.Fault!.ByteOffset);
        Assert.Contains("rx-0001.bin", manifest.End.Reason);
        Assert.Equal(2, manifest.End.Saved);
        Assert.Equal(indexStillFull, file.Progress.FrameIndexPending);
        if (!indexStillFull)
            Assert.Equal(new long[] { 1, 2 }, Frames(file.Location, id).Select(row => row.Ordinal));

        static void WriteWithinLimit(FileStream stream, ReadOnlyMemory<byte> data, long limit)
        {
            int count = (int)Math.Clamp(limit - stream.Position, 0, data.Length);
            stream.Write(data.Span[..count]);
            if (count < data.Length) throw new IOException($"{Path.GetFileName(stream.Name)} 空间已满");
        }
    }

    [Fact]
    public async Task DatabaseFailureDrainsFileOnceAndRetryLeavesItUntouched()
    {
        var file = Catalog.Create();
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: file);
        await WaitUntilAsync(() => Engine.SaveState.Saved == 1);
        using var db = SqliteConnections.Open(_database.ConnectionString);
        await db.ExecuteAsync("CREATE TRIGGER fail_live BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = _database.WriteTurns.Turn;
        await turn.WaitAsync();
        try
        {
            await peer.GetStream().WriteAsync("4,5,6\n"u8.ToArray());
            await WaitUntilAsync(() => _storage.WriteStatus.PendingReadings == 1);
            file.BeforeIo = step =>
            {
                if (step != "rx") return;
                entered.TrySetResult();
                release.Wait(Limit + Limit);
            };
            await peer.GetStream().WriteAsync("7,8,9\n"u8.ToArray());
            await entered.Task.WaitAsync(Limit);
        }
        finally { turn.Release(); }
        try { await WaitUntilAsync(() => Engine.IsStoppedUnsaved && !Engine.SaveState.Recording); }
        finally { release.Set(); }
        await Assert.ThrowsAsync<IOException>(() => Engine.StopAsync().WaitAsync(Limit));
        Assert.Equal(6, Engine.UnacceptedBytes);
        Assert.Equal(18, file.Progress.Flushed);
        Assert.True(file.Progress.Complete);
        var contents = Directory.GetFiles(file.Location).ToDictionary(p => p, File.ReadAllBytes);
        Assert.Equal("1,2,3\n4,5,6\n7,8,9\n"u8.ToArray(), contents[Path.Combine(file.Location, "rx-0001.bin")]);
        var source = new RawRecordingReader(file.Location);
        var replay = OfflineRestoreEngine.Restore(source, source.ReadProtocol()!);
        Assert.Equal(2, replay.Report.Accepted);
        Assert.Equal(3, replay.Valid);
        Assert.Equal([7d, 8, 9], replay.Rows[2].Values);
        Assert.Equal(12, replay.Rows[2].Offset);
        Assert.Equal(2, _accepted.Count);
        await db.ExecuteAsync("DROP TRIGGER fail_live;");
        await Engine.RetryAsync().WaitAsync(Limit);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), [[1, 2, 3], [4, 5, 6]]);
        foreach (var (path, before) in contents) Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(100, true)]
    [InlineData(1000, false)]
    [InlineData(1000, true)]
    public async Task PacedTcpThroughput(int rate, bool enabled)
    {
        var file = Catalog.Create(enabled: enabled);
        byte[] line = "00100.00,2,3\r\n"u8.ToArray();
        using var peer = await StartAsync(line, recorder: file);
        await WaitUntilAsync(() => Engine.SaveState.Accepted == 1);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long peakRx = 0, peakRows = 0, peakRam = 0;
        var clock = Stopwatch.StartNew();
        const int seconds = 5;
        int count = rate * seconds;
        for (int sent = 1; sent <= count;)
        {
            int due = Math.Min(count, (int)(clock.Elapsed.TotalSeconds * rate));
            if (due < sent) { await Task.Delay(1); continue; }
            while (sent <= due) { await peer.GetStream().WriteAsync(line); sent++; }
            peakRx = Math.Max(peakRx, enabled ? Engine.ReceivedBytes - file.Progress.Written : 0);
            peakRows = Math.Max(peakRows, Engine.SaveState.Pending);
            peakRam = Math.Max(peakRam, Environment.WorkingSet);
        }
        await WaitForBytesAsync((count + 1) * line.Length);
        var stop = Stopwatch.StartNew();
        await Engine.StopAsync().WaitAsync(Limit);
        stop.Stop();
        var elapsed = clock.Elapsed.TotalSeconds;
        double cpuPercent = (process.TotalProcessorTime - cpu).TotalSeconds / elapsed * 100;
        Assert.Equal(count + 1, Engine.SaveState.Saved);
        Assert.Null(Engine.ReceiveFault);
        Assert.Equal(enabled, file.Progress.Complete);
        Assert.Equal(enabled ? (count + 1) * line.Length : 0, file.Progress.Flushed);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        Assert.Equal(enabled ? "完整" : "未开启", Catalog.Lookup(session.Id).State);
        output.WriteLine($"RAW-BENCH rate={rate} enabled={enabled} received={count + 1} rows/s={count / elapsed:F1} " +
            $"cpuOneCore={cpuPercent:F1}% peakPendingBytes={peakRx} peakPendingRows={peakRows} " +
            $"peakRssMiB={peakRam / 1048576.0:F1} stopMs={stop.Elapsed.TotalMilliseconds:F1} " +
            $"fileBytes={(enabled ? Directory.GetFiles(file.Location).Sum(path => new FileInfo(path).Length) : 0)}");
    }
}
