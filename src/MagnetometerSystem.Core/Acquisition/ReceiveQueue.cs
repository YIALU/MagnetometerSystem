using System.Diagnostics;
using System.Threading.Channels;

namespace MagnetometerSystem.Core.Acquisition;

/// <summary>序号在一个会话内连续；连接段从 1 开始。数据归采集引擎所有。</summary>
public readonly record struct ReceivedBlock
{
    internal ReceivedBlock(long sequence, long segment, DateTime receivedAtUtc, byte[] data) =>
        (Sequence, Segment, ReceivedAtUtc, Bytes) = (sequence, segment, receivedAtUtc, data);

    public long Sequence { get; }
    public long Segment { get; }
    public DateTime ReceivedAtUtc { get; }
    public ReadOnlyMemory<byte> Data => Bytes;
    internal byte[] Bytes { get; }
}

/// <summary>记录环节先于解析。追加成功后才能消费该块；本版本尚未接入文件实现。</summary>
public interface IBlockRecorder
{
    string Location { get; }
    ValueTask AppendAsync(ReceivedBlock block);
}

/// <summary>
/// 单个连接按读取顺序交付。按字节而非条数限流，短串口包也计算数组、通道槽和元数据开销。
/// 等待只发生在满队列的生产者上。取出一块就归还容量，不在锁内解析、通知或等待磁盘。
/// </summary>
internal sealed class ReceiveQueue(long capacity, TimeSpan wait)
{
    public const long DefaultCapacity = 64L * 1024 * 1024;
    public const int BlockOverhead = 128;
    private readonly object _gate = new();
    private readonly Channel<ReceivedBlock> _blocks = Channel.CreateUnbounded<ReceivedBlock>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private long _bytes;
    private bool _stopping;
    private ReceivedBlock? _inFlight;
    private bool _hasSegmentData;

    public bool Enqueue(ReceivedBlock block)
    {
        long cost = (long)block.Data.Length + BlockOverhead;
        lock (_gate)
        {
            if (cost > capacity) return false;
            if (cost > capacity - _bytes)
            {
                var started = Stopwatch.GetTimestamp();
                while (cost > capacity - _bytes && !_stopping)
                {
                    var remaining = wait - Stopwatch.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero) return false;
                    Monitor.Wait(_gate, remaining);
                }
            }
            // 已经读出的最后一块由停止者接手，不能等读循环退出的同时又等队列排空。
            // 只转移现有回调持有的内存，不增加队列容量，也不允许后续块越过它。
            if (_inFlight != null) return false;
            if (cost > capacity - _bytes)
            {
                _inFlight = block;
                return true;
            }
            if (!_blocks.Writer.TryWrite(block)) return false;
            _hasSegmentData = true;
            _bytes += cost;
            return true;
        }
    }

    // 段尾跟在最后一个已入队的块后面，序号 0 只供队列内部使用。空段不占位置，
    // 每个数据块至多带一个标记，所需的通道槽已计入每块固定开销。移交的尾块随队列结束收尾。
    public void EndSegment(long segment)
    {
        lock (_gate)
        {
            if (!_hasSegmentData || _inFlight != null) return;
            _hasSegmentData = false;
            _blocks.Writer.TryWrite(new ReceivedBlock(0, segment, default, []));
        }
    }

    public void RequestStop()
    {
        lock (_gate)
        {
            _stopping = true;
            Monitor.PulseAll(_gate);
        }
    }

    // 仅在物理接收结束、所有回调返回后调用。
    public void Complete() => _blocks.Writer.TryComplete();

    public async IAsyncEnumerable<ReceivedBlock> ReadAllAsync()
    {
        await foreach (var block in _blocks.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (block.Sequence != 0)
            {
                lock (_gate)
                {
                    _bytes -= block.Data.Length + BlockOverhead;
                    Monitor.Pulse(_gate);
                }
            }
            yield return block;
        }
        if (_inFlight is { } tail) yield return tail;
        _inFlight = null;
    }
}
