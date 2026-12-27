namespace MagnetometerSystem.Core.Acquisition;

public enum AcquisitionFaultSource { Recording, Database, Connection, ReceiveBacklog, Processing }

/// <summary>
/// 故障发生时的快照。段号和块号从 1 开始，尚未收包时为 0。
/// 记录与积压故障的 ByteOffset 是首个失败块在本次会话中的起点（从零开始）。
/// 帧索引故障另记 FrameIndexOffset（待补批次在 frames.idx 中的起点），不与原文字节位置混用。
/// 连接和数据库故障记下当时的接收进度；数据库另用会话 ID 和接纳、提交数定位待写范围。
/// </summary>
public sealed record AcquisitionFault(AcquisitionFaultSource Source, string Reason, string? Location,
    long Segment, long BlockSequence, long ByteOffset, long AcceptedReadings, long SavedReadings,
    long? FrameIndexOffset = null);
