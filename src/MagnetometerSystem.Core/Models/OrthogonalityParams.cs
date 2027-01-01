using MathNet.Numerics.LinearAlgebra;

namespace MagnetometerSystem.Core.Models;

/// <summary>由取样时实际选择的 XYZ 列确定。只记录能跨布局识别的身份，不保存列号。</summary>
public enum FittedProbe { Single, Probe1, Probe2, Manual }

/// <summary>
/// 正交度校正参数
/// </summary>
public class OrthogonalityParams
{
    /// <summary>配置 ID</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>配置名称</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>旧配置未记录探头身份时为 null。Manual 表示自动识别不可靠，应用时需指定通道。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FittedProbe? Probe { get; set; }

    /// <summary>联合拟合时随第一组保存的探头 2 内参和刚体对齐；独立配置保持为空。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JointAlignment? Joint { get; set; }

    /// <summary>配置库仅供识别损坏记录的占位项。不可应用、导出或回写。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LoadError { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string ProfileDisplayName => LoadError != null ? $"[联合损坏] {Name}" : Joint == null ? Name : $"[联合] {Name}";

    /// <summary>为采集、保存或批量任务复制数组及两组参数。只允许一层联合关系，避免错误配置导致循环复制。</summary>
    public OrthogonalityParams CopyForCorrection()
    {
        var copy = (OrthogonalityParams)MemberwiseClone();
        copy.Unit = CanonicalUnit(Unit);
        copy.Offset = Offset?.ToArray() ?? [];
        copy.CompensationMatrix = CompensationMatrix?.ToArray() ?? [];
        if (Joint is { } joint)
            copy.Joint = joint with
            {
                Rotation = joint.Rotation?.ToArray() ?? [],
                Translation = joint.Translation?.ToArray() ?? [],
                Second = joint.Second is { Joint: null } second ? second.CopyForCorrection() : null!
            };
        return copy;
    }

    /// <summary>拟合输入、偏移和输出的磁场单位；空表示旧配置单位未知，不能直接用于改正。</summary>
    public string Unit { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    public string UnitDisplay => CanonicalUnit(Unit) is { Length: > 0 } unit ? unit : "未知";

    public static string CanonicalUnit(string? unit) => unit?.Trim() switch
    {
        "nT" => "nT", "uT" or "µT" or "μT" => "uT", "mT" => "mT", "T" => "T", _ => ""
    };

    /// <summary>应用前要求输入与拟合单位一致；此方法不隐式换算数值。</summary>
    public void ValidateUnit(string? inputUnit)
    {
        if (LoadError != null) throw new ArgumentException(LoadError);
        var profileUnit = CanonicalUnit(Unit);
        var sourceUnit = CanonicalUnit(inputUnit);
        if (profileUnit.Length == 0)
            throw new ArgumentException("改正配置的拟合单位未知，请使用单位明确的配置重新拟合。");
        if (sourceUnit.Length == 0)
            throw new ArgumentException("待改正通道的磁场单位未知，无法安全应用改正。");
        if (profileUnit != sourceUnit)
            throw new ArgumentException($"改正配置单位 {profileUnit} 与通道单位 {sourceUnit} 不一致；请使用相同单位的配置。");
    }

    /// <summary>关联传感器序列号</summary>
    public string? SensorSerial { get; set; }

    /// <summary>创建时间</summary>
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>偏移向量 [Ox, Oy, Oz]</summary>
    public double[] Offset { get; set; } = [0, 0, 0];

    /// <summary>
    /// 3x3 补偿矩阵（行优先存储，共 9 个元素）
    /// [m00, m01, m02, m10, m11, m12, m20, m21, m22]
    /// </summary>
    public double[] CompensationMatrix { get; set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    /// <summary>残差均值</summary>
    public double? ResidualMean { get; set; }

    /// <summary>残差标准差</summary>
    public double? ResidualStd { get; set; }

    /// <summary>用于拟合的样本数</summary>
    public int? SampleCount { get; set; }

    /// <summary>备注</summary>
    public string? Notes { get; set; }

    /// <summary>
    /// 获取 MathNet 矩阵形式的补偿矩阵
    /// </summary>
    public Matrix<double> GetMatrix()
    {
        Validate();
        return Matrix<double>.Build.DenseOfRowMajor(3, 3, CompensationMatrix);
    }

    /// <summary>
    /// 获取 MathNet 向量形式的偏移
    /// </summary>
    public Vector<double> GetOffsetVector()
    {
        Validate();
        return Vector<double>.Build.DenseOfArray(Offset);
    }

    /// <summary>
    /// 对原始三轴数据应用正交度校正
    /// corrected = M * (raw - offset)
    /// </summary>
    public double[] Apply(double x, double y, double z)
    {
        Validate();
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
            throw new ArgumentException("正交度输入必须是有限数值。");
        var raw = Vector<double>.Build.DenseOfArray([x, y, z]);
        var offset = Vector<double>.Build.DenseOfArray(Offset);
        var matrix = Matrix<double>.Build.DenseOfRowMajor(3, 3, CompensationMatrix);
        var corrected = matrix * (raw - offset);
        var result = corrected.ToArray();
        if (result.Any(v => !double.IsFinite(v)))
            throw new ArithmeticException("正交度结果超出有限数值范围。");
        return result;
    }

    /// <summary>拒绝缺失、非有限或不可逆参数，避免把无效改正结果送入显示或存储。</summary>
    public void Validate()
    {
        if (LoadError != null) throw new ArgumentException(LoadError);
        if (Offset is not { Length: 3 } || CompensationMatrix is not { Length: 9 })
            throw new ArgumentException("正交度参数必须包含 3 个偏移量和 9 个矩阵元素。");
        if (Offset.Any(v => !double.IsFinite(v)) || CompensationMatrix.Any(v => !double.IsFinite(v)))
            throw new ArgumentException("正交度参数不能包含 NaN 或无穷大。");
        var scale = CompensationMatrix.Max(Math.Abs);
        if (scale == 0)
            throw new ArgumentException("正交度补偿矩阵不可逆。");
        var m = CompensationMatrix.Select(v => v / scale).ToArray();
        var determinant = m[0] * (m[4] * m[8] - m[5] * m[7])
            - m[1] * (m[3] * m[8] - m[5] * m[6])
            + m[2] * (m[3] * m[7] - m[4] * m[6]);
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-12)
            throw new ArgumentException("正交度补偿矩阵不可逆或病态。");
        Joint?.Validate(this);
    }
}
