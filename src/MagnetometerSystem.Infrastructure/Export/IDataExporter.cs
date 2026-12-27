using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Infrastructure.Export;

/// <summary>
/// 数据导出器接口
/// </summary>
public interface IDataExporter
{
    /// <summary>导出格式标识 (如 "CSV", "JSON", "MATLAB")</summary>
    string Format { get; }

    /// <summary>
    /// 将指定会话的数据导出到文件
    /// </summary>
    /// <param name="sessionId">会话 ID</param>
    /// <param name="filePath">输出文件路径</param>
    /// <param name="options">导出选项</param>
    /// <param name="progress">进度报告 (0.0 ~ 1.0)</param>
    /// <param name="ct">取消令牌</param>
    Task ExportAsync(
        string sessionId,
        string filePath,
        ExportOptions options,
        IProgress<double>? progress = null,
        CancellationToken ct = default);
}

/// <summary>
/// 导出选项
/// </summary>
public class ExportOptions
{
    public ExportDataSource Source { get; set; } = ExportDataSource.Raw;
    /// <summary>已保存的改正版本键；兼容旧记录的单配置 ID。</summary>
    public string? CorrectionProfileId { get; set; }
    public bool IncludeUnits { get; set; }
    /// <summary>null 保留 round-trip 全精度，否则使用指定小数位。</summary>
    public int? DecimalPlaces { get; set; }
    /// <summary>
    /// 要导出的通道索引。null 或空数组表示导出全部通道。
    /// 例如: [0, 2] 表示仅导出第 1 和第 3 通道
    /// </summary>
    public int[]? ChannelIndices { get; set; }

    /// <summary>起始时间（仅导出此时间之后的数据）</summary>
    public DateTime? StartTime { get; set; }

    /// <summary>结束时间（仅导出此时间之前的数据）</summary>
    public DateTime? EndTime { get; set; }

    /// <summary>
    /// 只导出这一批已经从该会话读出的原始读数，不再查询会话；null 表示按时间范围查询。
    /// 正在采集的会话在读出之后还会增加读数，改正和导出须用同一批。设置后忽略起止时间。
    /// </summary>
    public IReadOnlyList<MagnetometerReading>? Readings { get; set; }

    /// <summary>是否包含校准/正交度状态列</summary>
    public bool IncludeCalibratedData { get; set; }

    /// <summary>是否包含 CSV 头行</summary>
    public bool IncludeHeader { get; set; } = true;
}

public enum ExportDataSource { Raw, Corrected, RawAndCorrected }
