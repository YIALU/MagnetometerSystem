using System.Text;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;

namespace MagnetometerSystem.Core.Tests;

/// <summary>Issue #35 的 04、06、07、08 与 Issue #36 的 11、12。</summary>
public class ProtocolParsingRegressionTests
{
    private static List<double[]> Drain(IDataParser parser)
    {
        var values = new List<double[]>();
        while (parser.TryParse(out var reading)) values.Add(reading!.ChannelValues);
        return values;
    }

    private static List<double[]> FeedInChunks(IDataParser parser, byte[] stream, int chunk)
    {
        var values = new List<double[]>();
        for (int offset = 0; offset < stream.Length; offset += chunk)
        {
            parser.Feed(stream, offset, Math.Min(chunk, stream.Length - offset));
            values.AddRange(Drain(parser));
        }
        return values;
    }

    private static byte[] Hex(string hex) => ProtocolConfig.HexToBytes(hex);

    // ---- 04 固定列空字段 ----

    private static ConfigurableAsciiParser AsciiParser(string delimiter)
    {
        var config = ProtocolConfig.CreateDefaultAsciiTriaxial();
        config.AsciiDelimiter = delimiter;
        return new ConfigurableAsciiParser(config);
    }

    [Theory]
    [InlineData("\t", "1\t\t3\t4", 1)]
    [InlineData("\t", "\t2\t3\t4", 0)]
    [InlineData("\t", "1\t2\t", 2)]
    [InlineData("\t", "1\t \t3\t4", 1)]
    [InlineData("", "1,,3,4", 1)]
    [InlineData("", ",2,3,4", 0)]
    [InlineData("", "1,2,", 2)]
    [InlineData("", "1, ,3,4", 1)]
    [InlineData(",", "1,,3,4", 1)]
    [InlineData(",", ",2,3,4", 0)]
    [InlineData(",", "1,2,", 2)]
    public void MissingRequiredColumn_IsRejectedWithColumnNumber_AndNextFrameIsAccepted(string delimiter, string line, int column)
    {
        var parser = AsciiParser(delimiter);
        var separator = delimiter == "\t" ? "\t" : ",";
        var bytes = Encoding.ASCII.GetBytes($"{line}\r\n{string.Join(separator, 7, 8, 9, 10)}\r\n");
        parser.Feed(bytes, 0, bytes.Length);

        Assert.Equal([7d, 8d, 9d], Assert.Single(Drain(parser)));
        Assert.Equal(1, parser.RejectedFrameCount);
        Assert.Contains($"列号 {column} 为空", parser.LastError);
        Assert.Contains($"列号 {column} 为空", parser.Records.Drain()[0].Detail);
    }

    [Theory]
    [InlineData("\t", "1\t2\t3\t\t5")]     // 空的是未映射的列
    [InlineData("\t", "1\t2\t3\t")]
    [InlineData("\t", " 1\t 2\t 3 ")]
    [InlineData("", "1,2,3,,5")]
    [InlineData("", "1,2,3,")]
    [InlineData("", "1, 2,  3")]
    [InlineData("", "1 , 2\t,3")]
    [InlineData("", "1,2 3")]                // 旧行为：逗号与空白混用时各算一个分隔
    [InlineData("", "  1   2    3  ")]
    [InlineData("", "1\t\t2\t3")]            // 未指明 Tab 时按普通空白分词
    [InlineData("", "\t1 \t 2 3")]
    [InlineData(" ", "1    2  3")]
    [InlineData(" ", "   1 2 3   ")]
    [InlineData(" \t", "1 \t 2\t\t3")]
    public void CompleteRow_KeepsColumnsAligned(string delimiter, string line)
    {
        var parser = AsciiParser(delimiter);
        var bytes = Encoding.ASCII.GetBytes(line + "\n");
        parser.Feed(bytes, 0, bytes.Length);
        Assert.Equal([1d, 2d, 3d], Assert.Single(Drain(parser)));
        Assert.Equal(0, parser.RejectedFrameCount);
    }

    // ---- 06 大帧与拆块 ----

    private const int MaxFrame = 131072;

