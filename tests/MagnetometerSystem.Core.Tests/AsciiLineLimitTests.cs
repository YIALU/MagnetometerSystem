using System.Text;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;

namespace MagnetometerSystem.Core.Tests;

/// <summary>ASCII 接收上限按单行计：完整的行不丢，超长的行整行丢弃并只计一次，结果与拆块方式无关。</summary>
public class AsciiLineLimitTests
{
    private const int MaxLine = 131072;

    private static ConfigurableAsciiParser Create(string ending = "\n", int skipLines = 0) => new(new ProtocolConfig
    {
        Category = ProtocolCategory.Ascii, AsciiDelimiter = ",", AsciiLineEnding = ending, AsciiSkipLines = skipLines,
        FieldMappings = [new FieldMapping { ChannelIndex = 0, ByteOffset = 0, Scale = 1 }, new FieldMapping { ChannelIndex = 1, ByteOffset = 1, Scale = 1 }]
    });

    private static byte[] Lines(int first, int count, string ending = "\n") =>
        Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(first, count).Select(i => $"{i},{i + 0.5:F1}{ending}")));

    /// <summary>内容恰为 length 字节的合法行：第二列用空格补足。</summary>
    private static byte[] LongLine(int value, int length, string ending = "\n")
    {
        var head = $"{value},";
        return Encoding.ASCII.GetBytes(head + new string(' ', length - head.Length - 1) + "7" + ending);
    }

    private static List<double> Drain(ConfigurableAsciiParser parser)
    {
        var values = new List<double>();
        while (parser.TryParse(out var reading)) values.Add(reading!.ChannelValues[0]);
        return values;
    }

    private static (List<double> Values, long Rejected, string? Error) Run(byte[] stream, IEnumerable<int> chunks, string ending = "\n", int skipLines = 0)
    {
        var parser = Create(ending, skipLines);
        var values = new List<double>();
        var offset = 0;
        foreach (var size in chunks)
        {
            if (offset >= stream.Length) break;
            var count = Math.Min(size, stream.Length - offset);
            parser.Feed(stream, offset, count);
            offset += count;
            values.AddRange(Drain(parser));
        }
        return (values, parser.RejectedFrameCount, parser.LastError);
    }

    /// <summary>整块、收包大小附近和随机拆块；不含逐字节，避免长行反复扫描拖慢测试。</summary>
    private static IEnumerable<int[]> Chunkings(int length)
    {
        yield return [length];
        foreach (var size in new[] { 4096, 16384, MaxLine - 1, MaxLine, MaxLine + 1 })
            yield return Enumerable.Repeat(size, length / size + 1).ToArray();
        for (var seed = 0; seed < 8; seed++)
        {
            var random = new Random(seed);
            yield return Enumerable.Range(0, length / 500 + 2).Select(_ => random.Next(500, 40000)).ToArray();
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void ReceiveLargerThanLimit_KeepsEveryCompleteLineInOrder(string ending)
    {
        var stream = Lines(0, 40_000, ending);
        Assert.True(stream.Length > 3 * MaxLine);
        foreach (var chunks in Chunkings(stream.Length))
        {
            var (values, rejected, _) = Run(stream, chunks, ending);
            Assert.Equal(Enumerable.Range(0, 40_000).Select(i => (double)i), values);
            Assert.Equal(0, rejected);
        }
    }

    [Fact]
    public void UnprocessedDataBeyondLimit_KeepsEveryCompleteLine()
    {
        var parser = Create();
        var stream = Lines(0, 30_000);
        for (var offset = 0; offset < stream.Length; offset += 16384)
            parser.Feed(stream, offset, Math.Min(16384, stream.Length - offset));
        Assert.Equal(Enumerable.Range(0, 30_000).Select(i => (double)i), Drain(parser));
        Assert.Equal(0, parser.RejectedFrameCount);
    }

    [Fact]
    public void OversizedLine_IsDroppedOnce_AndNeighboursSurviveAnyChunking()
    {
        // 超长行的末尾本身像一条合法行：不能被当成新行解析。
        byte[] oversized = [.. LongLine(666, 3 * MaxLine, ""), .. Encoding.ASCII.GetBytes(" 777,888\n")];
        byte[] stream = [.. Lines(0, 100), .. oversized, .. Lines(100, 100), .. oversized, .. oversized, .. Lines(200, 5), .. Encoding.ASCII.GetBytes("bad,1\n")];
        foreach (var chunks in Chunkings(stream.Length))
        {
            var (values, rejected, error) = Run(stream, chunks);
            Assert.Equal(Enumerable.Range(0, 205).Select(i => (double)i), values);
            Assert.Equal(4, rejected);
            Assert.Contains("bad", error);
        }
    }

    [Fact]
    public void LineLengthBoundary_IsExact()
    {
        foreach (var (length, accepted) in new[] { (MaxLine - 1, true), (MaxLine, true), (MaxLine + 1, false) })
        {
            byte[] stream = [.. LongLine(1, length), .. Lines(2, 1)];
            foreach (var chunks in Chunkings(stream.Length).Append([length, 1, 100]))
            {
                var (values, rejected, _) = Run(stream, chunks);
                Assert.Equal(accepted ? [1d, 2d] : [2d], values);
                Assert.Equal(accepted ? 0 : 1, rejected);
            }
        }
    }

    /// <summary>上限只看正文长度：同样的正文，用 LF、CR 或 CRLF 结束，结果相同；CRLF 分在两包时也一样。</summary>
    [Theory]
    [InlineData("\n", "\n")]
    [InlineData("\r", "\r")]
    [InlineData("\r\n", "\r\n")]
    [InlineData("\n", "\r\n")] // 配置为 LF 或 CR，设备实际发送 CRLF
    [InlineData("\r", "\r\n")]
    public void LineLengthBoundary_DoesNotDependOnTheLineEnding(string configured, string sent)
    {
        foreach (var (length, accepted) in new[] { (MaxLine - 1, true), (MaxLine, true), (MaxLine + 1, false) })
        {
            byte[] stream = [.. Lines(5, 1, sent), .. LongLine(1, length, sent), .. LongLine(2, length, sent), .. Lines(3, 1, sent)];
            int first = Lines(5, 1, sent).Length;
            // 分别在正文之后、第一个行尾字节之后断开。
            int[][] splits = [[first + length, 1, 1, length, 1, 1, 100], [first + length + 1, 1, length, 1, 1, 100], [first + length, 2, length - 1, 1, 1, 1, 100]];
            foreach (var chunks in Chunkings(stream.Length).Concat(splits.Select(s => s.Append(stream.Length).ToArray())))
            {
                var (values, rejected, _) = Run(stream, chunks, configured);
                Assert.Equal(accepted ? [5d, 1d, 2d, 3d] : [5d, 3d], values);
                Assert.Equal(accepted ? 0 : 2, rejected);
            }
        }
    }

    /// <summary>按 CR 分行时，只有紧跟在行尾 CR 后面的 LF 才是 CRLF 的一半；流开头和重置之后的 LF 属于正文。</summary>
    [Fact]
    public void LineFeedWithoutAPrecedingCarriageReturn_CountsAsBody()
    {
        byte[] LineFeedFirst(int length) => [(byte)'\n', .. LongLine(1, length, "\r"), .. Lines(2, 1, "\r")];
        foreach (var (length, accepted) in new[] { (MaxLine - 1, true), (MaxLine, false) })
        {
            var stream = LineFeedFirst(length);
            foreach (var chunks in Chunkings(stream.Length).Append([1, length, 1, 100]))
            {
                var (values, rejected, _) = Run(stream, chunks, "\r");
                Assert.Equal(accepted ? [1d, 2d] : [2d], values);
                Assert.Equal(accepted ? 0 : 1, rejected);
            }
        }

        var parser = Create("\r");
        parser.Feed(Lines(5, 1, "\r"), 0, Lines(5, 1, "\r").Length);
        Assert.Equal([5d], Drain(parser));
        parser.Reset();
        var again = LineFeedFirst(MaxLine);
        parser.Feed(again, 0, again.Length);
        Assert.Equal([2d], Drain(parser));

        // 超长行丢完后的行尾 CR 同样与后面的 LF 配对。
        byte[] afterOversized = [.. LongLine(9, 2 * MaxLine, "\r\n"), .. LongLine(1, MaxLine, "\r\n"), .. Lines(2, 1, "\r\n")];
        foreach (var chunks in Chunkings(afterOversized.Length))
            Assert.Equal([1d, 2d], Run(afterOversized, chunks, "\r").Values);
    }

    [Fact]
    public void CarriageReturnInsideAnOversizedLine_DoesNotBuyExtraLength()
    {
        // 恰好到上限后是 CR，但后面不是 LF：CR 属于正文，整行超长。
        byte[] stream = [.. LongLine(1, MaxLine, "\r"), .. Encoding.ASCII.GetBytes(" \n"), .. Lines(2, 1)];
        foreach (var chunks in Chunkings(stream.Length).Append([MaxLine, 1, 1, 1, 100]).Append([MaxLine + 1, 1, 1, 100]))
        {
            var (values, rejected, _) = Run(stream, chunks);
            Assert.Equal([2d], values);
            Assert.Equal(1, rejected);
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void LegacyParser_UsesTheSameBoundary(string ending)
    {
        foreach (var (length, accepted) in new[] { (MaxLine, true), (MaxLine + 1, false) })
        {
            byte[] stream = [.. LongLine(1, length, ending), .. Lines(2, 1, ending)];
            foreach (var chunks in new int[][] { [stream.Length], [length, 1, 1, 100], [length + 1, 1, 100] })
            {
                var parser = new AsciiLineParser(2);
                var values = new List<double>();
                var offset = 0;
                foreach (var size in chunks)
                {
                    var count = Math.Min(size, stream.Length - offset);
                    parser.Feed(stream, offset, count);
                    offset += count;
                    while (parser.TryParse(out var reading)) values.Add(reading!.ChannelValues[0]);
                }
                Assert.Equal(accepted ? [1d, 2d] : [2d], values);
            }
        }
    }

    [Fact]
    public void OversizedHeaderLine_StillCountsAsTheHeader()
    {
        byte[] stream = [.. LongLine(1, 2 * MaxLine), .. Lines(2, 2)];
        foreach (var chunks in Chunkings(stream.Length))
            Assert.Equal([2d, 3d], Run(stream, chunks, skipLines: 1).Values);
    }

    [Fact]
    public void EndlessLine_IsCountedOnceWithBoundedMemory_AndResetRecovers()
    {
        var parser = Create();
        var chunk = Enumerable.Repeat((byte)'1', 16384).ToArray();
        for (var i = 0; i < 20; i++) { parser.Feed(chunk, 0, chunk.Length); Assert.Empty(Drain(parser)); }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++) { parser.Feed(chunk, 0, chunk.Length); Assert.Empty(Drain(parser)); }
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1024 * 1024);
        Assert.Equal(1, parser.RejectedFrameCount);

        parser.Reset();
        parser.Feed(Lines(5, 1), 0, Lines(5, 1).Length);
        Assert.Equal([5d], Drain(parser));
    }

    [Fact]
    public void CallerThatNeverReads_HasBoundedMemory_AndNeverGetsATruncatedLine()
    {
        var parser = Create();
        // 每块都在行中间断开：丢弃旧数据后，剩下的半行不能当成一条新读数。
        var block = Encoding.ASCII.GetBytes("6,2000\n" + string.Concat(Enumerable.Repeat("5,1000\n", 9362)) + "12345");
        parser.Feed(block, 7, block.Length - 7);
        for (var i = 0; i < 1000; i++) parser.Feed(block, 0, block.Length);
        Assert.True(parser.RejectedFrameCount > 0);
        var values = Drain(parser);
        Assert.InRange(values.Count, 1, 1_000_000); // 上限约 4 MiB 加一次收包，远小于送入的 64 MB
        Assert.All(values, v => Assert.True(v is 5 or 123456));
    }
}
