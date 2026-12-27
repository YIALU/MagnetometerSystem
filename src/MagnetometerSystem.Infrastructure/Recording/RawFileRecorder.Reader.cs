using System.Diagnostics;
using System.IO.Hashing;
using MagnetometerSystem.Core.Acquisition;

namespace MagnetometerSystem.Infrastructure.Recording;

public sealed partial class RawFileRecorder
{
    private FileStream _indexReader = null!;
    private FileStream? _rxReader;
    private long _readSequence, _readSegment, _lastFrameWrite;
    // 最后一项可以越过批量阈值，但一项也不得大于阈值。失败后只保留这一批。
    private const int FrameBatch = 64 * 1024;
    private readonly MemoryStream _frameRows = new(2 * FrameBatch);
    private bool _frameFailure;
    internal TimeSpan FrameInterval { get; set; } = TimeSpan.FromSeconds(1);
    internal Action<FileStream, ReadOnlyMemory<byte>> WriteFrames { get; set; } =
        static (stream, bytes) => stream.Write(bytes.Span);

    private static FileStream Reader(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);

    public async IAsyncEnumerable<ReceivedBlock> ReadPublishedAsync()
    {
        await foreach (long end in _published.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            while (_indexReader.Position < end)
            {
                var ready = new List<ReceivedBlock>();
                await RunAsync(() => ReadBatch(end, ready)).ConfigureAwait(false);
                foreach (var block in ready) yield return block;
            }
        }
    }

    private void ReadBatch(long end, List<ReceivedBlock> ready)
    {
        Span<byte> row = stackalloc byte[BlockRow.Size];
        int count = 0;
        while (_indexReader.Position < end && ready.Count < 4096 && count < 256 * 1024)
        {
            _indexReader.ReadExactly(row);
            var item = BlockRow.Read(row);
            switch (item.Kind)
            {
                case BlockKind.Begin:
                    if (_rxReader != null || item.Segment != ++_readSegment)
                        throw new InvalidDataException("原始报文段头不连续");
                    _rxReader = Reader(RxPath(item.Segment));
                    break;
                case BlockKind.End:
                    if (_rxReader == null || item.Segment != _readSegment || item.Offset != _rxReader.Position)
                        throw new InvalidDataException("原始报文段尾位置不匹配");
                    _rxReader.Dispose();
                    _rxReader = null;
                    ready.Add(new(0, item.Segment, default, []));
                    break;
                case BlockKind.Data:
                    if (_rxReader == null || item.Segment != _readSegment || item.Sequence != ++_readSequence ||
                        item.Offset != _rxReader.Position || item.Count <= 0 || item.Count > 64 * 1024 * 1024)
                        throw new InvalidDataException("原始报文块位置不连续");
                    var bytes = new byte[item.Count];
                    _rxReader.ReadExactly(bytes);
                    if (Crc32.HashToUInt32(bytes) != item.Checksum)
                        throw new InvalidDataException($"原始报文第 {item.Sequence} 块 CRC32 校验失败");
                    ready.Add(new(item.Sequence, item.Segment, new(item.UtcTicks, DateTimeKind.Utc), bytes, item.ElapsedTicks));
                    count += bytes.Length;
                    break;
                case BlockKind.ClockJump:
                case BlockKind.Checkpoint:
                    break;
                default:
                    throw new InvalidDataException("原始报文块类型无效");
            }
        }
    }

    // 此处只在解析任务上执行，不进入接纳锁。帧索引与原文分别推进，关闭时再刷齐。
    public void IndexFrame(RawFrame frame)
    {
        if (_frameFailure || System.Text.Encoding.UTF8.GetByteCount(frame.Detail) > FrameBatch - 40)
        {
            _frameFailure = _failed = true;
            throw new RawRecordingException("帧索引条目超过可保存的长度", frameIndexOffset: _frameBytes);
        }
        RawIndex.AppendFrame(_frameRows, frame);
        if (_frameRows.Length < FrameBatch && Stopwatch.GetElapsedTime(_lastFrameWrite) < FrameInterval) return;
        try { RunAsync(() => FlushFrames(_frames)).GetAwaiter().GetResult(); }
        catch (RawRecordingException ex)
        {
            _frameFailure = true;
            throw new RawRecordingException(ex.Message, ex, frameIndexOffset: _frameBytes);
        }
    }

    private void FlushFrames(FileStream stream)
    {
        if (_frameRows.Length == 0) return;
        BeforeIo?.Invoke("frames");
        int skip = checked((int)(stream.Position - _frameBytes));
        WriteFrames(stream, _frameRows.GetBuffer().AsMemory(skip, (int)_frameRows.Length - skip));
        if (stream.Position != _frameBytes + _frameRows.Length) throw new IOException("帧索引写入长度不足");
        _frameRows.SetLength(0);
        Interlocked.Exchange(ref _frameBytes, stream.Position);
        _lastFrameWrite = Stopwatch.GetTimestamp();
    }

    // 上一次可能只写进半行。核对会话、原长度和已写前缀，再补缺失的后缀，绝不覆盖已有文件。
    private void RetryFrames()
    {
        using var stream = new FileStream(PathOf("frames.idx"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1);
        var header = new byte[RawIndex.HeaderSize];
        stream.ReadExactly(header);
        var extra = stream.Length - _frameBytes;
        if (!header.SequenceEqual(RawIndex.Header("MSF1", Guid.Parse(_session.Id))) || extra < 0 || extra > _frameRows.Length)
            throw new IOException("帧索引已变更，未补写");
        stream.Position = _frameBytes;
        var prefix = new byte[(int)extra];
        stream.ReadExactly(prefix);
        if (!prefix.AsSpan().SequenceEqual(_frameRows.GetBuffer().AsSpan(0, prefix.Length)))
            throw new IOException("帧索引尾部已变更，未补写");
        FlushFrames(stream);
        stream.Flush(true);
    }
}
