using System.Numerics;

namespace MagnetometerSystem.Core.Calibration;

/// <summary>手动 48 点的一个面（格子的一行）：探头这样摆好后，绕竖直方向转 8 个方向。</summary>
/// <param name="Index">行号（从 0 开始）。</param>
/// <param name="Name">面的名称，例如“头朝上”。</param>
/// <param name="How">怎么摆，以及哪个部位对准当前方向。</param>
/// <param name="Change">从上一行换到这一行的动作。</param>
public sealed record ManualPoseFace(int Index, string Name, string How, string Change)
{
    public int FirstNumber => Index * ManualPoses.HeadingCount + 1;
    public int LastNumber => FirstNumber + ManualPoses.HeadingCount - 1;
}

/// <summary>
/// 手动 48 点的固定姿态：6 个面 × 8 个方向，与打印版指导图的行列顺序一致。
/// 点号在代码中从 0 开始，界面显示加 1。世界坐标 x 向右、y 向远处、z 向上；0° 指向远处，俯视顺时针为正。
/// </summary>
public static class ManualPoses
{
    public const int HeadingCount = 8;
    public const double HeadingStep = 45;
    public const int Count = 6 * HeadingCount;

    public static IReadOnlyList<ManualPoseFace> Faces { get; } =
    [
        new(0, "头朝上", "竖直放，侧标对准箭头", "从这里开始"),
        new(1, "头朝下", "竖直放，侧标对准箭头", "上下翻过来"),
        new(2, "侧标朝上", "横放，头对准箭头，侧标在上", "放倒，侧标转到上面"),
        new(3, "侧标朝右", "横放，顺着头看，侧标在右", "滚 90°，侧标到右边"),
        new(4, "侧标朝下", "横放，头对准箭头，侧标在下", "再滚 90°，侧标到下面"),
        new(5, "侧标朝左", "横放，顺着头看，侧标在左", "再滚 90°，侧标到左边"),
    ];

    /// <summary>点所在的面（行号）。</summary>
    public static int FaceOf(int point) => point / HeadingCount;

    /// <summary>点的名义方向：列号 × 45°。</summary>
    public static double HeadingOf(int point) => point % HeadingCount * HeadingStep;

    /// <summary>水平方向的单位向量：0° 指向远处，俯视顺时针为正。</summary>
    public static Vector3 Direction(double heading)
    {
        double a = heading * Math.PI / 180;
        return new Vector3((float)Math.Sin(a), (float)Math.Cos(a), 0);
    }

    /// <summary>某个面朝向 <paramref name="heading"/> 时，“头”和“侧标”在世界坐标中的方向。</summary>
    public static (Vector3 Head, Vector3 Side) At(int face, double heading)
    {
        var h = Direction(heading);
        var right = Vector3.Cross(h, Vector3.UnitZ);   // 顺着 h 看时的右手方向
        return face switch
        {
            0 => (Vector3.UnitZ, h),
            1 => (-Vector3.UnitZ, h),
            2 => (h, Vector3.UnitZ),
            3 => (h, right),
            4 => (h, -Vector3.UnitZ),
            5 => (h, -right),
            _ => throw new ArgumentOutOfRangeException(nameof(face)),
        };
    }

    /// <summary>
    /// 从 <paramref name="from"/> 面（还没有记录过时为 null）换到 <paramref name="to"/> 面怎么做；同一面返回 null。
    /// “再滚 90°”之类的动作只在从上一行过来时成立，其他顺序只说目标面。
    /// </summary>
    public static string? DescribeFaceChange(int? from, int to)
    {
        if (from == to) return null;
        return to == (from ?? -1) + 1 ? Faces[to].Change : $"摆成“{Faces[to].Name}”";
    }

    /// <summary><paramref name="after"/> 之后（到末尾后从头继续）第一个未记录的点；全部已记录时返回 null。</summary>
    public static int? NextUnrecorded(IReadOnlyCollection<int> recorded, int? after)
    {
        for (int i = 1; i <= Count; i++)
        {
            int point = ((after ?? -1) + i) % Count;
            if (!recorded.Contains(point)) return point;
        }
        return null;
    }

    /// <summary>逐一列出未完成的面和各差几点。</summary>
    public static string DescribeMissing(IReadOnlyCollection<int> recorded)
    {
        var parts = Faces.Select(f => (Face: f, Missing: HeadingCount - RecordedOn(f, recorded))).Where(x => x.Missing > 0)
            .Select(x => $"{Label(x.Face)}差 {x.Missing} 点").ToArray();
        return parts.Length == 0 ? $"{Faces.Count} 个面都已采满" : "未完成：" + string.Join("；", parts);
    }

    /// <summary>一个点都没有记录的面；没有这样的面时返回 null。</summary>
    public static string? DescribeUntouchedFaces(IReadOnlyCollection<int> recorded)
    {
        var faces = Faces.Where(f => RecordedOn(f, recorded) == 0).Select(Label).ToArray();
        return faces.Length == 0 ? null : "整面没转：" + string.Join("、", faces);
    }

    private static int RecordedOn(ManualPoseFace face, IReadOnlyCollection<int> recorded) => recorded.Count(p => FaceOf(p) == face.Index);

    private static string Label(ManualPoseFace face) => $"{face.Name}（第 {face.FirstNumber}–{face.LastNumber} 点）";
}
