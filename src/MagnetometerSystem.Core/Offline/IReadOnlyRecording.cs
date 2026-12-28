using MagnetometerSystem.Core.Acquisition;

namespace MagnetometerSystem.Core.Offline;

/// <summary>同步消费一块，返回后缓存可复用。控制项不提供给解析器。</summary>
public readonly record struct RecordingBlock(long Segment, long Sequence, long Offset, DateTime ReceivedUtc,
    long ElapsedTicks, byte[] Buffer, int Count);

public readonly record struct RestoreProgress(string Phase, long Current, long Total);

public sealed record RecordingClockJump(long Segment, long Offset, DateTime AtUtc, long AdjustmentTicks)
{
    public string Description => $"第 {Segment} 段，偏移 {Offset}  ·  {AtUtc:O}  ·  时钟调整 {TimeSpan.FromTicks(AdjustmentTicks):c}";
}

public sealed record SegmentRange(long Segment, long Bytes, long Verified, long Unindexed,
    long Checkpoint, long LastSequence, DateTime? LastUtc, bool Ended)
{
    public long Uncertain => Bytes - Verified - Unindexed;
    public string Ranges => $"第 {Segment} 段  ·  已核验 [0, {Verified})" +
        (Ended ? "" : "  ·  缺少段尾") +
        (Unindexed > 0 ? $"  ·  未索引 [{Verified}, {Bytes})，时间未知" : "") +
        (Uncertain > 0 ? $"  ·  无法确认 [{Verified}, {Bytes})" : "");
}

public sealed record RecordingReport(string Fingerprint, Guid? SessionId, string OriginalState, string? TimeRule,
    IReadOnlyList<SegmentRange> Segments, long MissingBytes, IReadOnlyList<string> Problems, string? FrameError,
    IReadOnlyList<RawFrame> OriginalFrames, long FrameCount, long? Received, long? Accepted, long? Saved,
    IReadOnlyList<RecordingClockJump> ClockJumps, long ClockJumpCount)
{
    public long TotalBytes => Segments.Sum(s => s.Bytes);
    public long VerifiedBytes => Segments.Sum(s => s.Verified);
    public long UnindexedBytes => Segments.Sum(s => s.Unindexed);
    public long UncertainBytes => Segments.Sum(s => s.Uncertain);
    public bool Complete => OriginalState == "完整" && Problems.Count == 0;
    public string State => Complete ? "完整" : OriginalState == "未收到数据" && TotalBytes == 0
        ? "未收到数据" : OriginalState is "未完成" or "recording" ? "未正常结束" : "不完整";
}

public interface IReadOnlyRecording
{
    RecordingReport Scan(Action<RecordingBlock>? consume = null, CancellationToken ct = default,
        IProgress<RestoreProgress>? progress = null, long frameStart = 0);
}
