using System.Numerics;

namespace MagnetometerSystem.Core.Calibration;

/// <summary>传感器的敏感轴及正负方向。</summary>
public enum ProbeAxis { PlusX, MinusX, PlusY, MinusY, PlusZ, MinusZ }

/// <summary>
/// “头”和“侧标”分别对应传感器的哪个轴，以及传感器坐标系的手性。由用户设定，不从读数猜测。
/// 第三轴的方向由手性决定，设反时转动提示的方向也会相反。
/// </summary>
public sealed class ProbeAxes
{
    private readonly Vector3 _head, _side, _third;

    private ProbeAxes(ProbeAxis head, ProbeAxis side, bool leftHanded)
    {
        _head = Unit(head);
        _side = Unit(side);
        // 按分量计算的叉积在左手系中与物理方向相反。
        _third = Vector3.Cross(_head, _side) * (leftHanded ? -1 : 1);
    }

    /// <summary>有一项没有设定，或两项选了同一个轴时返回 null。</summary>
    public static ProbeAxes? Create(ProbeAxis? head, ProbeAxis? side, bool leftHanded) =>
        head is { } h && side is { } s && AxisIndex(h) != AxisIndex(s) ? new ProbeAxes(h, s, leftHanded) : null;

    /// <summary>
    /// 假定探头按 <paramref name="face"/> 摆放并朝向 0°，把传感器读数换算成世界坐标中的磁场方向（单位向量）。
    /// 探头实际朝向 θ 时，结果的水平方位比真实磁场少 θ：探头顺时针转，磁场在探头坐标系里反向转。
    /// </summary>
    internal Vector3 ToWorld(Vector3 direction, int face)
    {
        var (head, side) = ManualPoses.At(face, 0);
        return Vector3.Dot(direction, _head) * head + Vector3.Dot(direction, _side) * side
            + Vector3.Dot(direction, _third) * Vector3.Cross(head, side);
    }

    private static int AxisIndex(ProbeAxis axis) => (int)axis / 2;

    private static Vector3 Unit(ProbeAxis axis)
    {
        var unit = AxisIndex(axis) switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
        return (int)axis % 2 == 0 ? unit : -unit;
    }
}
