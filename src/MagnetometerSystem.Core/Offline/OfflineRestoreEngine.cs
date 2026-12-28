using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Core.Sensors;

namespace MagnetometerSystem.Core.Offline;

public interface IByteRange
{
    long Segment { get; }
    long Offset { get; }
    int Length { get; }
}

public sealed record RestoreReading(long Ordinal, DateTime TimestampUtc, double[] Values, DateTime ReceivedUtc,
    long ElapsedTicks, DateTime? DeviceUtc, long Segment, long BlockSequence, long Offset, int Length) : IByteRange;

public sealed record RestoreDiagnostic(string Kind, string Reason, long Segment, long BlockSequence,
    long Offset, int Length) : IByteRange;

public sealed record RestoreResult(RecordingReport Report, string ProtocolJson, IReadOnlyList<RestoreReading> Rows,
    IReadOnlyList<RestoreDiagnostic> Diagnostics, long Valid, long Rejected, long Skipped, long Partial);

/// <summary>每次重算使用独立协议和解析器。只交付源端核验通过的块，不接触实时分发和存储。</summary>
public sealed class OfflineRestoreEngine
{
    public const int PageSize = 200;
    private readonly record struct Stamp(long End, long Sequence, DateTime Utc, long Elapsed);
    private readonly Queue<Stamp> _stamps = new();
    private readonly List<RestoreReading> _rows = [];
    private readonly List<RestoreDiagnostic> _diagnostics = [];
    private readonly Action<RestoreReading>? _write;
    private readonly CancellationToken _ct;
    private readonly long _start;
    private readonly IDataParser _parser;
    private readonly ParseRecordLog _records;
    private readonly ISensorAdapter _adapter;
    private long _segment, _end, _valid, _rejected, _skipped, _partial;

    private OfflineRestoreEngine(ProtocolConfig frozen, Action<RestoreReading>? write, long start, CancellationToken ct)
    {
        _write = write;
        _ct = ct;
        _start = start;
        _parser = ParserFactory.Create(frozen);
        _adapter = SensorAdapterFactory.Create(new SensorConfig
        {
            Type = SensorType.Generic, ProtocolType = frozen.Name,
            ChannelCountOverride = frozen.DerivedChannelCount,
            ChannelNamesOverride = frozen.DerivedChannelNames.ToArray(),
            ChannelUnitsOverride = frozen.DerivedChannelUnits.ToArray()
        });
        _records = ((IParserDiagnostics)_parser).Records ?? throw new InvalidDataException("解析器没有帧位置信息。");
        _records.OnDiscard = (kind, offset, length, reason) =>
        {
            _ct.ThrowIfCancellationRequested();
            if (length == 0) return;
            bool rejected = kind == ParseOutcome.Rejected;
            if (rejected) _rejected++;
            else _skipped++;
            Diagnose(rejected ? "拒收" : "跳过", reason, offset, length);
        };
    }

    public static RestoreResult Restore(IReadOnlyRecording source, ProtocolConfig protocol,
        Action<RestoreReading>? write = null, CancellationToken ct = default,
        IProgress<RestoreProgress>? progress = null, long start = 0)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        var frozen = ProtocolConfig.FromJson(protocol.ToJson()) ?? throw new InvalidDataException("协议无效。");
        frozen.Validate();
        string json = frozen.ToJson();
        var run = new OfflineRestoreEngine(frozen, write, start, ct);
        var report = source.Scan(run.Feed, ct, progress, start);
        ct.ThrowIfCancellationRequested();
        run.EndSegment(report.Segments.FirstOrDefault(s => s.Segment == run._segment) is { Ended: true });
        return new(report, json, run._rows, run._diagnostics, run._valid, run._rejected, run._skipped, run._partial);
    }

    private void Diagnose(string kind, string reason, long offset, int length)
    {
        if (_diagnostics.Count >= PageSize || _rejected + _skipped + _partial <= _start) return;
        // 固定长度二进制帧可能只到齐帧头和类型就已判错。候选帧长不能越过实际收到的末端。
        if (length > _end - offset)
        {
            length = checked((int)(_end - offset));
            reason += "（仅列出已收到的部分）";
        }
        // 拒收的候选区间可与下一帧重叠，不能因读取诊断而移动时间游标。
        var stamp = _stamps.First(s => s.End >= offset + length);
        _diagnostics.Add(new(kind, reason, _segment, stamp.Sequence, offset, length));
    }

    private void EndSegment(bool ended)
    {
        if (_segment == 0) return;
        long start = _parser.IncompleteFrameOffset;
        if (start < _end)
        {
            _partial++;
            Diagnose("残帧", ended ? "段尾残帧" : "核验中断，帧未收齐", start, checked((int)(_end - start)));
        }
        _parser.Reset();
        _stamps.Clear();
        _end = 0;
    }

    private void Feed(RecordingBlock block)
    {
        if (block.Segment != _segment)
        {
            EndSegment(true);
            _segment = block.Segment;
        }
        if (block.Offset != _end) throw new InvalidDataException("原始报文块不连续。");
        _end += block.Count;
        _stamps.Enqueue(new(_end, block.Sequence, block.ReceivedUtc, block.ElapsedTicks));
        _parser.Feed(block.Buffer, 0, block.Count, block.ReceivedUtc);
        while (_parser.TryParse(out var reading))
        {
            _ct.ThrowIfCancellationRequested();
            if (reading == null) continue;
            var raw = _adapter.Process(reading);
            long end = _parser.ConsumedBytes;
            int length = _records.AcceptedLength;
            while (_stamps.Peek().End < end) _stamps.Dequeue();
            var stamp = _stamps.Peek();
            _valid++;
            bool preview = _valid > _start && _rows.Count < PageSize;
            if (!preview && _write == null) continue;
            var result = new RestoreReading(_valid, raw.TimestampUtc, raw.ChannelValues, stamp.Utc, stamp.Elapsed,
                _parser is Ctmbs3X2000Parser ? raw.TimestampUtc : null, _segment, stamp.Sequence, end - length, length);
            if (preview) _rows.Add(result);
            _write?.Invoke(result);
        }
        while (_stamps.TryPeek(out var old) && old.End <= _parser.ConsumedBytes) _stamps.Dequeue();
    }
}
