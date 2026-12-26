using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>采集中数据库被其他程序占用时，实时保存最多等多久、最多在内存里留多少。任一到顶就停止采集并保留数据待重试。</summary>
/// <param name="Wait">一个批次从第一次遇到占用起的等待时间。</param>
/// <param name="PendingBytes">全部待写读数的估算内存；只在等待数据库时检查。</param>
internal sealed record StorageBusyLimits(TimeSpan Wait, long PendingBytes)
{
    /// <summary>
    /// 60 秒、128 MB。21 通道每条约 300 字节（含校正前后两份时约 500 字节）：100 Hz 等满 60 秒约 2–3 MB，1000 Hz 约 18–30 MB，
    /// 都是时间先到；约 4.5 kHz 以上才会先到内存上限。
    /// </summary>
    public static StorageBusyLimits Default { get; } = new(TimeSpan.FromSeconds(60), 128L * 1024 * 1024);

    /// <summary>一条读数在 64 位进程中的大约占用：对象与列表引用约 110 字节，每个数组 24 字节加每个值 8 字节。</summary>
    public static long EstimateBytes(MagnetometerReading reading) => 110 + ArrayBytes(reading.ChannelValues) + ArrayBytes(reading.OriginalChannelValues);

    private static long ArrayBytes(double[]? values) => values is null ? 0 : 24 + 8L * values.Length;
}
