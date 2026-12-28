using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.Infrastructure.Recording;

/// <summary>
/// 每个会话一个实例。唯一写入者拥有 RX 和块索引，唯一解析者拥有只读句柄和帧索引。
/// 通道只传可读的索引末位置，覆盖旧通知不会丢字节。超时后的句柄隔离至底层操作实际返回。
/// </summary>
public sealed partial class RawFileRecorder : IRawRecording
{
    private readonly RawRecordingCatalog _catalog;
    private readonly Channel<long> _published = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly ConcurrentQueue<ClockJump> _jumps = new();
    private volatile RawProgress _progress;
    private RawSession _session = null!;
    private FileStream _blocks = null!, _frames = null!;
    private FileStream? _rx;
    private readonly List<(string Path, long Bytes)> _segments = [];
    private long _lastCheck, _checkedSize, _checkedRx, _frameBytes, _metaBytes, _manifestBytes, _blockBytes;
    private volatile bool _failed, _flushing, _writerTimedOut;
    private Task<RawVolume?>? _spaceQuery;
    private readonly ConcurrentBag<Task> _abandoned = [];
    internal TimeSpan IoTimeout { get; set; } = TimeSpan.FromSeconds(10);
    internal Action<string>? BeforeIo { get; set; }
    internal Action<FileStream, ReadOnlyMemory<byte>> WriteRx { get; set; } = static (stream, data) => stream.Write(data.Span);
    internal TimeSpan SpaceInterval { get; set; } = TimeSpan.FromSeconds(5);

    internal RawFileRecorder(RawRecordingCatalog catalog, string root, bool enabled) =>
        (_catalog, _progress, Enabled) = (catalog, new(root), enabled);
    public bool Enabled { get; }
    public RawProgress Progress => _progress;
    public string Location => _progress.Directory;
    private string PathOf(string name) => Path.Combine(Location, name);
    private string RxPath(long segment) => PathOf($"rx-{segment:D4}.bin");

    private async Task RunAsync(Action operation, bool writing = false)
    {
        var work = Task.Run(operation);
        try { await work.WaitAsync(IoTimeout).ConfigureAwait(false); }
        catch (TimeoutException ex)
        {
            _failed = true;
            if (writing) _writerTimedOut = true;
            _abandoned.Add(work);
            throw new RawRecordingException($"原始报文磁盘操作超过 {IoTimeout.TotalSeconds:g} 秒未完成", ex, writing && _flushing);
        }
        catch (Exception ex)
        {
            _failed = true;
            bool duringFlush = writing && _flushing;
            throw new RawRecordingException(duringFlush ? "刷盘失败：" + ex.Message : ex.Message, ex, duringFlush);
        }
    }

    public async Task PrepareAsync(RawSession session)
    {
        _session = session;
        if (!Enabled)
        {
            try { await RunAsync(() => _catalog.Register(new(session.Id, null, "未开启"))).ConfigureAwait(false); }
            catch (Exception) { Trace.TraceWarning($"未能登记原始报文关闭状态，会话 {session.Id}"); }
            return;
        }
        string root = Location;
        _progress = new(Path.Combine(root, $"{session.StartedUtc.ToLocalTime():yyyyMMdd-HHmmss}_{Guid.Parse(session.Id):D}"));
        try
        {
            await RunAsync(() =>
            {
                var volume = _catalog.Check(root);
                if (Directory.Exists(Location)) throw new IOException("同名原始报文目录已存在，禁止覆盖");
                _catalog.Register(new(session.Id, Location, "未完成"));
                Directory.CreateDirectory(Location);
                _progress = Progress with
                {
                    FreeBytes = volume.Available, Warning = volume.SpaceWarning(0), SpaceLevel = volume.Level(0),
                    MediaWarning = volume.MediaWarning(0, 0)
                };
                Manifest("未完成", null, replace: false);
                var protocol = Encoding.UTF8.GetBytes(session.ProtocolJson);
                RawRecordingCatalog.Save(PathOf("protocol.json"), protocol, replace: false);
                _metaBytes = protocol.Length;
                _blocks = CreateIndex("blocks.idx", "MSB1");
                _frames = CreateIndex("frames.idx", "MSF1");
                _frameBytes = _frames.Length;
                _indexReader = Reader(PathOf("blocks.idx"));
                var header = new byte[RawIndex.HeaderSize];
                _indexReader.ReadExactly(header);
                if (!header.SequenceEqual(RawIndex.Header("MSB1", Guid.Parse(session.Id))))
                    throw new InvalidDataException("原始报文索引头校验失败");
                _lastCheck = Stopwatch.GetTimestamp();
            }).ConfigureAwait(false);
        }
        catch { await ReleaseHandlesAsync().ConfigureAwait(false); throw; }
    }

