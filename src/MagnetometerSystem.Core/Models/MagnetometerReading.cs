namespace MagnetometerSystem.Core.Models;

/// <summary>
/// 磁力仪数据读数（通用模型，适用于所有传感器类型）
/// </summary>
public class MagnetometerReading
{
    /// <summary>数据库自增 ID</summary>
    public long Id { get; set; }

    /// <summary>时间戳</summary>
    public DateTime Timestamp { get; set; }

    private DateTime? _timestampUtc;

    /// <summary>
    /// 时间戳对应的 UTC 时刻。存储层直接取自记录，未设置时由 <see cref="Timestamp"/> 换算。
    /// 排序和经过时间用它；Timestamp 可能是本地钟面时间，夏令时切换时会跳变或回退，只用于显示。
    /// </summary>
    public DateTime TimestampUtc { get => _timestampUtc ?? Timestamp.ToUniversalTime(); set => _timestampUtc = value; }

    /// <summary>采集会话 ID</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>传感器类型</summary>
    public SensorType SensorType { get; set; }

    /// <summary>
    /// 各通道值 (nT)
    /// 单轴: [B]
    /// 三轴: [X, Y, Z]
    /// 双三轴: [X1, Y1, Z1, X2, Y2, Z2]
    /// 质子: [Total]
    /// </summary>
    public double[] ChannelValues { get; set; } = [];

    /// <summary>原始通道值（校正前），仅在应用校正时保存</summary>
    public double[]? OriginalChannelValues { get; set; }

    /// <summary>是否已做传感器校准（偏移+增益）</summary>
    public bool IsCalibrated { get; set; }

    /// <summary>是否已做正交度校正</summary>
    public bool IsOrthogonalityCorrected { get; set; }

    /// <summary>实时帧首字节在同一总线的接收位置，从 0 起算。仅用于内存中的采集边界判断。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long ReceiveOffset { get; internal set; }

    /// <summary>创建不共享通道数组的副本，供存储和可选处理消费者独立使用。</summary>
    public MagnetometerReading DeepClone() => new()
    {
        Id = Id,
        ReceiveOffset = ReceiveOffset,
        Timestamp = Timestamp,
        _timestampUtc = _timestampUtc,
        SessionId = SessionId,
        SensorType = SensorType,
        ChannelValues = (double[])ChannelValues.Clone(),
        OriginalChannelValues = OriginalChannelValues is null ? null : (double[])OriginalChannelValues.Clone(),
        IsCalibrated = IsCalibrated,
        IsOrthogonalityCorrected = IsOrthogonalityCorrected,
    };
}
