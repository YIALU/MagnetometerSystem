using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Hashing;
using System.Text;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Core.Protocol;

namespace MagnetometerSystem.Infrastructure.Recording;

/// <summary>每次扫描独立。块索引决定可重演范围，帧索引只用于查看当时的解析结果。</summary>
internal sealed class RawRecordingVerifier(RawRecordingReader source, RawRecordingReader.Entry[] files,
    CancellationToken ct, IProgress<RestoreProgress>? progress)
{
    private readonly List<string> _problems = [];
    private readonly SortedDictionary<long, SegmentRange> _segments = [];
    private readonly List<RawFrame> _frames = [];
    private readonly List<RecordingClockJump> _jumps = [];
    private long _jumpCount;
    private Guid? _id;
    private long _verified, _missing, _lastSequence, _frameCount, _physical;
    private string? _frameError;
    private long Size(string name) => files.FirstOrDefault(f => f.Name == name)?.Length ?? -1;
    private void Problem(string text)
    {
        if (_problems.Count < 64) _problems.Add(text);
    }

    public RecordingReport Verify(string fingerprint, Action<RecordingBlock>? consume, long frameStart)
    {
        foreach (var file in files.Where(f => f.Name.StartsWith("rx-", StringComparison.OrdinalIgnoreCase)))
        {
            if (RawRecordingReader.SegmentNumber(file.Name) is not { } segment ||
                !_segments.TryAdd(segment, new(segment, file.Length, 0, 0, 0, 0, null, false)))
            {
                Problem("存在无法识别的分段文件，不能确定连接段归属。");
                continue;
            }
            _physical += file.Length;
        }
        var m = source.Manifest();
        if (m == null || !Guid.TryParse(m.Id, out var id)) Problem("清单缺失或损坏，无法确认正常结束。");
        else _id = id;
        if (m is { Version: not RawIndex.Version }) Problem("清单版本不支持，仅可查看原文。");
        else if (Size("blocks.idx") < 0)
        {
            Problem("缺少块索引，原文时间未知。");
            foreach (var s in _segments.Values.ToArray()) _segments[s.Segment] = s with { Unindexed = s.Bytes };
        }
        else ReadBlocks(consume, m?.End, frameStart);
        var snapshot = source.Snapshot();
        if (snapshot == null) Problem("协议快照缺失或无效，请另选协议。");
        if (m != null)
        {
            if (m.State != "完整") Problem($"清单未确认完成（{State(m)}）。");
            if (m.BlockIndexBytes != Size("blocks.idx") || m.FrameIndexBytes != Size("frames.idx") ||
                m.ProtocolBytes != Size("protocol.json")) Problem("文件长度与清单不一致。");
            if (snapshot != null && !RawRecordingReader.MatchesTimeRule(snapshot, m))
                Problem("时间规则不支持或与协议快照不符，请手动选择协议。");
            if (m.Progress is not { Complete: true } p || p.Segment != _segments.Count ||
                p.LastSequence != _lastSequence || p.FlushedSequence != _lastSequence ||
                p.Flushed != _verified || p.Written != _verified || p.FrameIndexPending || p.FrameIndexFailed ||
                p.SegmentBytes != (_segments.Values.LastOrDefault()?.Bytes ?? 0) ||
                m.End is not { } end || end.Received != _verified || end.Saved < 0 || end.Accepted < end.Saved ||
                end.Fault?.Source is AcquisitionFaultSource.Recording or AcquisitionFaultSource.ReceiveBacklog)
                Problem("收尾计数或刷盘状态未核实。");
            if (m.End?.Received > _physical) _missing = Math.Max(_missing, m.End.Received - _physical);
        }
        if (_segments.Values.Any(s => !s.Ended || s.Verified != s.Bytes || s.Checkpoint != s.Verified))
            Problem("段界、检查点或原文长度不完整。");
        ReadFrames(m?.End, frameStart, snapshot);
        return new(fingerprint, _id, State(m), m?.TimeRule, _segments.Values.ToArray(), _missing,
            _problems, _frameError, _frames, _frameCount, m?.End?.Received, m?.End?.Accepted, m?.End?.Saved,
            _jumps, _jumpCount);
    }

    private static string State(RawManifest? m) => m?.State switch
    {
        "完整" or "未完成" or "recording" or "未收到数据" or "不完整" => m.State,
        _ => "清单不可用"
    };

    private bool Header(FileStream file, string magic)
    {
        Span<byte> header = stackalloc byte[RawIndex.HeaderSize];
        if (file.Length < header.Length) return false;
        file.ReadExactly(header);
        var id = new Guid(header[8..24]);
        if (id == Guid.Empty || (_id.HasValue && id != _id) ||
            !header.SequenceEqual(RawIndex.Header(magic, id))) return false;
        _id = id;
        return true;
    }

    private void ReadBlocks(Action<RecordingBlock>? consume, RawEnd? end, long start)
    {
        using var blocks = source.Open("blocks.idx");
        if (!Header(blocks, "MSB1"))
        {
            Problem("块索引头、版本、会话编号或 CRC32 无效，时间无法确认。");
            return;
        }
        FileStream? rx = null;
        long segment = 0, offset = 0, elapsed = 0;
        var row = new byte[BlockRow.Size];
        byte[] data = [];
        long lastReport = 0;
        bool stopped = false, corrupt = false;
        void Fail(string message)
        {
            corrupt = true;
            Problem($"块索引位置 {blocks.Position - row.Length}，段 {segment}，字节 {offset}，{message}");
        }

        try
        {
            while (blocks.Length - blocks.Position >= row.Length)
            {
                ct.ThrowIfCancellationRequested();
                blocks.ReadExactly(row);
                BlockRow b;
                try { b = BlockRow.Read(row); }
                catch (InvalidDataException) { Fail("行长或 CRC32 无效。"); break; }
                if (stopped) { Fail("停止标记后仍有条目。"); break; }
                if (b.Kind != BlockKind.Data && (b.Count != 0 || b.Checksum != 0) ||
                    b.Kind != BlockKind.Stop && b.Status != 0)
                { Fail("控制字段无效。"); break; }
                if (b.Kind == BlockKind.Begin)
                {
                    if (rx != null || b.Segment != segment + 1 || b.Offset != 0 || b.Sequence != _lastSequence)
                    { Fail("段起点不连续。"); break; }
                    segment++;
                    offset = 0;
                    if (!_segments.ContainsKey(segment)) { Fail("缺少原文分段。"); break; }
                    rx = source.Open(RawRecordingReader.SegmentName(segment));
                    continue;
                }
                if (b.Kind == BlockKind.Data)
                {
                    if (rx == null || b.Segment != segment || b.Sequence != _lastSequence + 1 ||
                        b.Offset != offset || b.Count is <= 0 or > 64 * 1024 * 1024 ||
                        b.UtcTicks <= 0 || b.UtcTicks > DateTime.MaxValue.Ticks || b.ElapsedTicks < elapsed)
                    { Fail("块号、位置、长度或时间无效。"); break; }
                    if (b.Count > rx.Length - offset)
                    {
                        _missing = b.Count - (rx.Length - offset);
                        Fail("原文未写完。");
                        break;
                    }
                    if (data.Length < b.Count) data = new byte[Math.Max(b.Count, 65536)];
                    rx.ReadExactly(data.AsSpan(0, b.Count));
                    if (Crc32.HashToUInt32(data.AsSpan(0, b.Count)) != b.Checksum)
                    { Fail($"块 {b.Sequence} 原文 CRC32 不符。"); break; }
                    var utc = new DateTime(b.UtcTicks, DateTimeKind.Utc);
                    consume?.Invoke(new(segment, b.Sequence, offset, utc, b.ElapsedTicks, data, b.Count));
                    _lastSequence = b.Sequence;
                    elapsed = b.ElapsedTicks;
                    offset += b.Count;
                    _verified += b.Count;
                    _segments[segment] = _segments[segment] with { Verified = offset, LastSequence = b.Sequence, LastUtc = utc };
                    if (progress != null && Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 200)
                    {
                        progress.Report(new("核验原文并还原", _verified, _physical));
                        lastReport = Stopwatch.GetTimestamp();
                    }
                    continue;
                }
                if (b.Kind == BlockKind.Stop)
                {
                    if (rx != null || b.Segment != segment || b.Status < 0 ||
                        (b.Status == 0 ? b.Sequence != _lastSequence || b.Offset != _verified :
                            end?.Fault is not { } fault || b.Status != (int)fault.Source + 1 ||
                            b.Sequence != fault.BlockSequence || b.Offset != fault.ByteOffset))
                    { Fail("停止位置与收尾信息不符。"); break; }
                    stopped = true;
                    continue;
                }
                if (b.Segment != segment || b.Sequence != _lastSequence || b.Offset != offset)
                { Fail("控制项位置不连续。"); break; }
                if (b.Kind == BlockKind.ClockJump)
                {
                    // 调整量可以为负值，不能与单调经过时间比较，也不能再叠加到 UTC。
                    if (b.UtcTicks <= 0 || b.UtcTicks > DateTime.MaxValue.Ticks) { Fail("时钟跳变时间无效。"); break; }
                    if (_jumpCount >= start && _jumps.Count < OfflineRestoreEngine.PageSize)
                        _jumps.Add(new(segment, offset, new DateTime(b.UtcTicks, DateTimeKind.Utc), b.ElapsedTicks));
                    _jumpCount++;
                    continue;
                }
                if (b.Kind == BlockKind.Checkpoint && segment > 0)
                {
                    _segments[segment] = _segments[segment] with { Checkpoint = offset };
                    continue;
                }
                if (b.Kind != BlockKind.End || rx == null) { Fail("段界或控制类型无效。"); break; }
                _segments[segment] = _segments[segment] with { Ended = true };
                if (rx.Length != offset) { Problem($"段 {segment} 尾部存在未索引原文。"); break; }
                rx.Dispose();
                rx = null;
            }
            if (!stopped) Problem("缺少有效停止标记。");
            if (blocks.Position != blocks.Length && !corrupt) Problem($"块索引在位置 {blocks.Position} 未正常结束。");
            if (!corrupt && rx != null && rx.Length > offset)
                _segments[segment] = _segments[segment] with { Unindexed = rx.Length - offset };
            // 段起点可能还没写完，原文却已在盘上。只有索引真的到尾，才能认定后续段无索引。
            if (!corrupt && !stopped && blocks.Length - blocks.Position < row.Length)
                foreach (var s in _segments.Values.Where(s => s.Segment > segment).ToArray())
                    _segments[s.Segment] = s with { Unindexed = s.Bytes };
            if (segment != _segments.Count) Problem("段文件数与索引不符。");
        }
        finally { rx?.Dispose(); }
    }

    // v0.7.1 偶尔把提前拒收的候选长度记为协议帧长。仅当原快照在该位置能复现
    // 同一拒收原因和长度，才在内存里截至真实段尾，不能把损坏或缺失的原文当成旧格式。
    private bool ReproducesEarlyRejection(ProtocolConfig? snapshot, SegmentRange range,
        long offset, int length, ReadOnlySpan<byte> detail)
    {
        if (!range.Ended || range.Verified != range.Bytes ||
            snapshot is not { Category: ProtocolCategory.Binary, ParserKind: ParserKind.Auto, UsesSegments: true } ||
            snapshot.TotalFrameLength != length || snapshot.Segments.Any(s => s.Type == SegmentType.LengthField))
            return false;

        using var file = source.Open(RawRecordingReader.SegmentName(range.Segment));
        file.Position = offset;
        var bytes = new byte[checked((int)(range.Verified - offset))];
        file.ReadExactly(bytes);
        var parser = new ConfigurableBinaryParser(snapshot);
        parser.Feed(bytes, 0, bytes.Length, range.LastUtc!.Value);
        parser.TryParse(out _);
        var first = parser.Records.Drain().FirstOrDefault();
        return parser.Records.DroppedCount == 0 && first is { Outcome: ParseOutcome.Rejected } &&
            first.ByteCount == length && detail.SequenceEqual(Encoding.UTF8.GetBytes(first.Detail));
    }

    private void ReadFrames(RawEnd? end, long start, ProtocolConfig? snapshot)
    {
        void Fail(long at, string reason)
        {
            _frameError = $"帧索引位置 {at}，{reason}。原文仍按块核验。";
            Problem(_frameError);
        }
        if (Size("frames.idx") < 0) { Fail(0, "索引缺失"); return; }
        using var input = source.Open("frames.idx");
        if (!Header(input, "MSF1")) { Fail(0, "索引头或会话编号无效"); return; }
        long ordinal = 0, acceptedEnd = 0, segment = 0, preceding = 0;
        var row = new byte[65536];
        var utf8 = new UTF8Encoding(false, true);
        while (input.Position < input.Length)
        {
            ct.ThrowIfCancellationRequested();
            long at = input.Position;
            if (input.Length - at < 40) { Fail(at, "行未写完"); return; }
            input.ReadExactly(row.AsSpan(0, 8));
            int size = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(4));
            if (size is < 40 or > 65536 || size > input.Length - at) { Fail(at, "长度无效"); return; }
            input.ReadExactly(row.AsSpan(8, size - 8));
            if (!RawIndex.Verified(row.AsSpan(0, size))) { Fail(at, "CRC32 不符"); return; }
            var kind = (RawFrameKind)BinaryPrimitives.ReadInt32LittleEndian(row);
            long number = BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(8));
            long offset = BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(16));
            long index = BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(24));
            int length = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(32));
            if (!Enum.IsDefined(kind) || number < segment || !_segments.TryGetValue(number, out var range)
                || length <= 0 || offset < 0 || offset >= range.Verified ||
                index != (kind == RawFrameKind.Accepted ? ordinal + 1 : 0))
            { Fail(at, "类型、段号、范围或接纳次序无效"); return; }
            if (length > range.Verified - offset)
            {
                if (kind != RawFrameKind.Rejected ||
                    !ReproducesEarlyRejection(snapshot, range, offset, length, row.AsSpan(36, size - 40)))
                { Fail(at, "帧范围越过已核验原文"); return; }
                length = checked((int)(range.Verified - offset));
            }
            while (segment < number)
            {
                if (_segments.TryGetValue(segment, out var previous)) preceding += previous.Bytes;
                segment++;
            }
            if (kind == RawFrameKind.Accepted)
            {
                if (preceding + offset < acceptedEnd) { Fail(at, "接纳范围重叠"); return; }
                ordinal++;
                acceptedEnd = preceding + offset + length;
            }
            try
            {
                var detail = row.AsSpan(36, size - 40);
                if (_frameCount >= start && _frames.Count < OfflineRestoreEngine.PageSize)
                    _frames.Add(new(kind, number, offset, length, index, utf8.GetString(detail)));
                else utf8.GetCharCount(detail);
            }
            catch (DecoderFallbackException) { Fail(at, "说明编码无效"); return; }
            _frameCount++;
        }
        if (end != null && (end.Accepted != ordinal || end.AcceptedEnd != acceptedEnd))
            Fail(input.Position, "接纳总数或最后接纳位置不符");
    }
}
