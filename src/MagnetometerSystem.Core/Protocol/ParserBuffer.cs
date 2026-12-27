using MagnetometerSystem.Core.Helpers;

namespace MagnetometerSystem.Core.Protocol;

/// <summary>
/// 只为仍有未读字节的块保留末尾偏移和接收时间。坏长度字段可能让解析器等到下一块才重新同步，
/// 此时恢复出的完整帧可能早已收齐。按实际消费的位置取时间，不能只记最近一次 Feed。
/// </summary>
internal sealed class ParserBuffer(int capacity)
{
    private readonly ByteRingBuffer _bytes = new(capacity);
    private readonly Queue<(long End, DateTime ReceivedAtUtc)> _blocks = new();
    private (long End, DateTime ReceivedAtUtc) _current;
    private long _written;
    private DateTime? _lastReadingUtc;

    public int Count => _bytes.Count;
    public long ConsumedBytes => _written - Count;
    public DateTime LastByteUtc => _current.ReceivedAtUtc;

    public void Append(byte[] data, int offset, int count, DateTime receivedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > data.Length - count) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return;
        if (receivedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("接收时间必须为 UTC", nameof(receivedAtUtc));
        _bytes.EnsureFreeSpace(count);
        _bytes.Write(data, offset, count);
        _written += count;
        _blocks.Enqueue((_written, receivedAtUtc));
    }

    public byte Peek(int offset) => _bytes.Peek(offset);
    public string PeekString(int count) => _bytes.PeekString(count);
    public int IndexOf(byte value) => _bytes.IndexOf(value);

    public byte[] ReadBytes(int count)
    {
        var bytes = _bytes.ReadBytes(count);
        Advance();
        return bytes;
    }

    public void Skip(int count)
    {
        if (count == 0) return;
        _bytes.Skip(count);
        Advance();
    }

    private void Advance()
    {
        while (ConsumedBytes > _current.End)
        {
            var block = _blocks.Dequeue();
            // 采集时钟本身往回走时（如小幅对时），从新的块时间重新计时。
            if (block.ReceivedAtUtc < LastByteUtc) _lastReadingUtc = null;
            _current = block;
        }
    }

    /// <summary>只在产生普通读数时调用。块内及相邻块时间重叠时，按输出顺序相隔至少一个 tick。</summary>
    public DateTime NextReadingTime()
    {
        var utc = _lastReadingUtc is { } previous && previous >= LastByteUtc
            ? previous.AddTicks(1) : LastByteUtc;
        _lastReadingUtc = utc;
        return utc.ToLocalTime();
    }

    public void Reset()
    {
        // 同一会话重连只切断字节流。段尾残片也可能来自新的块，先计入它的对时变化。
        _bytes.Clear();
        Advance();
        _written = 0;
        _current = (0, LastByteUtc);
    }
}