    private static ProtocolConfig LargeFrameConfig(int frameLength)
    {
        var config = new ProtocolConfig
        {
            Category = ProtocolCategory.Binary,
            Segments =
            [
                new() { Type = SegmentType.Header, Name = "帧头", ByteCount = 2, FixedHexValue = "AA55" },
                new() { Type = SegmentType.DataField, Name = "序号", ByteCount = 2, DataType = FieldDataType.UInt16 },
                new() { Type = SegmentType.Padding, Name = "数据", ByteCount = frameLength - 5 },
                new() { Type = SegmentType.Tail, Name = "帧尾", ByteCount = 1, FixedHexValue = "0D" },
            ],
        };
        config.Validate();
        return config;
    }

    private static byte[] LargeFrames(int frameLength, int count, int noise)
    {
        var stream = new byte[noise + frameLength * count];
        Array.Fill(stream, (byte)0x11, 0, noise);
        for (int i = 0; i < count; i++)
        {
            int start = noise + i * frameLength;
            stream[start] = 0xAA;
            stream[start + 1] = 0x55;
            stream[start + 2] = (byte)(i + 1);
            stream[start + frameLength - 1] = 0x0D;
        }
        return stream;
    }

    [Theory]
    [InlineData(125_000, 0, 1024)]
    [InlineData(125_000, 0, 16 * 1024)]
    [InlineData(125_000, 0, 65_536)]
    [InlineData(125_000, 0, int.MaxValue)]
    [InlineData(125_000, 777, 16 * 1024)]
    [InlineData(MaxFrame, 0, 1000)]
    [InlineData(MaxFrame, 0, 16 * 1024)]
    [InlineData(MaxFrame, 777, 16 * 1024)]
    [InlineData(MaxFrame, 777, 777)]         // 噪声单独成块
    [InlineData(MaxFrame, 777, 200_000)]     // 单块大于最大帧
    [InlineData(MaxFrame, 777, int.MaxValue)]
    public void LargeFrames_ProduceSameReadingsForAnyChunking(int frameLength, int noise, int chunk)
    {
        var stream = LargeFrames(frameLength, 3, noise);
        var parser = new ConfigurableBinaryParser(LargeFrameConfig(frameLength));
        var values = FeedInChunks(parser, stream, Math.Min(chunk, stream.Length));
        Assert.Equal([1d, 2d, 3d], values.Select(v => v[0]));
        Assert.Equal(0, parser.RejectedFrameCount);
        Assert.Null(parser.LastError);
    }

