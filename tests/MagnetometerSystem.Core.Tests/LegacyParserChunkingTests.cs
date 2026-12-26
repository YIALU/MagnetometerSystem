using System.Globalization;
using System.Text;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;

namespace MagnetometerSystem.Core.Tests;

/// <summary>旧解析器：同一字节流不论按 1 字节、1 KiB、16 KiB 还是整块送入，解析出的读数都相同，合法帧一条不丢。</summary>
public class LegacyParserChunkingTests
{
    private const int BufferSize = 131072;

    public static TheoryData<int> ChunkSizes => new() { 1, 1024, 16 * 1024, int.MaxValue };

    private static List<double[]> Run(IDataParser parser, byte[] stream, int chunk)
    {
        var values = new List<double[]>();
        for (int offset = 0, count; offset < stream.Length; offset += count)
        {
            count = Math.Min(chunk, stream.Length - offset);
            parser.Feed(stream, offset, count);
            while (parser.TryParse(out var reading)) values.Add(reading!.ChannelValues);
        }
        return values;
    }

    private static void AssertSequence(int count, List<double[]> actual, params double[] offsets)
    {
        Assert.Equal(count, actual.Count);
        for (int i = 0; i < count; i++) Assert.Equal(offsets.Select(o => i + o), actual[i]);
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    // ---- Ctmbs3X2000Parser ----

    private static byte[] CtmbsFrame(int i)
    {
        var payload = string.Create(CultureInfo.InvariantCulture,
            $" 120000 SC01 X122PWZK0000 07 4 3125 3124 3123 3129 {i}.25 {i}.5 {i}.75 {i}.125");
        int length = payload.Length + 2;
        while (length != payload.Length + length.ToString().Length) length = payload.Length + length.ToString().Length;
        return Ascii($"${length}\n{length}{payload}\nack\n");
    }

    [Theory]
    [MemberData(nameof(ChunkSizes))]
    public void Ctmbs_SameStreamGivesTheSameReadings(int chunk)
    {
        const int count = 4000;
        var stream = new List<byte>();
        for (int i = 0; i < count; i++)
        {
            if (i % 500 == 100) stream.AddRange(Ascii("$ack\nX122PWZK0000"));   // 命令响应与仪器 ID
            if (i % 500 == 200) stream.AddRange(CtmbsFrame(i)[..40]);           // 截断的帧
            stream.AddRange(CtmbsFrame(i));
        }
        Assert.True(stream.Count > 2 * BufferSize);

        var parser = new Ctmbs3X2000Parser(ProtocolConfig.CreateCtmbs3X2000());
        AssertSequence(count, Run(parser, [.. stream], chunk), 0.25, 0.5, 0.75, 0.125);
        Assert.Equal(count / 500, parser.RejectedFrameCount);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(16 * 1024)]
    [InlineData(int.MaxValue)]
    public void Ctmbs_UnterminatedResponseLongerThanTheBuffer_IsRejectedOnce(int chunk)
    {
        byte[] stream = [.. CtmbsFrame(0), .. Ascii("$" + new string('a', 2 * BufferSize)), .. CtmbsFrame(1), .. CtmbsFrame(2)];
        var parser = new Ctmbs3X2000Parser(ProtocolConfig.CreateCtmbs3X2000());
        AssertSequence(3, Run(parser, stream, chunk), 0.25, 0.5, 0.75, 0.125);
        Assert.Equal(1, parser.RejectedFrameCount);
    }

    // ---- AsciiLineParser ----

    private static byte[] AsciiStream(int count)
    {
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            if (i % 100 == 10) text.Append("\r\n");
            if (i % 100 == 20) text.Append("# comment 1,2,3\r\n");
            if (i % 100 == 30) text.Append("abc,def,ghi\r\n");
            text.Append(CultureInfo.InvariantCulture, $"{i}.25,{i}.5,{i}.75\r\n");
        }
        return Ascii(text.ToString());
    }

    [Theory]
    [InlineData(500, 1)]
    [InlineData(500, 1024)]
    [InlineData(500, int.MaxValue)]      // 整块小于缓冲区：空行、注释和无效行不能挡住后面的行
    [InlineData(20_000, 1)]
    [InlineData(20_000, 1024)]
    [InlineData(20_000, 16 * 1024)]
    [InlineData(20_000, int.MaxValue)]
    public void AsciiLine_SameStreamGivesTheSameReadings(int count, int chunk) =>
        AssertSequence(count, Run(new AsciiLineParser(), AsciiStream(count), chunk), 0.25, 0.5, 0.75);

    [Theory]
    [InlineData(1024)]
    [InlineData(16 * 1024)]
    [InlineData(int.MaxValue)]
    public void AsciiLine_OversizedLineIsDroppedWhole(int chunk)
    {
        // 超长行的末尾本身像一条合法行：不能被当成新的一行。
        byte[] stream = [.. Ascii("0,0\n"), .. Ascii(new string('9', 2 * BufferSize) + " 777,888\n"), .. Ascii("1,1\n2,2\n")];
        AssertSequence(3, Run(new AsciiLineParser(), stream, chunk), 0, 0);
    }

    // ---- BinaryFrameParser ----

    private static byte[] BinaryFrame(params float[] values)
    {
        byte[] body = [0xAA, 0x55, (byte)(values.Length * 4), .. values.SelectMany(v => BitConverter.GetBytes(v))];
        return [.. body, body.Aggregate((byte)0, (x, b) => (byte)(x ^ b)), 0x0D];
    }

    [Theory]
    [InlineData(500, 1)]
    [InlineData(500, 1024)]
    [InlineData(500, int.MaxValue)]      // 整块小于缓冲区：坏帧不能挡住后面的帧
    [InlineData(20_000, 1)]
    [InlineData(20_000, 1024)]
    [InlineData(20_000, 16 * 1024)]
    [InlineData(20_000, int.MaxValue)]
    public void Binary_SameStreamGivesTheSameReadings(int count, int chunk)
    {
        var stream = new List<byte>();
        for (int i = 0; i < count; i++)
        {
            if (i % 100 == 10) stream.AddRange(new byte[] { 1, 2, 3 });
            if (i % 100 is 20 or 30)
            {
                var broken = BinaryFrame(1, 2, 3);
                broken[i % 100 == 20 ? ^2 : ^1] ^= 0xFF;                       // 坏校验 / 坏帧尾
                stream.AddRange(broken);
            }
            stream.AddRange(BinaryFrame(i + 0.25f, i + 0.5f, i + 0.75f));
        }
        AssertSequence(count, Run(new BinaryFrameParser(), [.. stream], chunk), 0.25, 0.5, 0.75);
    }
}
