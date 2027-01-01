using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Protocol;

/// <summary>
/// 协议解析器接口：将原始字节流解析为 MagnetometerReading
/// </summary>
public interface IDataParser
{
    /// <summary>
    /// 向解析器输入原始字节数据，以调用时的采集时钟作为接收时间。
    /// </summary>
    void Feed(byte[] data, int offset, int count);

    /// <summary>
    /// 交付一块数据及其接收时间（UTC）。读数取帧末字节所在块的时间，
    /// 带设备时间的协议用它确定日期。
    /// </summary>
    void Feed(byte[] data, int offset, int count, DateTime receivedAtUtc);

    /// <summary>
    /// 本段已消费的字节数，包含丢弃的字节。TryParse 成功时为该帧末尾的后一字节偏移，从零起算。
    /// </summary>
    long ConsumedBytes { get; }

    /// <summary>仅在 TryParse 成功时读取。当前帧字节数，不含此前跳过的噪声或坏帧。未提供时返回 0。</summary>
    int ParsedFrameLength => 0;

    /// <summary>段尾未完成帧的起点。允许解析器排除紧跟上一帧的配对行尾字节。</summary>
    long IncompleteFrameOffset => ConsumedBytes;

    /// <summary>
    /// 尝试从缓冲区解析出一条完整读数。
    /// 返回 true 表示成功解析出一条，reading 为结果；
    /// 返回 false 表示缓冲区数据不足，需要继续 Feed。
    /// 可循环调用直到返回 false，以一次性取出所有已缓冲的完整帧。
    /// </summary>
    bool TryParse(out MagnetometerReading? reading);

    /// <summary>
    /// 开始新段，清空残帧和字节位置，保留本次会话的时间顺序与累计诊断。新会话使用新解析器。
    /// </summary>
    void Reset();
}