    private FileStream CreateIndex(string name, string magic)
    {
        var stream = new FileStream(PathOf(name), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
        try
        {
            stream.Write(RawIndex.Header(magic, Guid.Parse(_session.Id)));
            stream.Flush(true);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private void Manifest(string state, RawEnd? end, bool replace)
    {
        var manifest = new RawManifest(RawIndex.Version, _session.Id, _session.Name, _session.StartedUtc,
            _session.SampleRate, _session.TimeRule,
            state, Progress with { Directory = ".", Complete = state == "完整" }, end,
            _blockBytes, _frameBytes, _metaBytes);
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest);
        RawRecordingCatalog.Save(PathOf("manifest.json"), json, replace, () => _abandoned.IsEmpty);
        _manifestBytes = json.Length;
    }

    public void ClockChanged(ClockJump jump) => _jumps.Enqueue(jump);
    public ValueTask AppendAsync(ReceivedBlock block) => AppendBatchAsync([block]);

    public async ValueTask AppendBatchAsync(IReadOnlyList<ReceivedBlock> blocks)
    {
        await RunAsync(() => Append(blocks), writing: true).ConfigureAwait(false);
    }

    private void Append(IReadOnlyList<ReceivedBlock> batch)
    {
        var first = batch[0];
        if (_rx == null)
        {
            if (first.Segment != Progress.Segment + 1) throw new InvalidDataException("原始报文连接段不连续");
            _progress = Progress with { Segment = first.Segment, SegmentBytes = 0 };
            _rx = new FileStream(RxPath(first.Segment), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
            WriteRow(new(BlockKind.Begin, Progress.LastSequence, first.Segment, 0,
                first.ReceivedAtUtc.Ticks, first.ElapsedTicks));
        }
        if (first.Segment != Progress.Segment) throw new InvalidDataException("缺少原始报文段尾");
        WriteJumps();
        if (first.Sequence == -1) return;
        if (first.Sequence == 0)
        {
            EndSegment(first);
            _published.Writer.TryWrite(_blocks.Position);
            return;
        }

        long offset = Progress.SegmentBytes, sequence = Progress.LastSequence;
        var index = new byte[BlockRow.Size * batch.Count];
        for (int n = 0; n < batch.Count; n++)
        {
            var b = batch[n];
            if (b.Segment != first.Segment || b.Sequence != ++sequence || b.Data.IsEmpty)
                throw new InvalidDataException("原始报文块序号或长度无效");
            new BlockRow(BlockKind.Data, sequence, b.Segment, offset, b.ReceivedAtUtc.Ticks,
                b.ElapsedTicks, b.Data.Length, Crc32.HashToUInt32(b.Data.Span))
                .Write(index.AsSpan(n * BlockRow.Size, BlockRow.Size));
            offset += b.Data.Length;
        }

        int count = checked((int)(offset - Progress.SegmentBytes));
        BeforeIo?.Invoke("rx");
        if (batch.Count == 1)
        {
            // 单次设备回调也可能超过合批上限。分次写入，保留一个块号和一个 CRC。
            var data = first.Data;
            while (!data.IsEmpty)
            {
                int n = Math.Min(256 * 1024, data.Length);
                WriteRx(_rx, data[..n]);
                data = data[n..];
            }
        }
        else
        {
            var bytes = new byte[count];
            int pos = 0;
            foreach (var b in batch)
            {
                b.Data.Span.CopyTo(bytes.AsSpan(pos));
                pos += b.Data.Length;
            }
            WriteRx(_rx, bytes);
        }
        if (_rx.Position != offset) throw new IOException("原始报文写入长度不足");
        BeforeIo?.Invoke("index");
        long expected = _blocks.Position + index.Length;
        _blocks.Write(index);
        if (_blocks.Position != expected) throw new IOException("原始报文索引写入长度不足");
        // 帧索引与原文独立。即使帧索引超时，仍需让写入任务排空收到的字节并确认刷盘。
        if (_writerTimedOut) return;
        _progress = Progress with { LastSequence = sequence, Written = Progress.Written + count, SegmentBytes = offset };
        RefreshSize();
        // 两项追加已经返回。检查点和空间查询是后续工作，不能推迟解析或吞掉已写的前缀。
        _published.Writer.TryWrite(_blocks.Position);
        if (Progress.Written - Progress.Flushed >= 4 * 1024 * 1024) Flush();
        CheckSpace();
    }

    private void WriteRow(BlockRow row)
    {
        Span<byte> bytes = stackalloc byte[BlockRow.Size];
        row.Write(bytes);
        _blocks.Write(bytes);
    }

    private void WriteJumps()
    {
        while (_jumps.TryDequeue(out var jump))
            WriteRow(new(BlockKind.ClockJump, Progress.LastSequence, Progress.Segment,
                Progress.SegmentBytes, jump.AtUtc.Ticks, jump.Change.Ticks));
    }

    private void RefreshSize() => _progress = Progress with
    {
        FileBytes = Progress.Written + _blocks.Position + Interlocked.Read(ref _frameBytes) + _metaBytes + _manifestBytes
    };

    private void CheckSpace()
    {
        if (_writerTimedOut) return;
        // 同时最多一个查询。移动盘查询慢或暂时失败时，不能阻止主路径继续写入。
        var elapsed = Stopwatch.GetElapsedTime(_lastCheck);
        if (_spaceQuery == null)
        {
            if (elapsed < SpaceInterval) return;
            string path = Location;
            var inspect = _catalog.Inspect;
            _spaceQuery = Task.Run<RawVolume?>(() =>
            {
                try { return inspect(path); }
                catch (Exception) { return null; }
            });
            return;
        }
        if (!_spaceQuery.IsCompleted)
        {
            if (elapsed > SpaceInterval + IoTimeout && Progress.FreeBytes >= 0) SpaceUnknown();
            return;
        }
        var volume = _spaceQuery.Result;
        _spaceQuery = null;
        double seconds = Math.Max(0.001, elapsed.TotalSeconds);
        double rate = (Progress.FileBytes - _checkedSize) / seconds;
        if (volume is not { Available: >= 0 }) SpaceUnknown();
        else _progress = Progress with
        {
            FreeBytes = volume.Available, SpaceLevel = volume.Level(rate),
            Warning = volume.SpaceWarning(rate),
            MediaWarning = volume.MediaWarning((Progress.Written - _checkedRx) / seconds, Progress.SegmentBytes)
        };
        _checkedSize = Progress.FileBytes;
        _checkedRx = Progress.Written;
        _lastCheck = Stopwatch.GetTimestamp();
    }

    private void SpaceUnknown() => _progress = Progress with
    {
        FreeBytes = -1, SpaceLevel = RawSpaceLevel.Normal, Warning = "暂时无法查询原始报文剩余空间，仍在采集。"
    };

    private void EndSegment(ReceivedBlock last)
    {
        WriteRow(new(BlockKind.End, Progress.LastSequence, Progress.Segment, Progress.SegmentBytes,
            last.ReceivedAtUtc.Ticks, last.ElapsedTicks));
        Flush();
        if (_rx!.Length != Progress.SegmentBytes) throw new IOException("原始报文段长度不符");
        _segments.Add((_rx.Name, _rx.Length));
        _rx.Dispose();
        _rx = null;
    }

    private void Flush()
    {
        _flushing = true;
        BeforeIo?.Invoke("flush");
        _rx?.Flush(true);
        WriteRow(new(BlockKind.Checkpoint, Progress.LastSequence, Progress.Segment, Progress.SegmentBytes));
        _blocks.Flush(true);
        _flushing = false;
        // 超时后会话已经隔离。迟到的检查点不能再改变已报告的刷盘位置或文件大小。
        if (_writerTimedOut) return;
        _progress = Progress with { Flushed = Progress.Written, FlushedSequence = Progress.LastSequence };
        RefreshSize();
    }

    public async ValueTask CheckpointAsync() => await RunAsync(() =>
    {
        WriteJumps();
        if (Progress.Flushed < Progress.Written) Flush();
        CheckSpace();
    }, writing: true).ConfigureAwait(false);

    public void EndWriting() => _published.Writer.TryComplete();

    private void Release()
    {
        _rx?.Dispose();
        _blocks?.Dispose();
        _frames?.Dispose();
        _indexReader?.Dispose();
        _rxReader?.Dispose();
    }

    internal Task Released { get; private set; } = Task.CompletedTask;

    private async Task ReleaseHandlesAsync()
    {
        Released = Task.WhenAll(_abandoned).ContinueWith(completed =>
        {
            _ = completed.Exception;
            try { Release(); }
            catch (Exception) { Trace.TraceError($"原始报文关闭失败，会话 {_session.Id}"); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        if (!_abandoned.IsEmpty) return;
        try { await Released.WaitAsync(IoTimeout).ConfigureAwait(false); }
        catch (TimeoutException) { Trace.TraceWarning("原始报文关闭超时，句柄已隔离。"); }
    }
}
