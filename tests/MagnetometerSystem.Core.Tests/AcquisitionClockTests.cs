using System.Diagnostics;
using System.Reflection;
using System.Text;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Tests;
using Xunit.Abstractions;

namespace MagnetometerSystem.Core.Tests;

/// <summary>采集时钟：没有跳变时就是系统时间；电脑时钟被调过时保持连续并报告调整量。</summary>
public class AcquisitionClockTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Hours8 = TimeSpan.FromHours(8);
    private readonly ManualClock _system = new();
    private readonly List<ClockJump> _jumps = [];
    private ClockSession _session = null!;

    private AcquisitionClock Started()
    {
        var clock = new AcquisitionClock(_system);
        clock.Jumped += _jumps.Add;
        _session = clock.BeginSession();
        return clock;
    }

    [Fact]
    public void WithoutJumps_EveryValueIsExactlyTheSystemTime()
    {
        var clock = new AcquisitionClock(_system);
        Assert.Equal(_system.UtcNow, clock.UtcNow); // 没有会话
        Assert.Equal(_system.UtcNow, clock.BeginSession().StartedUtc);
        for (int i = 0; i < 1000; i++)
        {
            _system.Advance(TimeSpan.FromTicks(i * 1_234_567L));
            Assert.Equal(_system.UtcNow, clock.UtcNow);
            Assert.Equal(DateTimeKind.Utc, clock.UtcNow.Kind);
            Assert.Equal(_system.UtcNow.ToLocalTime().ToBinary(), clock.Now.ToBinary());
            Assert.Equal(DateTimeKind.Local, clock.Now.Kind);
        }
    }

    [Fact]
    public void WithTheRealSystemClock_NowLiesBetweenTwoReadsOfDateTimeNow()
    {
        var clock = new AcquisitionClock();
        clock.BeginSession();
        for (int i = 0; i < 1000; i++)
        {
            var before = DateTime.Now;
            var now = clock.Now;
            Assert.InRange(now, before, DateTime.Now);
        }
    }

    [Theory]
    [InlineData(new[] { -1, 1, -1 })]
    [InlineData(new[] { 1, 1, 1 })]
    [InlineData(new[] { -1, -1, -1 })]
    public void SmallSyncsAreFollowedAndNotReported(int[] seconds)
    {
        var clock = Started();
        foreach (var change in seconds)
        {
            _system.Advance(TimeSpan.FromSeconds(10));
            _system.Jump(TimeSpan.FromSeconds(change));
            Assert.Equal(_system.UtcNow, clock.UtcNow);
        }
        Assert.Empty(_jumps);
    }

    [Theory]
    [InlineData(new[] { -8 * 3600 })]
    [InlineData(new[] { 8 * 3600 })]
    [InlineData(new[] { -8 * 3600, 8 * 3600 })] // 调走再调回
    [InlineData(new[] { -8 * 3600, -3600 })]    // 连续两次
    [InlineData(new[] { 8 * 3600, 60 })]
    public void JumpsKeepTheTimeContinuousAndAreReportedOnce(int[] jumpSeconds)
    {
        var clock = Started();
        var started = clock.UtcNow;
        var elapsed = TimeSpan.Zero;
        void Step()
        {
            for (int i = 0; i < 100; i++)
            {
                _system.Advance(TimeSpan.FromMilliseconds(100));
                elapsed += TimeSpan.FromMilliseconds(100);
                Assert.Equal(started + elapsed, clock.UtcNow);
            }
        }
        var at = new List<DateTime>();
        Step();
        foreach (var seconds in jumpSeconds)
        {
            _system.Jump(TimeSpan.FromSeconds(seconds));
            Assert.Equal(started + elapsed, clock.UtcNow);
            at.Add(started + elapsed);
            Step();
        }
        Assert.Equal(_jumps, _session.Jumps);
        Assert.Equal(jumpSeconds.Select(s => TimeSpan.FromSeconds(s)), _jumps.Select(j => j.Change));
        Assert.Equal(at, _jumps.Select(j => j.AtUtc));
    }

    [Fact]
    public void ToleranceDoesNotGrowWithTheLengthOfTheSession()
    {
        var clock = Started();
        for (int minute = 0; minute < 24 * 60; minute++) { _system.Advance(TimeSpan.FromMinutes(1)); clock.Check(); }
        var before = clock.UtcNow;
        _system.Jump(TimeSpan.FromSeconds(-30)); // 与会话开始比时，一天后的容差是 88 秒，会漏掉
        Assert.Equal(before, clock.UtcNow);
        Assert.Equal(TimeSpan.FromSeconds(-30), Assert.Single(_jumps).Change);
    }

    [Fact]
    public void SleepingForHoursIsNotAJump()
    {
        var clock = Started();
        _system.Advance(Hours8);
        _system.Jump(TimeSpan.FromSeconds(1.5)); // 唤醒后对时
        Assert.Equal(_system.UtcNow, clock.UtcNow);
        Assert.Empty(_jumps);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)] // 计时与电脑时间在 8 小时内相差 20 秒：属于计时误差
    [InlineData(-20)]
    public void ReadingsHoursApartAreNotAJump(int driftSeconds)
    {
        var clock = Started();
        _system.Advance(Hours8);
        _system.Jump(TimeSpan.FromSeconds(driftSeconds));
        Assert.Equal(_system.UtcNow, clock.UtcNow);
        Assert.Empty(_jumps);
        // 间隔再长，也能发现明显的调整。
        _system.Advance(Hours8);
        var expected = _system.UtcNow;
        _system.Jump(TimeSpan.FromMinutes(-5));
        Assert.Equal(expected, clock.UtcNow);
        Assert.Single(_jumps);
    }

    [Theory]
    [InlineData(5, 0, 1)]
    [InlineData(0, 5, 1)]
    [InlineData(5, 0, 7)]   // 一次检查的全部重读都被打断，之后恢复正常
    [InlineData(0, 5, 7)]
    [InlineData(5, 0, 100)] // 每次读取都被打断
    [InlineData(0, 5, 100)]
    [InlineData(3, 3, 100)]
    public void AThreadSuspendedWhileReadingIsNotAJump(int secondsBefore, int secondsAfter, int times)
    {
        var clock = Started();
        _system.Advance(TimeSpan.FromSeconds(1));
        _system.Suspend(TimeSpan.FromSeconds(secondsBefore), TimeSpan.FromSeconds(secondsAfter), times);
        for (int i = 0; i < 10; i++)
        {
            var before = _system.UtcNow;
            Assert.InRange(clock.UtcNow, before, _system.UtcNow);
        }
        Assert.Empty(_jumps);
    }

    [Theory]
    [InlineData(5, 0)]
    [InlineData(0, 5)]
    public void AJumpIsStillMeasuredExactlyWhenTheFirstReadIsSuspended(int secondsBefore, int secondsAfter)
    {
        var clock = Started();
        var started = clock.UtcNow;
        _system.Advance(TimeSpan.FromSeconds(1));
        _system.Jump(-Hours8);
        _system.Suspend(TimeSpan.FromSeconds(secondsBefore), TimeSpan.FromSeconds(secondsAfter));
        Assert.Equal(started.AddSeconds(6), clock.UtcNow);
        Assert.Equal(-Hours8, Assert.Single(_jumps).Change);
    }

    [Theory]
    [InlineData(5, 0, 5)]  // 一次检查的全部重读都被打断
    [InlineData(0, 5, 5)]
    [InlineData(5, 0, 7)]
    [InlineData(3, 3, 25)] // 接连几次检查都没有可靠的取样
    public void AJumpDuringUnreliableReadsIsMeasuredExactlyOnceReadsAreReliableAgain(int secondsBefore, int secondsAfter, int times)
    {
        var clock = Started();
        _system.Advance(TimeSpan.FromSeconds(1));
        _system.Jump(-Hours8);
        _system.Suspend(TimeSpan.FromSeconds(secondsBefore), TimeSpan.FromSeconds(secondsAfter), times);
        for (int i = 0; i < 10; i++)
        {
            var now = clock.UtcNow;
            Assert.Equal(_system.UtcNow + Hours8, now);
            _system.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal(-Hours8, Assert.Single(_jumps).Change);
    }

    [Fact]
    public void ANewSessionStartsFromTheCorrectedSystemTime()
    {
        var clock = Started();
        _system.Jump(Hours8); // 用户把慢 8 小时的时钟改对
        Assert.Equal(_system.UtcNow - Hours8, clock.UtcNow); // 进行中的会话保持连续
        Assert.Equal(_system.UtcNow, clock.SystemUtcNow);    // 与会话无关的地方不受影响
        _session.Dispose();
        Assert.Equal(_system.UtcNow, clock.UtcNow);          // 停止之后就是系统时间

        _system.Jump(-Hours8); // 没有会话时调整：不报告，新会话也不带着它
        Assert.Equal(_system.UtcNow, clock.UtcNow);
        Assert.Equal(_system.UtcNow, clock.BeginSession().StartedUtc);
        Assert.Equal(_system.UtcNow, clock.UtcNow);
        Assert.Single(_jumps);
    }

    [Fact]
    public void AnotherSessionStillInProgressKeepsTheTimeContinuous()
    {
        var clock = Started();
        var started = clock.UtcNow;
        _system.Jump(-Hours8);
        var second = clock.BeginSession();
        Assert.Equal(started, second.StartedUtc);
        Assert.Empty(second.Jumps); // 开始之前的调整不属于它
        for (int i = 0; i < 3; i++) second.Dispose(); // 重复释放不影响另一个会话
        Assert.Equal(started, clock.UtcNow);
        _session.Dispose();
        Assert.Equal(started - Hours8, clock.UtcNow);
    }

    [Fact]
    public void AFailingSubscriberAffectsNeitherTheTimeNorTheOthers()
    {
        var clock = new AcquisitionClock(_system);
        clock.Jumped += _ => throw new InvalidOperationException("测试");
        clock.Jumped += _jumps.Add;
        clock.BeginSession();
        var before = clock.UtcNow;
        _system.Jump(-Hours8);
        Assert.Equal(before, clock.UtcNow);
        Assert.Single(_jumps);
    }

    [Fact]
    public async Task ThreadsReadingAtTheSameTimeSeeOneJumpAndNeverGoBack()
    {
        var clock = new AcquisitionClock(_system);
        int jumps = 0;
        clock.Jumped += _ => Interlocked.Increment(ref jumps);
        clock.BeginSession();
        using var stop = new CancellationTokenSource();
        // 用独立线程，不占线程池：否则同时运行的其他用例会等不到线程而超时。
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Factory.StartNew(() =>
        {
            var last = DateTime.MinValue;
            while (!stop.IsCancellationRequested)
            {
                var now = clock.UtcNow;
                if (now < last) return false;
                last = now;
            }
            return true;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        for (int i = 0; i < 2000; i++)
        {
            _system.Advance(TimeSpan.FromMilliseconds(1));
            if (i == 1000) _system.Jump(-Hours8);
            if (i % 100 == 0) Thread.Sleep(1);
        }
        clock.Check();
        stop.Cancel();
        Assert.DoesNotContain(false, await Task.WhenAll(readers));
        Assert.Equal(1, jumps);
    }

    [Fact]
    public void ReadingTheClockCostsNothingNoticeableAtHighRates()
    {
        const int count = 200_000;
        var clock = new AcquisitionClock();
        clock.BeginSession();
        static double Microseconds(Action<int> read)
        {
            read(count / 10);
            var watch = Stopwatch.StartNew();
            read(count);
            return watch.Elapsed.TotalMicroseconds / count;
        }
        DateTime sink = default;
        var now = Microseconds(n => { for (int i = 0; i < n; i++) sink = DateTime.Now; });
        var acquisition = Microseconds(n => { for (int i = 0; i < n; i++) sink = clock.Now; });
        output.WriteLine($"每次读取：DateTime.Now {now:F3} 微秒，采集时钟 {acquisition:F3} 微秒（{sink:O}）");
        // 每秒 1 万条时，10 微秒合一个核的 10%；实际应在 1 微秒左右。上限放宽，避免共用的 CI 机器偶发误报。
        Assert.True(acquisition < 10, $"{acquisition:F3} 微秒");
    }

    public static IEnumerable<object[]> OrdinaryParsers() =>
        from name in new[] { "ASCII_CSV", "BINARY_FLOAT", "配置文本", "配置二进制", "配置分段" }
        from jump in new[] { ClockJumps.None, ClockJumps.SmallSync, ClockJumps.Back, ClockJumps.Forward }
        select new object[] { name, jump };

    private static (IDataParser Parser, byte[] Frame) OrdinaryParser(string name, AcquisitionClock clock)
    {
        byte[] one = BitConverter.GetBytes(1f);
        byte[] head = [0xAA, 0x55, 4, .. one];
        return name switch
        {
            "配置文本" => (ParserFactory.Create(new ProtocolConfig(), clock), "1\n"u8.ToArray()),
            "配置二进制" => (ParserFactory.Create(new ProtocolConfig
            {
                Category = ProtocolCategory.Binary, FrameHeader = "AA55", FrameTail = "0D", HasLengthByte = true, LengthByteCount = 1,
                Checksum = ChecksumType.None,
                FieldMappings = [new FieldMapping { Name = "X", ChannelIndex = 0, ByteOffset = 0, DataType = FieldDataType.Float }],
            }, clock), (byte[])[.. head, 0x0D]),
            "配置分段" => (ParserFactory.Create(new ProtocolConfig
            {
                Category = ProtocolCategory.Binary,
                Segments =
                [
                    new FrameSegment { Type = SegmentType.Header, Name = "头", ByteCount = 2, FixedHexValue = "AA55" },
                    new FrameSegment { Type = SegmentType.DataField, Name = "X", ByteCount = 4, DataType = FieldDataType.Float, ChannelIndex = 0 },
                    new FrameSegment { Type = SegmentType.Tail, Name = "尾", ByteCount = 1, FixedHexValue = "0D" },
                ],
            }, clock), (byte[])[0xAA, 0x55, .. one, 0x0D]),
            "BINARY_FLOAT" => (ParserFactory.Create(name, 1, clock), (byte[])[.. head, head.Aggregate((a, b) => (byte)(a ^ b)), 0x0D]),
            _ => (ParserFactory.Create(name, 1, clock), "1\n"u8.ToArray()),
        };
    }

    [Theory]
    [MemberData(nameof(OrdinaryParsers))]
    public void EveryOrdinaryParserStampsReadingsWithTheSharedClock(string name, int jumpSeconds)
    {
        var (parser, frame) = OrdinaryParser(name, Started());
        DateTime Read()
        {
            parser.Feed(frame, 0, frame.Length);
            Assert.True(parser.TryParse(out var reading));
            Assert.Equal([1d], reading!.ChannelValues);
            Assert.Equal(DateTimeKind.Local, reading.Timestamp.Kind);
            return reading.TimestampUtc;
        }

        var first = Read();
        Assert.Equal(_system.UtcNow, first);
        _system.Advance(TimeSpan.FromSeconds(10));
        _system.Jump(TimeSpan.FromSeconds(jumpSeconds));
        Assert.Equal(jumpSeconds == ClockJumps.SmallSync ? 9 : 10, (Read() - first).TotalSeconds);
    }

    [Theory]
    [InlineData("ASCII_CSV")]
    [InlineData("BINARY_FLOAT")]
    [InlineData("配置文本")]
    [InlineData("配置二进制")]
    [InlineData("配置分段")]
    public void BufferedFramesUseTheTimeOfTheBlockContainingEachLastByte(string name)
    {
        var (parser, frame) = OrdinaryParser(name, Started());
        var t = _system.UtcNow;
        byte[] stream = [.. frame, .. frame, .. frame, .. frame];
        var n = frame.Length;
        parser.Feed(stream, 0, n - 1, t.AddSeconds(-1));
        Assert.False(parser.TryParse(out _));
        Assert.Equal(0, parser.ConsumedBytes);
        // 第二块补齐第一帧，并带有完整的第二帧。其余两块到达后再统一解析。
        parser.Feed(stream, n - 1, n + 1, t);
        parser.Feed(stream, 2 * n, n, t.AddSeconds(1));
        _system.Advance(TimeSpan.FromSeconds(2));
        parser.Feed(stream, 3 * n, n); // 旧入口也应在 Feed 时取时间
        _system.Advance(TimeSpan.FromDays(1));

        var expected = new[] { t, t.AddTicks(1), t.AddSeconds(1), t.AddSeconds(2) };
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.True(parser.TryParse(out var reading));
            Assert.Equal([1d], reading!.ChannelValues);
            Assert.Equal(DateTimeKind.Local, reading.Timestamp.Kind);
            Assert.Equal(expected[i], reading.TimestampUtc);
            Assert.Equal((i + 1L) * n, parser.ConsumedBytes);
        }
        Assert.False(parser.TryParse(out _));
    }

    [Theory]
    [InlineData("配置二进制")]
    [InlineData("BINARY_FLOAT")]
    public void LaterResynchronizationDoesNotRedateAFrameAlreadyReceived(string name)
    {
        var (parser, frame) = OrdinaryParser(name, Started());
        var t = _system.UtcNow;
        // 假帧头包住了完整真帧，直到下一块的错误帧尾才能排除假帧。
        byte[] first = [0xAA, 0x55, (byte)frame.Length, .. frame];
        byte[] second = [0, 0, .. frame];
        parser.Feed(first, 0, first.Length, t);
        Assert.False(parser.TryParse(out _));
        parser.Feed(second, 0, second.Length, t.AddSeconds(1));
        Assert.True(parser.TryParse(out var earlier));
        Assert.Equal(t, earlier!.TimestampUtc);
        Assert.Equal(first.Length, parser.ConsumedBytes);
        Assert.True(parser.TryParse(out var later));
        Assert.Equal(t.AddSeconds(1), later!.TimestampUtc);
        Assert.Equal(first.Length + second.Length, parser.ConsumedBytes);
        Assert.False(parser.TryParse(out _));
    }

    [Fact]
    public void OnlyValidReadingsAdvanceTicksAndAnActualClockStepBackIsFollowed()
    {
        var parser = new ConfigurableAsciiParser(new ProtocolConfig());
        var t = _system.UtcNow;
        void Feed(string text, DateTime at)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            parser.Feed(bytes, 0, bytes.Length, at);
        }
        Feed("1\nbad\n2\n#comment\n3\n", t);
        Feed("4\n", t.AddTicks(1)); // 比上一块晚，仍落在上一块的读数中间
        Feed("5\n", t.AddTicks(3)); // 与上一条读数重叠
        Feed("6\n", t.AddTicks(3)); // 与上一块相同
        Feed("7\n8\n", t.AddSeconds(-1));
        Feed("9\n", t.AddSeconds(1));
        var times = new List<DateTime>();
        while (parser.TryParse(out var reading)) times.Add(reading!.TimestampUtc);
        var back = t.AddSeconds(-1);
        Assert.Equal(new[] { t, t.AddTicks(1), t.AddTicks(2), t.AddTicks(3), t.AddTicks(4), t.AddTicks(5),
            back, back.AddTicks(1), t.AddSeconds(1) }, times);
        Assert.Equal(1, parser.RejectedFrameCount);
    }

    [Fact]
    public void NewSegmentDropsTheOldPartialLineAndPositionButRetainsDiagnostics()
    {
        var parser = new ConfigurableAsciiParser(new ProtocolConfig());
        var t = _system.UtcNow;
        var first = "bad\n1\n2"u8.ToArray();
        parser.Feed(first, 0, first.Length, t);
        Assert.True(parser.TryParse(out _));
        Assert.False(parser.TryParse(out _));
        Assert.Equal(first.Length - 1, parser.ConsumedBytes);
        parser.Reset();
        Assert.Equal(0, parser.ConsumedBytes);
        parser.Feed("3\n"u8.ToArray(), 0, 2, t);
        Assert.True(parser.TryParse(out var reading));
        Assert.Equal([3d], reading!.ChannelValues);
        Assert.Equal(t.AddTicks(1), reading.TimestampUtc); // 自动重连仍是同一会话
        Assert.Equal(2, parser.ConsumedBytes);
        Assert.Equal(1, parser.RejectedFrameCount);
        Assert.Contains(parser.Records.Drain(), r => r.Outcome == ParseOutcome.Rejected);
    }

    [Fact]
    public void ClockGoingBackAcrossAnUnfinishedSegmentStillUsesTheActualBlockTimes()
    {
        var parser = new ConfigurableAsciiParser(new ProtocolConfig());
        var t = _system.UtcNow;
        parser.Feed("1\n2\n"u8.ToArray(), 0, 4, t);
        Assert.True(parser.TryParse(out _));
        Assert.True(parser.TryParse(out _));
        parser.Feed("3"u8.ToArray(), 0, 1, t.AddMilliseconds(500));
        Assert.False(parser.TryParse(out _));
        parser.Reset();
        parser.Feed("4\n"u8.ToArray(), 0, 2, t);
        Assert.True(parser.TryParse(out var reading));
        Assert.Equal([4d], reading!.ChannelValues);
        Assert.Equal(t, reading.TimestampUtc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(-30)]
    public void CtmKeepsTheDeviceTimeAndOnlyTakesTheDateFromTheClock(int jumpDays)
    {
        var clock = Started();
        var parser = ParserFactory.Create(ProtocolConfig.CreateCtmbs3X2000(), clock);
        MagnetometerReading Read(string hhmmss)
        {
            const string rest = " SC01 X122PWZK0000 07 4 3125 3124 3123 3129 1.23 2.34 3.45 4.56";
            var body = $"72 {hhmmss}{rest}";
            var frame = Encoding.ASCII.GetBytes($"$72\n{body}\nack\n");
            parser.Feed(frame, 0, frame.Length);
            Assert.True(parser.TryParse(out var reading));
            return reading!;
        }

        Assert.Equal(new DateTime(2026, 12, 26, 9, 0, 3, DateTimeKind.Utc), Read("090003").Timestamp);
        _system.Advance(TimeSpan.FromHours(1));
        _system.Jump(TimeSpan.FromDays(jumpDays));
        Assert.Equal(new DateTime(2026, 12, 26, 10, 0, 3, DateTimeKind.Utc), Read("100003").Timestamp);
        // 跨午夜的修正照旧。
        _system.Advance(TimeSpan.FromHours(14) + TimeSpan.FromSeconds(1));
        Assert.Equal(new DateTime(2026, 12, 26, 23, 59, 59, DateTimeKind.Utc), Read("235959").Timestamp);
        Assert.Equal(new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc), Read("000000").Timestamp);
    }
}

