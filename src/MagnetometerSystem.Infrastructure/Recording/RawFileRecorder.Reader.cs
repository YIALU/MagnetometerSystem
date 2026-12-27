using System.Diagnostics;
using System.IO.Hashing;
using MagnetometerSystem.Core.Acquisition;

namespace MagnetometerSystem.Infrastructure.Recording;

public sealed partial class RawFileRecorder
{
    private FileStream _indexReader = null!;
    private FileStream? _rxReader;
    private long _readSequence, _readSegment, _lastFrameWrite;
    private readonly MemoryStream _frameRows = new();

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
        RawIndex.AppendFrame(_frameRows, frame);
        if (_frameRows.Length >= 64 * 1024 || Stopwatch.GetElapsedTime(_lastFrameWrite) >= TimeSpan.FromSeconds(1))
            RunAsync(FlushFrames).GetAwaiter().GetResult();
    }

    private void FlushFrames()
    {
        if (_frameRows.Length == 0) return;
        BeforeIo?.Invoke("frames");
        _frames.Write(_frameRows.GetBuffer(), 0, checked((int)_frameRows.Length));
        _frameRows.SetLength(0);
        Interlocked.Exchange(ref _frameBytes, _frames.Position);
        _lastFrameWrite = Stopwatch.GetTimestamp();
    }
}
