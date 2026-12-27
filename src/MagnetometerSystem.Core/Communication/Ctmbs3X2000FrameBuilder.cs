using System.Text;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Communication;

/// <summary>
/// CTMBS-3-X2000 请求帧构建器。
/// 构造 GET /&lt;len&gt;+&lt;deviceId&gt;+&lt;mnemonic&gt;[+&lt;param&gt;...] /http/1.1，
/// &lt;len&gt; 为自参考长度（整串字节数等于长度值自身）。
/// 算法依据《Windows 与 Linux 板通信协议》§3.1 请求帧 + §3.3 自参考长度。
/// </summary>
public static class Ctmbs3X2000FrameBuilder
{
    /// <summary>设备 ID 参数的键。它是文本：有下拉选项时也按选项原文发送，不转换成数值。</summary>
    internal const string DeviceIdKey = "deviceId";

    private const string EnvelopePrefix = "GET /";
    private const string EnvelopeSuffix = " /http/1.1";

    /// <summary>
    /// 渲染请求帧文本（不含行终止符），供预览与日志。参数不符合定义时抛出 <see cref="FormatException"/>。
    /// </summary>
    public static string RenderRequest(DeviceCommand cmd, IReadOnlyDictionary<string, string> paramValues)
    {
        CommandDefinition.ThrowIfInvalid(cmd);
        var deviceId = ResolveDeviceId(cmd, paramValues);
        foreach (var p in cmd.Parameters)
        {
            var value = ResolveValue(p, paramValues);
            CommandParameterValidator.Validate(p, value, ResolveSelected(p, value), asText: true);
        }
        var inner = CheckField("参数“设备ID”", deviceId) + "+" + CheckField("命令字", cmd.Template ?? "");
        foreach (var p in cmd.Parameters.Where(p => p.Key != DeviceIdKey))
            inner += "+" + CheckField($"参数“{NameOf(p)}”", ResolveSelected(p, ResolveValue(p, paramValues)));

        var len = SolveSelfReferentialLength(inner);
        var content = len + "+" + inner;
        return EnvelopePrefix + content + EnvelopeSuffix;
    }

    /// <summary>
    /// 构造最终发送字节：帧文本 + （AppendNewline 时追加 \n）。
    /// 选用 LF：对端为嵌入式 Linux 板，协议以"文本行"为单位读取。
    /// </summary>
    public static byte[] BuildRequestBytes(DeviceCommand cmd, IReadOnlyDictionary<string, string> paramValues)
    {
        var text = RenderRequest(cmd, paramValues);
        if (cmd.AppendNewline) text += "\n";
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// 请求是一行文本，各段用 + 分隔（协议 §3.1）：任何一段里含 +、CR、LF 都会改变请求结构，抛出 <see cref="FormatException"/>。
    /// </summary>
    private static string CheckField(string field, string text)
    {
        int index = text.AsSpan().IndexOfAny('+', '\r', '\n');
        return index < 0 ? text : throw new FormatException(
            $"{field}的{CommandDefinition.DescribeCharacter(text, index)}不能出现在 CTMBS 请求的一个字段里："
            + (text[index] == '+' ? "+ 是各段的分隔符，请把后面的内容写成单独的参数" : "请求只能是一行"));
    }

    // ---- 参数解析 ----

    private static string ResolveDeviceId(DeviceCommand cmd, IReadOnlyDictionary<string, string> paramValues)
    {
        var def = cmd.Parameters.FirstOrDefault(p => p.Key == DeviceIdKey)
            ?? throw new InvalidOperationException(
                $"CTMBS 请求缺少 deviceId 参数（命令 '{cmd.Name}' 需定义 Key=deviceId 的参数）");

        var raw = ResolveValue(def, paramValues);
        if (string.IsNullOrEmpty(raw))
            throw new InvalidOperationException(
                $"CTMBS 请求的 deviceId 为空（命令 '{cmd.Name}'）");
        return raw;
    }

    /// <summary>
    /// 选中内容实际发送的文本。设备 ID 原样发送；标签是文字时发对应的数值；标签本身是数字时发标签原文（05、5.0 的写法不变，
    /// 与 v0.6.46 及更早的版本相同），但它与对应的数值不相等，或不是普通写法（+5、5e+0、带空白或换行）时抛出 <see cref="FormatException"/>。
    /// </summary>
    public static string ResolveSelected(CommandParameter p, string value)
    {
        if (p.Key == DeviceIdKey) return value;
        var resolved = CommandFrameBuilder.ResolveEnumValue(p, value);
        if (resolved == value || !CommandDefinition.IsNumber(value)) return resolved;
        var number = long.Parse(resolved, System.Globalization.CultureInfo.InvariantCulture); // 与标签不同，一定来自 EnumChoice.Value
        if (CommandDefinition.IsAnotherNumber(value, number))
            throw new FormatException($"参数“{NameOf(p)}”的{CommandDefinition.AnotherNumber(value, number)}");
        int unusual = CommandDefinition.FindUnusualNotation(value);
        return unusual < 0 ? value : throw new FormatException(
            $"参数“{NameOf(p)}”的数字标签按原文发送，只能写成 5、05、5.0、-3 这样，{CommandDefinition.DescribeCharacter(value, unusual)}不能发送");
    }

    private static string NameOf(CommandParameter p) => string.IsNullOrWhiteSpace(p.Name) ? p.Key : p.Name;

    /// <summary>取参数运行时值，缺失时回落到默认值（与 CommandFrameBuilder 一致）。</summary>
    private static string ResolveValue(CommandParameter p, IReadOnlyDictionary<string, string> paramValues)
    {
        if (paramValues.TryGetValue(p.Key, out var v) && !string.IsNullOrEmpty(v))
            return v;
        return p.DefaultValue ?? "";
    }

    // ---- 自参考长度（§3.3） ----

    /// <summary>
    /// 求 L 使 len("L" + "+" + inner) == L，
    /// 等价于 L = len(inner) + 1（'+' 分隔符） + digits(L)。
    /// 迭代至多 ~3 次收敛；为防病态输入设上限 16 次后抛异常。
    /// </summary>
    internal static int SolveSelfReferentialLength(string inner)
    {
        // 先按 1 位估：L = len(inner) + 1（'+'） + 1（位数）
        int innerBytes = Encoding.UTF8.GetByteCount(inner);
        int len = innerBytes + 2;
        for (int guard = 0; guard < 16; guard++)
        {
            int digits = len.ToString().Length;
            int computed = innerBytes + 1 + digits;
            if (computed == len)
                return len;
            len = computed;
        }
        throw new InvalidOperationException("自参考长度未收敛（输入异常）");
    }
}
