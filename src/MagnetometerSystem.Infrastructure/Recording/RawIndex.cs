using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using MagnetometerSystem.Core.Acquisition;

namespace MagnetometerSystem.Infrastructure.Recording;

internal enum BlockKind { Begin = 1, Data, End, ClockJump, Checkpoint, Stop }

// 小端，时间单位统一为 100 ns。块索引固定宽度，帧索引按条目长度跳过 UTF-8 说明。
internal readonly record struct BlockRow(BlockKind Kind, long Sequence, long Segment, long Offset,
    long UtcTicks = 0, long ElapsedTicks = 0, int Count = 0, uint Checksum = 0, int Status = 0)
{
    internal const int Size = 64;
    public void Write(Span<byte> row)
    {
        BinaryPrimitives.WriteInt32LittleEndian(row, (int)Kind);
        BinaryPrimitives.WriteInt32LittleEndian(row[4..], Size);
        BinaryPrimitives.WriteInt64LittleEndian(row[8..], Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(row[16..], Segment);
        BinaryPrimitives.WriteInt64LittleEndian(row[24..], Offset);
        BinaryPrimitives.WriteInt64LittleEndian(row[32..], UtcTicks);
        BinaryPrimitives.WriteInt64LittleEndian(row[40..], ElapsedTicks);
        BinaryPrimitives.WriteInt32LittleEndian(row[48..], Count);
        BinaryPrimitives.WriteUInt32LittleEndian(row[52..], Checksum);
        BinaryPrimitives.WriteInt32LittleEndian(row[56..], Status);
        RawIndex.Seal(row);
    }

    public static BlockRow Read(ReadOnlySpan<byte> row)
    {
        if (row.Length != Size || BinaryPrimitives.ReadInt32LittleEndian(row[4..]) != Size || !RawIndex.Verified(row))
            throw new InvalidDataException("块索引长度或 CRC32 校验失败");
        return new((BlockKind)BinaryPrimitives.ReadInt32LittleEndian(row),
            BinaryPrimitives.ReadInt64LittleEndian(row[8..]), BinaryPrimitives.ReadInt64LittleEndian(row[16..]),
            BinaryPrimitives.ReadInt64LittleEndian(row[24..]), BinaryPrimitives.ReadInt64LittleEndian(row[32..]),
            BinaryPrimitives.ReadInt64LittleEndian(row[40..]), BinaryPrimitives.ReadInt32LittleEndian(row[48..]),
            BinaryPrimitives.ReadUInt32LittleEndian(row[52..]), BinaryPrimitives.ReadInt32LittleEndian(row[56..]));
    }
}

internal static class RawIndex
{
    public const int HeaderSize = 32;
    public const int Version = 1;
    public static void Seal(Span<byte> bytes) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[^4..], Crc32.HashToUInt32(bytes[..^4]));
    public static bool Verified(ReadOnlySpan<byte> bytes) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[^4..]) == Crc32.HashToUInt32(bytes[..^4]);

    public static byte[] Header(string magic, Guid session)
    {
        var bytes = new byte[HeaderSize];
        Encoding.ASCII.GetBytes(magic, bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), Version);
        session.TryWriteBytes(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), (int)TimeSpan.TicksPerSecond);
        Seal(bytes);
        return bytes;
    }

    public static void AppendFrame(MemoryStream buffer, RawFrame frame)
    {
        int size = checked(40 + Encoding.UTF8.GetByteCount(frame.Detail));
        int start = checked((int)buffer.Length);
        buffer.SetLength(start + size);
        var row = buffer.GetBuffer().AsSpan(start, size);
        BinaryPrimitives.WriteInt32LittleEndian(row, (int)frame.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(row[4..], size);
        BinaryPrimitives.WriteInt64LittleEndian(row[8..], frame.Segment);
        BinaryPrimitives.WriteInt64LittleEndian(row[16..], frame.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(row[24..], frame.Ordinal);
        BinaryPrimitives.WriteInt32LittleEndian(row[32..], frame.Length);
        Encoding.UTF8.GetBytes(frame.Detail, row[36..]);
        Seal(row);
    }
}
