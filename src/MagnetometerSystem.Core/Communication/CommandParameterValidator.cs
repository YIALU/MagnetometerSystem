using System.Globalization;
using System.Numerics;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Communication;

/// <summary>
/// 构帧前按命令定义核对参数：类型、枚举候选、有限性和声明的 Min / Max。预览与发送共用构帧入口，
/// 非法值统一以 <see cref="FormatException"/> 拒绝，信息写明参数名和允许范围。
/// 没有声明范围时只受数据类型本身限制，不另加范围。
/// </summary>
internal static class CommandParameterValidator
{
    /// <param name="input">界面或调用方给出的值（带 EnumMap 时可以是显示名）。</param>
    /// <param name="sent">实际参与构帧的值。</param>
    /// <param name="asText">值会原样进入文本命令：不允许数字两侧带空白。</param>
    public static void Validate(CommandParameter p, string input, string sent, bool asText)
    {
        if (p.EnumMap.Count > 0)
        {
            if (!p.EnumMap.Any(c => c.Label == input || c.Value.ToString(CultureInfo.InvariantCulture) == input))
                throw Error(p, input, "不在可选项中", "可选：" + string.Join("、", p.EnumMap.Select(c => c.Label)));
        }
        else if (p.Type == CommandParameterType.Enum && p.EnumOptions.Count > 0)
        {
            if (!p.EnumOptions.Contains(input))
                throw Error(p, input, "不在可选项中", "可选：" + string.Join("、", p.EnumOptions));
            // 定义里写明的文字选项（如 AUTO）没有大小可比；数字选项仍按下面的声明范围核对。
            if (!double.TryParse(sent, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return;
        }

        switch (p.Type)
        {
            case CommandParameterType.String:
            case CommandParameterType.Enum:
                // 文本参数没有声明范围时任意内容都合法；声明了 Min / Max 就只能是范围内的数字。
                if (p.Min.HasValue || p.Max.HasValue) CheckNumber(p, input, sent, asText);
                break;

            case CommandParameterType.Double:
            case CommandParameterType.Float32:
            case CommandParameterType.Float64:
                CheckNumber(p, input, sent, asText);
                break;

            case CommandParameterType.Int:
                // 文本命令里的“整数”没有位宽；二进制帧按 I32 编码。
                if (asText) CheckInteger(p, input, sent, asText, null, null);
                else CheckInteger(p, input, sent, asText, int.MinValue, int.MaxValue);
                break;
            case CommandParameterType.U8: CheckInteger(p, input, sent, asText, byte.MinValue, byte.MaxValue); break;
            case CommandParameterType.U16: CheckInteger(p, input, sent, asText, ushort.MinValue, ushort.MaxValue); break;
            case CommandParameterType.U32: CheckInteger(p, input, sent, asText, uint.MinValue, uint.MaxValue); break;
            case CommandParameterType.I8: CheckInteger(p, input, sent, asText, sbyte.MinValue, sbyte.MaxValue); break;
            case CommandParameterType.I16: CheckInteger(p, input, sent, asText, short.MinValue, short.MaxValue); break;
            case CommandParameterType.I32: CheckInteger(p, input, sent, asText, int.MinValue, int.MaxValue); break;

            case CommandParameterType.HexBytes:
                var digits = sent.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray();
                var expected = p.ByteLength is { } length ? $"期望 {length} 字节的 HEX" : "应为成对的 HEX 字符";
                if (digits.Length % 2 != 0 || !digits.All(char.IsAsciiHexDigit))
                    throw Error(p, input, "不是有效的 HEX 字节串", expected);
                if (p.ByteLength.HasValue && digits.Length / 2 != p.ByteLength.Value)
                    throw Error(p, input, "长度不符", $"期望 {p.ByteLength} 字节，实际 {digits.Length / 2}");
                break;

            default:
                throw Error(p, input, "无法核对", $"参数类型 {p.Type} 无法识别");
        }
    }

    private static void CheckNumber(CommandParameter p, string input, string sent, bool asText)
    {
        var style = asText ? NumberStyles.Float & ~(NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite) : NumberStyles.Float;
        var range = RangeText(p, null, null) ?? "有限数值";
        // Float32 另按单精度核对，1e39 这类值编码后会变成无穷。范围按输入值比较，避免单精度舍入误拒边界值。
        if (!double.TryParse(sent, style, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)
            || (p.Type == CommandParameterType.Float32 && !float.IsFinite((float)value)))
            throw Error(p, input, "不是有效的有限数值", "允许范围：" + range);
        if (value < p.Min || value > p.Max)
            throw Error(p, input, "超出范围", "允许范围：" + range);
    }

    private static void CheckInteger(CommandParameter p, string input, string sent, bool asText, BigInteger? typeMin, BigInteger? typeMax)
    {
        var style = asText ? NumberStyles.AllowLeadingSign : NumberStyles.Integer;
        var range = RangeText(p, typeMin, typeMax) ?? "整数";
        if (!BigInteger.TryParse(sent, style, CultureInfo.InvariantCulture, out var value))
            throw Error(p, input, "不是有效的整数", "允许范围：" + range);
        if (value < typeMin || value > typeMax || (double)value < p.Min || (double)value > p.Max)
            throw Error(p, input, "超出范围", "允许范围：" + range);
    }

    /// <summary>类型范围与声明范围取较窄的一侧；两侧都没有时返回 null。</summary>
    private static string? RangeText(CommandParameter p, BigInteger? typeMin, BigInteger? typeMax)
    {
        var low = p.Min is { } min && !(typeMin is { } tMin && (double)tMin > min) ? Text(min) : typeMin?.ToString(CultureInfo.InvariantCulture);
        var high = p.Max is { } max && !(typeMax is { } tMax && (double)tMax < max) ? Text(max) : typeMax?.ToString(CultureInfo.InvariantCulture);
        return (low, high) switch
        {
            (null, null) => null,
            (_, null) => $"不小于 {low}",
            (null, _) => $"不大于 {high}",
            _ => $"{low} ~ {high}",
        };
    }

    private static string Text(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static FormatException Error(CommandParameter p, string input, string reason, string allowed)
    {
        var name = string.IsNullOrWhiteSpace(p.Name) ? p.Key : p.Name;
        var shown = input.Length > 40 ? input[..40] + "…" : input;
        return new FormatException($"参数“{name}”的值“{shown}”{reason}；{allowed}");
    }
}
