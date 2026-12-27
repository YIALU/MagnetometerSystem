using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.Core.Acquisition;

public sealed record RawSession(string Id, string Name, DateTime StartedUtc, string ProtocolJson, double SampleRate,
    string TimeRule = "host-receipt-v1");

public enum RawFrameKind { Accepted = 1, Rejected, Skipped, Partial, NotAccepted }
public readonly record struct RawFrame(RawFrameKind Kind, long Segment, long Offset, int Length, long Ordinal, string Detail);

public enum RawSpaceLevel { Normal, Low, Critical }

public sealed record RawProgress(string Directory, long Written = 0, long Flushed = 0, long SegmentBytes = 0,
    long FreeBytes = 0, string? Warning = null, bool Complete = false, RawSpaceLevel SpaceLevel = RawSpaceLevel.Normal,
    long LastSequence = 0, long Segment = 0, long FileBytes = 0, long FlushedSequence = 0,
    string? MediaWarning = null, string? ManifestWarning = null, bool FrameIndexPending = false,
    bool FrameIndexFailed = false, bool FrameIndexRepaired = false);

public sealed record RawEnd(long Received, long Accepted, long Saved, long AcceptedEnd, string Reason, AcquisitionFault? Fault);

/// <summary>文件写入是接收队列的唯一消费者。解析任务只读已经发布的连续前缀。</summary>
public interface IRawRecording : IBlockRecorder
{
    RawProgress Progress { get; }
    void ClockChanged(ClockJump jump);
    ValueTask AppendBatchAsync(IReadOnlyList<ReceivedBlock> blocks);
    ValueTask CheckpointAsync();
    void EndWriting();
    IAsyncEnumerable<ReceivedBlock> ReadPublishedAsync();
    void IndexFrame(RawFrame frame);
    Task CloseAsync(RawEnd end);
    Task RetryCloseAsync(long saved);
}

public sealed class RawRecordingException(string message, Exception? inner = null, bool duringFlush = false,
    long? frameIndexOffset = null)
    : IOException(message, inner)
{
    public bool DuringFlush { get; } = duringFlush;
    public long? FrameIndexOffset { get; } = frameIndexOffset;
}
