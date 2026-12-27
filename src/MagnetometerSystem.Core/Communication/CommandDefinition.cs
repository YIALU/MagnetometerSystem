using System.Globalization;
using System.Text.RegularExpressions;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Communication;

/// <summary>
/// 核对命令定义本身：内容是否完整、枚举值是否有定义。JSON 里的枚举可以写成任意数字，
/// 反序列化不检查；不核对就会少发校验字节，或按错误的字节序发送。
/// </summary>
public static class CommandDefinition
{
    /// <summary>
    /// 命令不能使用的原因；没有问题时为 null。
    /// </summary>
    /// <param name="command">要核对的命令。</param>
    /// <param name="complete">
    /// 导入时为 true：空壳命令，以及名称、模板等写成 null 的都不接受（说明、预期应答和参数名称除外）。
    /// 发送时为 false：名称等为 null 不影响发出的字节，不因此拦住已保存的命令；可选项的标签和数值只在选中时核对
    /// （见 <see cref="CommandFrameBuilder.ResolveEnumValue"/>），没有选中的不影响。
    /// </param>
    public static string? FindProblem(DeviceCommand? command, bool complete)
    {
        if (command is null) return "命令内容为空（null）";
        var owner = $"命令“{command.Name}”的 ";
        if (complete && string.IsNullOrWhiteSpace(command.Name) && string.IsNullOrWhiteSpace(command.Template)
            && string.IsNullOrWhiteSpace(command.FrameHeader) && string.IsNullOrWhiteSpace(command.FrameTail) && command.Parameters is null or { Count: 0 })
            return "有一条命令没有名称和内容";
        if (complete && MissingText((nameof(command.Id), command.Id), (nameof(command.Name), command.Name), (nameof(command.Template), command.Template),
                (nameof(command.FrameHeader), command.FrameHeader), (nameof(command.FrameTail), command.FrameTail)) is { } missing)
            return owner + missing;
        if ((Undefined(command.Encoding, nameof(command.Encoding)) ?? Undefined(command.Checksum, nameof(command.Checksum))) is { } undefined)
            return owner + undefined;
        if (command.Parameters is null) return owner + Missing(nameof(command.Parameters));
        for (int i = 0; i < command.Parameters.Count; i++)
        {
            var parameter = command.Parameters[i];
            var name = string.IsNullOrWhiteSpace(parameter?.Name) ? parameter?.Key : parameter.Name;
            if (FindProblem(parameter, command.Encoding, complete) is { } problem)
                return $"{owner}Parameters[{i}]{(string.IsNullOrWhiteSpace(name) ? "" : $"（{name}）")} 的 {problem}";
        }
        // 取值按键存放，键重复时后一个会盖掉前一个，发出的不是定义的内容。
        if (command.Parameters.GroupBy(p => p.Key).FirstOrDefault(g => g.Count() > 1) is { } repeated)
            return $"{owner}参数键“{repeated.Key}”重复";
        return null;
    }

    /// <summary>构帧前调用：命令定义有问题时抛出 <see cref="FormatException"/>，只拦住这一条命令。</summary>
    public static void ThrowIfInvalid(DeviceCommand command)
    {
        if (FindProblem(command, complete: false) is { } problem) throw new FormatException(problem);
    }

    private static string? FindProblem(CommandParameter? p, CommandEncoding encoding, bool complete)
    {
        if (p is null) return "内容为空（null）";
        if (p.Key is null) return Missing(nameof(p.Key));
        if (complete && p.DefaultValue is null) return Missing(nameof(p.DefaultValue));
        if ((Undefined(p.Type, nameof(p.Type)) ?? Undefined(p.Endian, nameof(p.Endian))) is { } undefined) return undefined;
        if (p.Min is { } min && !double.IsFinite(min) || p.Max is { } max && !double.IsFinite(max)) return "Min / Max 不是有限的数值";
        if (p.EnumOptions is null) return Missing(nameof(p.EnumOptions));
        if (p.EnumMap is null) return Missing(nameof(p.EnumMap));
        for (int i = 0; i < p.EnumOptions.Count; i++)
            if (p.EnumOptions[i] is null) return Missing($"{nameof(p.EnumOptions)}[{i}]");
        for (int i = 0; i < p.EnumMap.Count; i++)
            if (FindProblem(p, i, encoding, complete) is { } problem) return $"{nameof(p.EnumMap)}[{i}]{problem}";
        return null;
    }