/// <summary>要替换进程的本地时区，不能与其他用例同时运行。</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LocalTimeZoneTests
{
    public const string Name = "替换本地时区";
}

[Collection(LocalTimeZoneTests.Name)]
public class AcquisitionClockTimeZoneTests
{
    private readonly ManualClock _system = new();

    [Fact]
    public void AdjacentFramesCrossTheAutumnTransitionInUtcOrder()
    {
        using var local = new LocalZone("America/New_York");
        var transition = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        var parser = new AsciiLineParser();
        parser.Feed("1\n2\n"u8.ToArray(), 0, 4, transition.AddTicks(-1));
        Assert.True(parser.TryParse(out var first));
        Assert.True(parser.TryParse(out var second));
        Assert.True(first!.Timestamp > second!.Timestamp);
        Assert.Equal(transition.AddTicks(-1), first.TimestampUtc);
        Assert.Equal(transition, second.TimestampUtc);
    }

    [Fact]
    public void ChangingTheTimeZoneIsNotAJump()
    {
        var clock = new AcquisitionClock(_system);
        var jumps = 0;
        clock.Jumped += _ => jumps++;
        clock.BeginSession();
        foreach (var zone in new[] { "Asia/Shanghai", "America/New_York", "UTC" })
        {
            using var local = new LocalZone(zone);
            _system.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(_system.UtcNow, clock.UtcNow);
            Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(_system.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(zone)).Ticks, clock.Now.Ticks);
        }
        Assert.Equal(0, jumps);
    }

    [Theory]
    [InlineData("2026-11-01T05:30:00Z", true, false)] // 夏令时结束：01:30 出现两次，这是第一次
    [InlineData("2026-11-01T06:30:00Z", false, false)] // 第二次
    [InlineData("2026-03-08T07:30:00Z", true, false)]
    [InlineData("2026-11-01T05:30:00Z", true, true)]
    [InlineData("2026-11-01T06:30:00Z", false, true)]
    public void TheOverlappingHourStillConvertsBackToTheSameUtcTime(string utcText, bool daylight, bool jumped)
    {
        using var local = new LocalZone("America/New_York");
        var utc = DateTime.Parse(utcText, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        _system.Advance(utc - _system.UtcNow);
        var clock = new AcquisitionClock(_system);
        clock.BeginSession();
        if (jumped) _system.Jump(TimeSpan.FromHours(-8));

        var now = clock.Now;
        Assert.Equal(utc.ToLocalTime().ToBinary(), now.ToBinary());
        Assert.Equal(daylight, now.IsDaylightSavingTime());
        Assert.Equal(utc, now.ToUniversalTime()); // 保存时换算回 UTC 不会差一小时
    }

    /// <summary>换掉 .NET 缓存的本地时区，释放时恢复；不改电脑设置。</summary>
    private sealed class LocalZone : IDisposable
    {
        private static readonly FieldInfo Cache = typeof(TimeZoneInfo).GetField("s_cachedData", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? _previous = Cache.GetValue(null);

        public LocalZone(string id)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            var data = Activator.CreateInstance(Cache.FieldType, nonPublic: true)!;
            Cache.FieldType.GetField("_localTimeZone", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(data, zone);
            Cache.SetValue(null, data);
            Assert.Same(zone, TimeZoneInfo.Local);
        }

        public void Dispose() => Cache.SetValue(null, _previous);
    }
}
