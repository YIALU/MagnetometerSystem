using System.Text;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;

namespace MagnetometerSystem.Core.Tests;

/// <summary>每个内置预设的正常数据：任意拆块下数值、顺序不变，拒收为零。</summary>
public class BuiltInPresetRegressionTests
{
    public static IEnumerable<object[]> Presets() =>
        new[] { "ascii3", "ascii6", "binaryDouble", "binaryFloat", "cct5", "zdz21", "zdz6", "ctmbs", "dualDoubleJson" }
            .Select(name => new object[] { name });

    private static ProtocolConfig Create(string name) => name switch
    {
        "ascii3" => ProtocolConfig.CreateDefaultAsciiTriaxial(),
        "ascii6" => ProtocolConfig.CreateDefaultAsciiDualTriaxial(),
        "binaryDouble" => ProtocolConfig.CreateDefaultBinaryTriaxial(),
        "binaryFloat" => ProtocolConfig.CreateDefaultBinaryTriaxialSegments(),
        "cct5" => ProtocolConfig.CreateCct5Gradiometer(),
        "zdz21" => ProtocolConfig.CreateZdzC08(),
        "zdz6" => ProtocolConfig.CreateZdzC08MagneticOnly(),
        "ctmbs" => ProtocolConfig.CreateCtmbs3X2000(),
        _ => ProtocolConfig.FromJson(File.ReadAllText(ShippedProtocolPath()))!,
    };

    private static string ShippedProtocolPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "MagnetometerSystem.App", "Protocols", "双三轴_Binary_Double_XOR.json");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("找不到随软件发布的协议 JSON");
    }

    /// <summary>按段布局编码一帧；值不经过被测解析器。</summary>
    private static byte[] Encode(ProtocolConfig config, double[] values)
    {
        if (config.ParserKind == ParserKind.Ctmbs3X2000)
        {
            var payload = " 120000 SC01 X122PWZK0000 07 4 3125 3124 3123 3129 "
                + string.Join(" ", values.Select(v => v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)));
            int length = payload.Length + 2;
            return Encoding.ASCII.GetBytes($"${length}\n{length}{payload}\nack\n");
        }
        if (config.Category == ProtocolCategory.Ascii)
            return Encoding.ASCII.GetBytes(string.Join(",", values.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "\r\n");

        config.ComputeSegmentOffsets();
        var frame = new List<byte>();
        foreach (var segment in config.Segments)
        {
            switch (segment.Type)
            {
                case SegmentType.LengthField:
                    frame.Add((byte)config.Segments.Where(s => s.Type == SegmentType.DataField).Sum(s => s.ByteCount));
                    break;
                case SegmentType.DataField:
                    frame.AddRange(segment.DataType == FieldDataType.Double
                        ? BitConverter.GetBytes(values[segment.ChannelIndex])
                        : BitConverter.GetBytes((float)values[segment.ChannelIndex]));
                    break;
                case SegmentType.Checksum:
                    var covered = frame.Skip(config.Segments[segment.ChecksumStartIndex].ComputedOffset).ToArray();
                    if (segment.ChecksumAlgorithm == ChecksumAlgorithm.CRC16)
                    {
                        ushort crc = Crc16.Compute(covered, segment.Crc16Variant);
                        frame.AddRange(segment.ChecksumBigEndian ? [(byte)(crc >> 8), (byte)crc] : new[] { (byte)crc, (byte)(crc >> 8) });
                    }
                    else frame.Add(covered.Aggregate((byte)0, (a, b) => (byte)(a ^ b)));
                    break;
                default:
                    frame.AddRange(string.IsNullOrEmpty(segment.FixedHexValue)
                        ? new byte[segment.ByteCount] : ProtocolConfig.HexToBytes(segment.FixedHexValue));
                    break;
            }
        }
        return frame.ToArray();
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void NormalStream_IsUnchangedForAnyChunking(string name)
    {
        var config = Create(name);
        config.Validate();
        int channels = config.DerivedChannelCount;
        // 含零值、负值与小数，均可被 float 与两位小数文本精确表示。
        var expected = Enumerable.Range(0, 5)
            .Select(f => Enumerable.Range(0, channels).Select(c => f == 2 ? 0d : (c % 2 == 0 ? 1 : -1) * (f * 100 + c + 0.25)).ToArray())
            .ToArray();
        var stream = expected.SelectMany(v => Encode(config, v)).ToArray();
        foreach (var chunk in new[] { 1, 7, 64, stream.Length })
        {
            var parser = ParserFactory.Create(config);
            var actual = new List<double[]>();
            for (int offset = 0; offset < stream.Length; offset += chunk)
            {
                parser.Feed(stream, offset, Math.Min(chunk, stream.Length - offset));
                while (parser.TryParse(out var reading)) actual.Add(reading!.ChannelValues);
            }
            Assert.Equal(expected, actual);
            Assert.Equal(0, ((IParserDiagnostics)parser).RejectedFrameCount);
        }
    }
}