    /// <summary>一个可选项，导入时：标签有效且唯一，数值明确写出。否则选中的内容会变成另一个合法的数值发出去。</summary>
    private static string? FindProblem(CommandParameter p, int index, CommandEncoding encoding, bool complete)
    {
        var choice = p.EnumMap[index];
        if (choice?.Label is null) return " 为空（null）";
        if (!complete) return null;
        if (string.IsNullOrWhiteSpace(choice.Label)) return " 的 Label 为空白";
        if (p.EnumMap.Count(c => c?.Label == choice.Label) > 1) return $" 的标签“{choice.Label}”重复";
        if (encoding == CommandEncoding.CtmbsRequest && p.Key == Ctmbs3X2000FrameBuilder.DeviceIdKey) return null; // 设备 ID 按标签原文发送
        if (choice.DeclaredValue is not { } value) return $"（{choice.Label}）没有写 Value";
        return encoding == CommandEncoding.CtmbsRequest && IsAnotherNumber(choice.Label, value) ? " 的" + AnotherNumber(choice.Label, value) : null;
    }

    /// <summary>
    /// 标签是数字，但与数值不相等。v0.6.46 及更早的版本发送 CTMBS 标签原文，并把没有写的数值存成 0，这时分不清要发哪一个。
    /// 数值相等只是写法不同（05、5.0）的不算；不是普通写法的（+5、5e+0）不在这里判断，选中发送时按 <see cref="FindUnusualNotation"/> 拦住。
    /// </summary>
    internal static bool IsAnotherNumber(string label, long value) =>
        IsNumber(label) && FindUnusualNotation(label) < 0 && !IsSameNumber(label, value);

    internal static bool IsNumber(string label) => double.TryParse(label, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    /// <summary>
    /// 文本与整数精确相等。只接受可选负号、数字、可选的全零小数（5、05、5.0、-3），不经过浮点或 decimal，
    /// 以免 1e-35 舍入成 0、4.999…9 舍入成 5。
    /// </summary>
    public static bool IsSameNumber(string text, long value) => IntegerNumber.Match(text) is { Success: true } match
        && long.TryParse(match.Groups[1].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && number == value;

    private static readonly Regex IntegerNumber = new(@"\A(-?[0-9]+)(\.0+)?\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// 普通写法的数字：可选负号、数字、可选小数部分（05、5.0、-3）。返回第一个不符合的字符的位置，全部符合时为 -1。
    /// </summary>
    internal static int FindUnusualNotation(string number)
    {
        int length = PlainNumber.Match(number).Length;
        return length == number.Length ? -1 : length;
    }

    private static readonly Regex PlainNumber = new(@"\A-?([0-9]+(\.[0-9]+)?)?", RegexOptions.CultureInvariant);

    /// <summary>说明文字里的“第几个字符”；看不见的字符写出名称。</summary>
    internal static string DescribeCharacter(string text, int index) => $"第 {index + 1} 个字符" + text[index] switch
    {
        '\r' => "回车（CR）",
        '\n' => "换行（LF）",
        '\t' => "制表符",
        ' ' => "空格",
        var c when char.IsControl(c) => $"（U+{(int)c:X4}）",
        var c => $"“{c}”",
    };

    internal static string AnotherNumber(string label, long value) => $"标签“{label}”是数字，却对应另一个数值 {value}，不能确定要发送哪一个";

    private static string? MissingText(params (string Field, string? Value)[] fields)
    {
        foreach (var (field, value) in fields)
            if (value is null) return Missing(field);
        return null;
    }

    private static string Missing(string field) => $"{field} 为空（null）";

    private static string? Undefined<T>(T value, string field) where T : struct, Enum => Enum.IsDefined(value) ? null
        : $"{field} 值 {value:D} 无法识别，可用值：{string.Join("、", Enum.GetNames<T>())}";
}
