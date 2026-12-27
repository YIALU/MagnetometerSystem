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
    private volatile bool _failed, _flushing;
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
            catch (Exception error) { Trace.TraceWarning($"未能登记原始报文关闭状态: {error.Message}"); }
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
                Directory.CreateDirectory(Location);
                _progress = Progress with { FreeBytes = volume.Available, Warning = volume.Warning(0, 0, 0) };
                _catalog.Register(new(session.Id, Location, "未完成"));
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
        if (!_abandoned.IsEmpty) return;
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
        var elapsed = Stopwatch.GetElapsedTime(_lastCheck);
        if (elapsed < SpaceInterval) return;
        var volume = _catalog.Inspect(Location);
        double seconds = Math.Max(0.001, elapsed.TotalSeconds);
        _progress = Progress with
        {
            FreeBytes = volume.Available, LowSpace = volume.Available < RawVolume.StopBytes,
            Warning = volume.Warning((Progress.FileBytes - _checkedSize) / seconds,
                (Progress.Written - _checkedRx) / seconds, Progress.SegmentBytes)
        };
        if (Progress.LowSpace) throw new IOException($"原始报文空间不足 {RawVolume.StopBytes / 1048576} MiB");
        _checkedSize = Progress.FileBytes;
        _checkedRx = Progress.Written;
        _lastCheck = Stopwatch.GetTimestamp();
    }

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
        if (_abandoned.IsEmpty) _progress = Progress with { Flushed = Progress.Written, FlushedSequence = Progress.LastSequence };
        _flushing = false;
        RefreshSize();
    }

    public async ValueTask CheckpointAsync() => await RunAsync(() =>
    {
        WriteJumps();
        if (Progress.Flushed < Progress.Written) Flush();
        CheckSpace();
    }, writing: true).ConfigureAwait(false);

    public void EndWriting() => _published.Writer.TryComplete();

    public async Task CloseAsync(RawEnd end)
    {
        try
        {
            if (!_abandoned.IsEmpty) return;
            await RunAsync(() =>
            {
                if (!_failed && _rx != null) EndSegment(default);
                FlushFrames();
                _frames.Flush(true);
                WriteJumps();
                if (!_failed)
                {
                    foreach (var (path, length) in _segments)
                        if (new FileInfo(path).Length != length) throw new IOException("原始报文段长度发生变化");
                    if (_segments.Sum(s => s.Bytes) != Progress.Written) throw new IOException("原始报文总长度不符");
                    if (end.Fault == null && end.Received != Progress.Written) throw new IOException("原始报文未全部写入");
                    WriteRow(new(BlockKind.Stop, end.Fault?.BlockSequence ?? Progress.LastSequence,
                        Progress.Segment, end.Fault?.ByteOffset ?? Progress.Written, Status: end.Fault == null ? 0 : (int)end.Fault.Source + 1));
                    _blocks.Flush(true);
                }
                _blockBytes = _blocks.Position;
                RefreshSize();
                Release();
                if (!_abandoned.IsEmpty) return;
                bool complete = !_failed && Progress.Flushed == end.Received &&
                    end.Fault?.Source is not (AcquisitionFaultSource.Recording or AcquisitionFaultSource.ReceiveBacklog);
                string state = complete ? "完整" : "不完整";
                long before = _manifestBytes;
                // 清单是状态真源，最后才发布。更新登记摘要失败时，最初登记的位置仍可用。
                try { _catalog.Register(new(_session.Id, Location, state, Progress.FileBytes), replace: true); }
                catch (Exception error) { Trace.TraceWarning($"原始报文登记摘要更新失败: {error.Message}"); }
                if (!_abandoned.IsEmpty) return;
                Manifest(state, end, replace: true);
                if (_abandoned.IsEmpty)
                    _progress = Progress with { Complete = complete, FileBytes = Progress.FileBytes - before + _manifestBytes };
            }, writing: true).ConfigureAwait(false);
        }
        finally { await ReleaseHandlesAsync().ConfigureAwait(false); }
    }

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
            catch (Exception error) { Trace.TraceError($"原始报文关闭失败: {error.Message}"); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        if (!_abandoned.IsEmpty) return;
        try { await Released.WaitAsync(IoTimeout).ConfigureAwait(false); }
        catch (TimeoutException) { Trace.TraceWarning("原始报文关闭超时，句柄已隔离。"); }
    }
}