    [Fact]
    public void SmallFramesWithNoise_ProduceSameReadingsAndCountForAnyChunking()
    {
        var config = ProtocolConfig.CreateDefaultBinaryTriaxialSegments();
        byte[] frame = [0xAA, 0x55, 12, 0, 0, 0x80, 0x3F, 0, 0, 0, 0x40, 0, 0, 0x40, 0x40, 0, 0x0D];
        for (int i = 0; i < 15; i++) frame[15] ^= frame[i];
        byte[] stream = [0x11, 0x22, 0xAA, .. frame, .. frame, 0x33, .. frame];
        for (int chunk = 1; chunk <= stream.Length; chunk++)
        {
            var parser = new ConfigurableBinaryParser(config);
            var values = FeedInChunks(parser, stream, chunk);
            Assert.Equal(3, values.Count);
            Assert.All(values, v => Assert.Equal([1d, 2d, 3d], v));
            Assert.Equal(1, parser.RejectedFrameCount);   // 开头的残余不计，两帧之间的 0x33 计一次
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndlessInvalidData_StaysBoundedAndIsReported(bool drain)
    {
        var parser = new ConfigurableBinaryParser(LargeFrameConfig(125_000));
        var junk = new byte[16 * 1024];
        Array.Fill(junk, (byte)0x11);
        // 只计本线程的分配：缓冲增长必然计入，且不受并行运行的其他测试影响。
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; i++)          // 64 MiB
        {
            parser.Feed(junk, 0, junk.Length);
            if (drain) Assert.False(parser.TryParse(out _));
        }
        long growth = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(growth < 2 * 1024 * 1024, $"累计分配 {growth} 字节");
        Assert.True(parser.RejectedFrameCount > 0);   // 一直找不到帧头仍要有诊断
        Assert.NotNull(parser.LastError);

        var good = LargeFrames(125_000, 1, 0);
        while (parser.TryParse(out _)) { }
        Assert.Equal([1d], Assert.Single(FeedInChunks(parser, good, 16 * 1024)));
    }

    // ---- 噪声计数：按“一段”计，与拆块方式无关 ----

    /// <summary>逐字节、整块和若干组随机拆块（固定种子）。</summary>
    private static IEnumerable<int[]> Splits(int length)
    {
        yield return Enumerable.Repeat(1, length).ToArray();
        yield return [length];
        for (int seed = 0; seed < 20; seed++)
        {
            var random = new Random(seed);
            var sizes = new List<int>();
            for (int left = length; left > 0; left -= sizes[^1]) sizes.Add(Math.Min(left, random.Next(1, 40)));
            yield return sizes.ToArray();
        }
    }

    private static void AssertForAnySplit(Func<ConfigurableBinaryParser> create, byte[] stream, double[] expected, int rejected, string? error)
    {
        foreach (var sizes in Splits(stream.Length))
        {
            var parser = create();
            var values = new List<double[]>();
            int offset = 0;
            foreach (var size in sizes)
            {
                parser.Feed(stream, offset, size);
                offset += size;
                values.AddRange(Drain(parser));
            }
            Assert.Equal(expected, values.Select(v => v[0]));
            Assert.Equal(rejected, parser.RejectedFrameCount);
            if (error == null) Assert.Null(parser.LastError);
            else Assert.Contains(error, parser.LastError);
        }
    }

    private static ConfigurableBinaryParser Cct5Parser() => new(ProtocolConfig.CreateCct5Gradiometer());
    private static byte[] Good(float x1) => Cct5Frame(0xA1, 0x24, 1, x1);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FrameWithDamagedHeaderBetweenGoodFrames_IsCountedOnce(int damagedByte)
    {
        var lost = Good(2);
        lost[damagedByte] ^= 0x01;
        AssertForAnySplit(Cct5Parser, [.. Good(1), .. lost, .. Good(3)], [1, 3], 1, "两帧之间");
    }

    [Theory]
    [InlineData(1, 1, "两帧之间")]
    [InlineData(1023, 1, "两帧之间")]
    [InlineData(1024, 2, "持续找不到帧头")]
    [InlineData(5000, 5, "持续找不到帧头")]
    public void NoiseRunAfterAcceptedFrame_IsCountedOnceThenPerThreshold(int length, int perRun, string error)
    {
        var noise = new byte[length];
        Array.Fill(noise, (byte)0x11);
        AssertForAnySplit(Cct5Parser, [.. Good(1), .. noise, .. Good(2), .. noise, .. Good(3)], [1, 2, 3], 2 * perRun, error);
    }

    [Fact]
    public void StreamThatNeverFindsAHeaderAgain_KeepsIncreasingTheCount()
    {
        // 采集中途波特率或协议改变：之后收到的全是无法识别的数据。
        var parser = Cct5Parser();
        var good = Good(1);
        parser.Feed(good, 0, good.Length);
        Assert.Single(Drain(parser));
        var noise = new byte[1024];
        long last = 0;
        for (int i = 0; i < 20; i++)
        {
            parser.Feed(noise, 0, noise.Length);
            Assert.Empty(Drain(parser));
            Assert.True(parser.RejectedFrameCount > last);
            last = parser.RejectedFrameCount;
        }
        AssertForAnySplit(Cct5Parser, [.. good, .. new byte[20 * 1024 + 1]], [1], 21, "持续找不到帧头");
    }

    [Theory]
    [InlineData(2, "固定值不匹配")]
    [InlineData(20, "校验失败")]
    [InlineData(42, "帧尾不匹配")]
    public void RejectedFrameBetweenGoodFrames_IsCountedOnceIncludingItsRemainder(int damagedByte, string error)
    {
        var bad = Good(2);
        bad[damagedByte] ^= 0x01;
        AssertForAnySplit(Cct5Parser, [.. Good(1), .. bad, .. Good(3)], [1, 3], 1, error);
    }

    [Theory]
    [InlineData(2)]      // 固定值不符时还不知道帧长
    [InlineData(6000)]   // 帧尾不符
    public void RejectedLongVariableFrame_RemainderIsNotCountedAgain(int damagedByte)
    {
        const int payloadLength = 6000;
        byte[] Frame(byte low)
        {
            var payload = new byte[payloadLength];
            payload[0] = low;
            return [0xAA, 0x55, 0x01, payloadLength & 0xFF, payloadLength >> 8, .. payload, 0x0D];
        }
        var bad = Frame(2);
        bad[damagedByte == 2 ? 2 : ^1] ^= 0x04;
        AssertForAnySplit(() => new(PrefixConfig(2)), [.. Frame(1), .. bad, .. Frame(3)], [1, 3], 1, "已重新同步");
    }

    [Fact]
    public void NonFiniteFrame_IsConsumedWhole_SoFollowingNoiseIsSeparate()
    {
        AssertForAnySplit(Cct5Parser, [.. Good(1), .. Good(float.NaN), .. Good(3)], [1, 3], 1, "不是有限数值");
        AssertForAnySplit(Cct5Parser, [.. Good(1), .. Good(float.NaN), 0x11, .. Good(3)], [1, 3], 2, "两帧之间");
    }

    [Fact]
    public void ConnectingInTheMiddleOfAFrame_IsNotCounted_IncludingAfterReset()
    {
        for (int cut = 1; cut < 43; cut++)
            AssertForAnySplit(Cct5Parser, [.. Good(9)[cut..], .. Good(1), .. Good(2)], [1, 2], 0, null);

        var parser = Cct5Parser();
        byte[] first = [.. Good(1), .. Good(2)[..10]];
        parser.Feed(first, 0, first.Length);
        Assert.Single(Drain(parser));
        parser.Reset();
        byte[] second = [.. Good(3)[20..], .. Good(4)];
        parser.Feed(second, 0, second.Length);
        Assert.Equal([4d], Drain(parser).Select(v => v[0]));
        Assert.Equal(0, parser.RejectedFrameCount);
    }

    [Theory]
    [InlineData(1000, 0)]
    [InlineData(1025, 1)]    // 末字节可能是半个帧头，留在缓冲中
    [InlineData(5000, 4)]
    public void NoHeaderSinceConnecting_IsReportedByThreshold(int length, int rejected)
    {
        var noise = new byte[length];
        Array.Fill(noise, (byte)0x11);
        AssertForAnySplit(Cct5Parser, noise, [], rejected, rejected == 0 ? null : "持续找不到帧头");
    }

    [Fact]
    public void NoHeaderAfterRejectedFrame_IsStillReported()
    {
        var bad = Good(1);
        bad[20] ^= 0x01;
        AssertForAnySplit(Cct5Parser, [.. bad, .. new byte[3000]], [], 3, "持续找不到帧头");
    }

    // ---- 07 固定前缀 ----

    private static ProtocolConfig PrefixConfig(int lengthBytes)
    {
        var config = new ProtocolConfig
        {
            Category = ProtocolCategory.Binary,
            Segments =
            [
                new() { Type = SegmentType.Header, ByteCount = 2, FixedHexValue = "AA55" },
                new() { Type = SegmentType.Padding, ByteCount = 1, FixedHexValue = "01", ValidateFixedValue = true },
                new() { Type = SegmentType.LengthField, ByteCount = lengthBytes },
                new() { Type = SegmentType.DataField, Name = "X", ByteCount = 2, DataType = FieldDataType.UInt16 },
                new() { Type = SegmentType.Tail, ByteCount = 1, FixedHexValue = "0D" },
            ],
        };
        config.Validate();
        return config;
    }

    [Theory]
    [InlineData(2, "AA5502FFFF", "AA5501020034120D")]
    [InlineData(1, "AA5502FF", "AA55010234120D")]
    public void MismatchedFixedPrefix_ResynchronizesWithoutWaitingForDeclaredLength(int lengthBytes, string bad, string good)
    {
        byte[] stream = [.. Hex(bad), .. Hex(good)];
        for (int chunk = 1; chunk <= stream.Length; chunk++)
        {
            var parser = new ConfigurableBinaryParser(PrefixConfig(lengthBytes));
            Assert.Equal([4660d], Assert.Single(FeedInChunks(parser, stream, chunk)));
            Assert.Equal(1, parser.RejectedFrameCount);
            Assert.Contains("固定值不匹配（帧内偏移 2）", parser.LastError);
        }
    }

    [Fact]
    public void MismatchedPayloadAnchor_ResynchronizesAsSoonAsItArrives()
    {
        var config = PrefixConfig(2);
        config.Segments.Insert(3, new() { Type = SegmentType.Padding, ByteCount = 1, FixedHexValue = "7E", ValidateFixedValue = true });
        config.Validate();
        var parser = new ConfigurableBinaryParser(config);
        byte[] stream = [.. Hex("AA5501FFFF00"), .. Hex("AA550103007E34120D")];
        parser.Feed(stream, 0, stream.Length);
        Assert.Equal([4660d], Assert.Single(Drain(parser)));
        Assert.Equal(1, parser.RejectedFrameCount);
    }

    [Theory]
    [InlineData(1, 200)]
    [InlineData(2, 60_000)]
    public void ValidLongFrameContainingHeaderBytes_WaitsForWholeFrame(int lengthBytes, int payloadLength)
    {
        var payload = new byte[payloadLength];
        payload[0] = 0x34;
        payload[1] = 0x12;
        Hex(lengthBytes == 1 ? "AA55010234120D" : "AA5501020034120D").CopyTo(payload, 20);  // 载荷里嵌着一整帧
        byte[] length = lengthBytes == 1 ? [(byte)payloadLength] : [(byte)payloadLength, (byte)(payloadLength >> 8)];
        byte[] frame = [0xAA, 0x55, 0x01, .. length, .. payload, 0x0D];
        var parser = new ConfigurableBinaryParser(PrefixConfig(lengthBytes));
        parser.Feed(frame, 0, frame.Length - 1);
        Assert.False(parser.TryParse(out _));
        parser.Feed(frame, frame.Length - 1, 1);
        Assert.Equal([4660d], Assert.Single(Drain(parser)));
        Assert.Equal(0, parser.RejectedFrameCount);
    }

    // ---- 08 校验区间 ----

    private static ProtocolConfig LegacyConfig(ChecksumType checksum, int start) => new()
    {
        Category = ProtocolCategory.Binary, FrameHeader = "AA55", FrameTail = "",
        HasLengthByte = true, LengthByteCount = 1, Checksum = checksum, ChecksumStartOffset = start,
        FieldMappings = [new() { Name = "Value", DataType = FieldDataType.UInt16, ChannelIndex = 0 }],
    };

    private static byte[] Checksum(ChecksumType type, params byte[] covered)
    {
        if (type == ChecksumType.CRC16)
        {
            ushort crc = Crc16.Compute(covered, Crc16Variant.Modbus);
            return [(byte)crc, (byte)(crc >> 8)];
        }
        byte value = 0;
        foreach (var b in covered) value = type == ChecksumType.Xor ? (byte)(value ^ b) : (byte)(value + b);
        return [value];
    }

    [Theory]
    [InlineData(ChecksumType.CRC16, 6)]      // 起点越过校验位置
    [InlineData(ChecksumType.Xor, 6)]
    [InlineData(ChecksumType.Sum8, 6)]
    [InlineData(ChecksumType.CRC16, 5)]      // 起点等于校验位置：空区间
    [InlineData(ChecksumType.Xor, 5)]
    [InlineData(ChecksumType.Sum8, 5)]
    public void LegacyShortFrameWithInvalidChecksumRange_IsRejectedOnce_AndNextFrameIsParsed(ChecksumType type, int start)
    {
        var config = ProtocolConfig.FromJson(LegacyConfig(type, start).ToJson())!;
        config.Validate();
        Assert.False(config.UsesSegments);       // 起点落在字段内部或映射之外，仍走旧解析器
        // 短帧的校验字节取空区间的计算值，旧实现会因此误收。
        byte[] shortFrame = [0xAA, 0x55, 2, 0x78, 0x56, .. Checksum(type)];
        byte[] body = [0xAA, 0x55, 4, 0x34, 0x12, 0x00, 0x01];
        byte[] goodFrame = [.. body, .. Checksum(type, body[start..])];
        byte[] stream = [.. shortFrame, .. goodFrame];
        for (int chunk = 1; chunk <= stream.Length; chunk++)
        {
            var parser = ParserFactory.Create(config);
            Assert.Equal([4660d], Assert.Single(FeedInChunks(parser, stream, chunk)));
            var diagnostics = (IParserDiagnostics)parser;
            Assert.Equal(1, diagnostics.RejectedFrameCount);
            Assert.Contains("校验范围无效", diagnostics.LastError);
        }
    }

    [Theory]
    [InlineData(ChecksumAlgorithm.CRC16)]
    [InlineData(ChecksumAlgorithm.Xor)]
    [InlineData(ChecksumAlgorithm.Sum8)]
    public void SegmentFrameWithEmptyChecksumRange_IsRejectedOnce(ChecksumAlgorithm algorithm)
    {
        var config = new ProtocolConfig
        {
            Category = ProtocolCategory.Binary,
            Segments =
            [
                new() { Type = SegmentType.Header, ByteCount = 2, FixedHexValue = "AA55" },
                new() { Type = SegmentType.LengthField, ByteCount = 1 },
                new() { Type = SegmentType.DataField, ByteCount = 2, DataType = FieldDataType.UInt16 },
                new() { Type = SegmentType.Padding, ByteCount = 2 },
                new() { Type = SegmentType.Checksum, ByteCount = algorithm == ChecksumAlgorithm.CRC16 ? 2 : 1,
                    ChecksumAlgorithm = algorithm, ChecksumStartIndex = 3 },
            ],
        };
        config.Validate();
        var type = algorithm switch { ChecksumAlgorithm.CRC16 => ChecksumType.CRC16, ChecksumAlgorithm.Xor => ChecksumType.Xor, _ => ChecksumType.Sum8 };
        byte[] stream = [0xAA, 0x55, 2, 0x78, 0x56, .. Checksum(type),
            0xAA, 0x55, 4, 0x34, 0x12, 0x00, 0x01, .. Checksum(type, 0x00, 0x01)];
        var parser = new ConfigurableBinaryParser(config);
        parser.Feed(stream, 0, stream.Length);
        Assert.Equal([4660d], Assert.Single(Drain(parser)));
        Assert.Equal(1, parser.RejectedFrameCount);
    }

    [Theory]
    [InlineData(ChecksumType.CRC16)]
    [InlineData(ChecksumType.Xor)]
    [InlineData(ChecksumType.Sum8)]
    public void LegacyChecksumStartingAnywhereBeforeChecksum_StillParses(ChecksumType type)
    {
        byte[] body = [0xAA, 0x55, 2, 0x34, 0x12];
        for (int start = 0; start < body.Length; start++)
        {
            byte[] frame = [.. body, .. Checksum(type, body[start..])];
            foreach (var config in new[] { LegacyConfig(type, start), ProtocolConfig.FromJson(LegacyConfig(type, start).ToJson())! })
            {
                var parser = new ConfigurableBinaryParser(config);
                parser.Feed(frame, 0, frame.Length);
                Assert.Equal([4660d], Assert.Single(Drain(parser)));
                Assert.Equal(0, parser.RejectedFrameCount);
            }
        }
    }

    // ---- 11 CCT-5 类型与长度 ----

    private static byte[] Cct5Frame(byte type, byte length, byte device, float x1)
    {
        var frame = new byte[43];
        frame[0] = 0xFF; frame[1] = 0x5A; frame[2] = type; frame[3] = length; frame[4] = device;
        BitConverter.GetBytes(x1).CopyTo(frame, 8);
        ushort crc = Crc16.Compute(frame.AsSpan(2, 38), Crc16Variant.Ibm);
        frame[40] = (byte)(crc >> 8); frame[41] = (byte)crc; frame[42] = 0x33;
        return frame;
    }

    [Theory]
    [InlineData(0xA2, 0x24)]
    [InlineData(0xA1, 0x23)]
    public void Cct5_WrongTypeOrLength_IsRejected_AndFollowingFramesFromAnyDeviceAreAccepted(byte type, byte length)
    {
        var parser = new ConfigurableBinaryParser(ProtocolConfig.CreateCct5Gradiometer());
        byte[] stream = [.. Cct5Frame(type, length, 1, 0), .. Cct5Frame(0xA1, 0x24, 1, 12.5f), .. Cct5Frame(0xA1, 0x24, 0x91, 0)];
        parser.Feed(stream, 0, stream.Length);
        var values = Drain(parser);
        Assert.Equal([12.5, 0], values.Select(v => v[0]));
        Assert.Equal(1, parser.RejectedFrameCount);
    }

    [Fact]
    public void Cct5_UserCopySavedFromOldPreset_IsNotRewritten()
    {
        // v0.6.21 及以前的预设未开启核对；由它保存的协议属于用户，加载后原样保留、照常解析。
        var old = ProtocolConfig.CreateCct5Gradiometer();
        old.Segments[1].ValidateFixedValue = old.Segments[2].ValidateFixedValue = false;
        var loaded = ProtocolConfig.FromJson(old.ToJson())!;
        Assert.Equal(old.Id, loaded.Id);
        Assert.Equal(["A1", "24"], loaded.Segments.Skip(1).Take(2).Select(s => s.FixedHexValue));
        Assert.All(loaded.Segments, s => Assert.False(s.ValidateFixedValue));
        loaded.Validate();
        var parser = new ConfigurableBinaryParser(loaded);
        byte[] stream = [.. Cct5Frame(0xA1, 0x24, 1, 12.5f), .. Cct5Frame(0xA2, 0x24, 1, 1)];
        parser.Feed(stream, 0, stream.Length);
        Assert.Equal(2, Drain(parser).Count);
    }

    // ---- 12 未知枚举 ----

    [Theory]
    [InlineData("""{"Category":"Binary","Segments":[{"Type":"DataField","Name":"X","ByteCount":4,"DataType":99}]}""", "Segments[0].DataType")]
    [InlineData("""{"Category":"Binary","Segments":[{"Type":"DataField","Name":"X","ByteCount":4,"DataType":"99"}]}""", "Segments[0].DataType")]
    [InlineData("""{"Category":"Binary","Segments":[{"Type":"DataField","Name":"X","ByteCount":4,"DataType":-1}]}""", "Segments[0].DataType")]
    [InlineData("""{"Category":"Binary","Segments":[{"Type":"Header","ByteCount":1},{"Type":42,"ByteCount":4}]}""", "Segments[1].Type")]
    [InlineData("""{"Category":"Binary","Segments":[{"Type":"Checksum","ByteCount":1,"ChecksumAlgorithm":9}]}""", "Segments[0].ChecksumAlgorithm")]
    [InlineData("""{"Category":"Binary","Segments":[{"Type":"Checksum","ByteCount":2,"Crc16Variant":9}]}""", "Segments[0].Crc16Variant")]
    [InlineData("""{"Category":"Binary","FieldMappings":[{"Name":"X"},{"Name":"Y","DataType":7,"ByteOffset":8}]}""", "FieldMappings[1].DataType")]
    [InlineData("""{"Category":5}""", "Category")]
    [InlineData("""{"ParserKind":5}""", "ParserKind")]
    [InlineData("""{"Checksum":5}""", "Checksum")]
    [InlineData("""{"Crc16Variant":5}""", "Crc16Variant")]
    [InlineData("""{"Commands":[{"Commands":[{"Encoding":5}]}]}""", "Commands[0].Commands[0].Encoding")]
    [InlineData("""{"Commands":[{"Commands":[{"Checksum":5}]}]}""", "Commands[0].Commands[0].Checksum")]
    [InlineData("""{"Commands":[{"Commands":[{"Parameters":[{"Type":77}]}]}]}""", "Commands[0].Commands[0].Parameters[0].Type")]
    [InlineData("""{"Commands":[{"Commands":[{"Parameters":[{"Endian":2}]}]}]}""", "Commands[0].Commands[0].Parameters[0].Endian")]
    public void UndefinedEnumNumber_IsRejectedOnImportAndNamesTheField(string json, string path)
    {
        var error = Assert.Throws<ArgumentException>(() => ProtocolConfig.FromJson(json));
        Assert.Contains($"“{path}”", error.Message);
    }

    [Fact]
    public void UnknownEnumName_IsRejectedOnImportAndNamesTheField()
    {
        var error = Assert.Throws<System.Text.Json.JsonException>(() => ProtocolConfig.FromJson(
            """{"Category":"Binary","Segments":[{"Type":"DataField","Name":"X","ByteCount":4,"DataType":"Float16"}]}"""));
        Assert.Contains("$.Segments[0].DataType", error.Message);
    }

    [Theory]
    [InlineData(ParserKind.Auto)]
    [InlineData(ParserKind.Ctmbs3X2000)]
    public void UndefinedEnumSetInMemory_IsRejectedBeforeConnection(ParserKind kind)
    {
        var config = ProtocolConfig.CreateDefaultBinaryTriaxialSegments();
        config.ParserKind = kind;
        config.Segments[3].DataType = (FieldDataType)99;
        Assert.Contains("“Segments[3].DataType”", Assert.Throws<ArgumentException>(config.Validate).Message);
    }

    [Fact]
    public void NullCollections_InImportedJson_DoNotBreakEnumCheck()
    {
        var config = ProtocolConfig.FromJson("""{"Commands":[{"Commands":[{"Parameters":null}]},{"Commands":null}]}""");
        Assert.NotNull(config);
        Assert.NotNull(ProtocolConfig.FromJson("""{"Commands":null}"""));
    }

    public static IEnumerable<object[]> KnownTypes()
    {
        yield return [FieldDataType.Float, BitConverter.GetBytes(-1.5f), -1.5];
        yield return [FieldDataType.Double, BitConverter.GetBytes(-1.5), -1.5];
        yield return [FieldDataType.Int16, BitConverter.GetBytes((short)-1234), -1234d];
        yield return [FieldDataType.UInt16, BitConverter.GetBytes((ushort)65000), 65000d];
        yield return [FieldDataType.Int32, BitConverter.GetBytes(-123456), -123456d];
        yield return [FieldDataType.UInt32, BitConverter.GetBytes(4000000000u), 4000000000d];
    }

    [Theory]
    [MemberData(nameof(KnownTypes))]
    public void KnownTypes_AcceptNonZeroAndRealZero_WhetherSavedByNameOrNumber(FieldDataType type, byte[] littleEndian, double expected)
    {
        foreach (var bigEndian in new[] { false, true })
        foreach (var token in new[] { $"\"{type}\"", ((int)type).ToString() })
        {
            var config = ProtocolConfig.FromJson($$"""
                {"Category":"Binary","Segments":[{"Type":"Header","ByteCount":1,"FixedHexValue":"AA"},
                {"Type":"DataField","Name":"X","DataType":{{token}},"ByteCount":{{littleEndian.Length}},"BigEndian":{{(bigEndian ? "true" : "false")}}}]}
                """)!;
            config.Validate();
            var parser = new ConfigurableBinaryParser(config);
            byte[] value = bigEndian ? littleEndian.Reverse().ToArray() : littleEndian;
            byte[] stream = [0xAA, .. value, 0xAA, .. new byte[value.Length]];
            parser.Feed(stream, 0, stream.Length);
            Assert.Equal([expected, 0d], Drain(parser).Select(v => v[0]));
            Assert.Equal(0, parser.RejectedFrameCount);
        }
    }
}
