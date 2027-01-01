using System.Text.Json.Serialization;
using MagnetometerSystem.Core.Calibration;

namespace MagnetometerSystem.Core.Models;

/// <summary>和第一组内参成套保存。R 按行存储，t 与参考场均使用拟合单位，验收值明确为 nT。</summary>
public sealed record JointAlignment(
    OrthogonalityParams Second, double[] Rotation, double[] Translation, double ReferenceField,
    int TotalCount, int ValidCount, [property: JsonRequired] double MaximumNt)
{
    public const double LimitNt = 40;

    internal void Validate(OrthogonalityParams first)
    {
        if (Second == null || Second.Joint != null)
            throw new ArgumentException("联合参数必须包含一组独立的第二探头内参。");
        Second.ValidateUnit(first.Unit);
        Second.Validate();
        if (!double.IsFinite(ReferenceField) || ReferenceField <= 0 ||
            (TotalCount != OrthogonalityCalculator.ManualPointTarget && TotalCount < OrthogonalityCalculator.DefaultMinSampleCount) ||
            ValidCount != TotalCount ||
            ValidCount != first.SampleCount || ValidCount != Second.SampleCount ||
            !double.IsFinite(MaximumNt) || MaximumNt < 0 || MaximumNt >= LimitNt)
            throw new ArgumentException("联合参数缺少有效参考场或未通过全批一致性检查，请复测。");
        ValidateTransform();
    }

    private void ValidateTransform()
    {
        if (Translation is not { Length: 3 } || Translation.Any(t => !double.IsFinite(t)) ||
            Rotation is not { Length: 9 } || Rotation.Any(r => !double.IsFinite(r)))
            throw new ArgumentException("联合对齐需要有限的 3×3 旋转矩阵和三维平移向量。");
        // 同时检查正交性和行列式，排除缩放、剪切和镜像。
        const double tolerance = 1e-8;
        var r = Rotation;
        for (int i = 0; i < 3; i++)
        for (int j = 0; j <= i; j++)
        {
            double dot = 0;
            for (int k = 0; k < 3; k++) dot += r[3 * i + k] * r[3 * j + k];
            if (!double.IsFinite(dot) || Math.Abs(dot - (i == j ? 1 : 0)) > tolerance)
                throw new ArgumentException("联合对齐旋转矩阵不正交。");
        }
        var det = r[0] * (r[4] * r[8] - r[5] * r[7]) - r[1] * (r[3] * r[8] - r[5] * r[6])
            + r[2] * (r[3] * r[7] - r[4] * r[6]);
        if (Math.Abs(det - 1) > tolerance)
            throw new ArgumentException("联合对齐旋转矩阵的行列式必须为 +1。");
    }

    /// <summary>仅对已做内参校正的探头 2 施加 R·h₂ + t。拟合时也用于计算尚未验收的逐点差。</summary>
    public double[] Apply(double[] correctedSecond)
    {
        ValidateTransform();
        if (correctedSecond is not { Length: 3 } || correctedSecond.Any(v => !double.IsFinite(v)))
            throw new ArgumentException("联合对齐输入必须为三个有限数值。");
        var aligned = new double[3];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++) aligned[i] += Rotation[3 * i + j] * correctedSecond[j];
            aligned[i] += Translation[i];
            if (!double.IsFinite(aligned[i])) throw new ArithmeticException("联合对齐结果超出有限数值范围。");
        }
        return aligned;
    }
}
