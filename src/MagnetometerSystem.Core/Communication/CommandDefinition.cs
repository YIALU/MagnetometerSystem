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
    /// 导入时为 true：任何内容写成 null 都不接受。发送时为 false：名称、说明等为 null 不影响发出的字节，不因此拦住已保存的命令。
    /// </param>
    public static string? FindProblem(DeviceCommand? command, bool complete)
    {
        if (command is null) return "命令内容为空（null）";
        var owner = $"命令“{command.Name}”的 ";
        if (complete && MissingText((nameof(command.Id), command.Id), (nameof(command.Name), command.Name), (nameof(command.Description), command.Description),
                (nameof(command.Template), command.Template), (nameof(command.ExpectedResponse), command.ExpectedResponse),
                (nameof(command.FrameHeader), command.FrameHeader), (nameof(command.FrameTail), command.FrameTail)) is { } missing)
            return owner + missing;
        if ((Undefined(command.Encoding, nameof(command.Encoding)) ?? Undefined(command.Checksum, nameof(command.Checksum))) is { } undefined)
            return owner + undefined;
        if (command.Parameters is null) return owner + Missing(nameof(command.Parameters));
        for (int i = 0; i < command.Parameters.Count; i++)
        {
            var parameter = command.Parameters[i];
            if (FindProblem(parameter, complete) is { } problem)
                return $"{owner}Parameters[{i}]{(string.IsNullOrEmpty(parameter?.Name) ? "" : $"（{parameter.Name}）")} 的 {problem}";
        }
        return null;
    }

    /// <summary>构帧前调用：命令定义有问题时抛出 <see cref="FormatException"/>，只拦住这一条命令。</summary>
    public static void ThrowIfInvalid(DeviceCommand command)
    {
        if (FindProblem(command, complete: false) is { } problem) throw new FormatException(problem);
    }

    private static string? FindProblem(CommandParameter? p, bool complete)
    {
        if (p is null) return "内容为空（null）";
        if (p.Key is null) return Missing(nameof(p.Key));
        if (complete && MissingText((nameof(p.Name), p.Name), (nameof(p.DefaultValue), p.DefaultValue)) is { } missing) return missing;
        if ((Undefined(p.Type, nameof(p.Type)) ?? Undefined(p.Endian, nameof(p.Endian))) is { } undefined) return undefined;
        if (p.EnumOptions is null) return Missing(nameof(p.EnumOptions));
        if (p.EnumMap is null) return Missing(nameof(p.EnumMap));
        for (int i = 0; i < p.EnumOptions.Count; i++)
            if (p.EnumOptions[i] is null) return Missing($"{nameof(p.EnumOptions)}[{i}]");
        for (int i = 0; i < p.EnumMap.Count; i++)
            if (p.EnumMap[i]?.Label is null) return Missing($"{nameof(p.EnumMap)}[{i}]");
        return null;
    }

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
