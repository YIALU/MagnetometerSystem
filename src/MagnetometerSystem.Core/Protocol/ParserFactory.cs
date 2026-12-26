using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.Core.Protocol;

/// <summary>
/// 协议解析器工厂：根据 ProtocolConfig 创建对应的解析器
/// </summary>
public static class ParserFactory
{
    /// <summary>
    /// 根据 ProtocolConfig 创建解析器（推荐方式）
    /// </summary>
    /// <param name="clock">采集时传入共用的采集时钟；不传时用系统时间（试解析等不保存读数的场合）</param>
    public static IDataParser Create(ProtocolConfig config, AcquisitionClock? clock = null)
    {
        // 显式指定的专用解析器优先于 Category 分发（固有协议帧格式无法用可配置解析器表达时）
        if (config.ParserKind != ParserKind.Auto)
        {
            return config.ParserKind switch
            {
                ParserKind.Ctmbs3X2000 => new Ctmbs3X2000Parser(config, clock),
                _ => new ConfigurableAsciiParser(config, clock),
            };
        }

        return config.Category switch
        {
            ProtocolCategory.Ascii => new ConfigurableAsciiParser(config, clock),
            ProtocolCategory.Binary => new ConfigurableBinaryParser(config, clock),
            _ => new ConfigurableAsciiParser(config, clock)
        };
    }

    /// <summary>
    /// 简单工厂：根据协议类型名称创建解析器（向后兼容）
    /// </summary>
    public static IDataParser Create(string protocolType, int expectedChannels = 0, AcquisitionClock? clock = null)
    {
        return protocolType.ToUpperInvariant() switch
        {
            "ASCII_CSV" => new AsciiLineParser(expectedChannels, [','], clock: clock),
            "ASCII_SPACE" => new AsciiLineParser(expectedChannels, [' ', '\t'], clock: clock),
            "ASCII_AUTO" => new AsciiLineParser(expectedChannels, clock: clock),
            "BINARY_FLOAT" => new BinaryFrameParser(useDouble: false, clock: clock),
            "BINARY_DOUBLE" => new BinaryFrameParser(useDouble: true, clock: clock),
            _ => new AsciiLineParser(expectedChannels, clock: clock)
        };
    }
}
