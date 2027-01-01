using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Dapper;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>不用界面，直接从真实 TCP 对端送入字节，按接纳顺序和 SQLite 自增 ID 分别核对。</summary>
public sealed partial class HeadlessAcquisitionTests : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"headless-{Guid.NewGuid():N}");
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ManualClock _time = new();
    private readonly ConcurrentQueue<MagnetometerReading> _accepted = new();
    private DatabaseInitializer _database = null!;
    private DataBus _bus = null!;
    private SqliteStorageService _storage = null!;
    private AcquisitionEngine? _instance;
    private AcquisitionEngine Engine => _instance ??= new AcquisitionEngine(_bus, _storage, _time);
    private int _ended, _stopped;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _database = new DatabaseInitializer(Path.Combine(_directory, "readings.db"));
        await _database.InitializeAsync();
        _bus = new DataBus { Clock = new AcquisitionClock(_time) };
        _storage = new SqliteStorageService(_database, _bus);
        _bus.ReadingReceived += _accepted.Enqueue;
        _bus.SessionEnded += _ => Interlocked.Increment(ref _ended);
        _bus.AcquisitionStopped += () => Interlocked.Increment(ref _stopped);
        _listener.Start();
    }

    public async Task DisposeAsync()
    {
        try { await Engine.StopAsync().WaitAsync(Limit); }
        finally
        {
            _listener.Stop();
            _storage.Dispose();
            TestPools.Clear(_database.DatabasePath);
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static OrthogonalityParams JointProfile() => new()
    {
        Unit = "nT", SampleCount = 48, Offset = [1, 2, 3],
        Joint = new JointAlignment(new OrthogonalityParams { Unit = "nT", SampleCount = 48, Offset = [4, 5, 6] },
            [0, -1, 0, 1, 0, 0, 0, 0, 1], [3, 4, 5], 50000, 48, 48, 12)
    };

    [Fact]
    public async Task JointDisplay_HeadlessSnapshotCannotCrossLayoutsWithTheSameUnitsAndProtocolId()
    {
        var displayed = new ConcurrentQueue<MagnetometerReading>();
        _bus.ProcessedReadingReceived += displayed.Enqueue;
        var protocol = ProtocolConfig.CreateDefaultAsciiDualTriaxial();
        Engine.SetDisplay(new(correct: true, first: JointProfile(), firstChannels: "0,1,2", secondChannels: "3,4,5"));
        using (await StartAsync("40,50,60,10,20,30\n"u8.ToArray(), protocol))
            await Engine.StopAsync().WaitAsync(Limit);
        Assert.Equal(new double[] { 39, 48, 57, -12, 10, 29 }, Assert.Single(displayed).ChannelValues);

        string[] names = ["X2", "X1", "Y2", "Y1", "Z2", "Z1"];
        for (int i = 0; i < names.Length; i++) protocol.FieldMappings[i].Name = names[i];
        using var peer = await StartAsync("10,40,20,50,30,60\n"u8.ToArray(), protocol);
        var id = Engine.SaveState.SessionId!;
        await Engine.StopAsync().WaitAsync(Limit);
        double[] raw = [10, 40, 20, 50, 30, 60];
        Assert.Equal(raw, Assert.Single(await _storage.GetReadingsAsync(id)).ChannelValues);
        Assert.Equal(2, displayed.Count);
        Assert.Equal(raw, displayed.Last().ChannelValues);
        Assert.False(displayed.Last().IsOrthogonalityCorrected);
        Assert.Contains("协议", Engine.LastDiagnostic);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task Display_ZeroAcceptedFramesStillBindTheSessionLayout(bool setWhileRunning, bool changeLayout, bool joint)
    {
        var displayed = new ConcurrentQueue<MagnetometerReading>();
        _bus.ProcessedReadingReceived += displayed.Enqueue;
        var protocol = ProtocolConfig.CreateDefaultAsciiDualTriaxial();
        var profile = JointProfile();
        var second = joint ? null : profile.Joint!.Second;
        if (!joint) profile.Joint = null;
        var settings = new AcquisitionDisplay(correct: true, first: profile, second: second,
            firstChannels: "0,1,2", secondChannels: "3,4,5");
        if (!setWhileRunning) Engine.SetDisplay(settings);
        // 覆盖完全无字节、只有错误行两种会话。两者都不会触发读数回调。
        using (await StartAsync(setWhileRunning ? "bad\n"u8.ToArray() : [], protocol))
        {
            if (setWhileRunning) Engine.SetDisplay(settings);
            await Engine.StopAsync().WaitAsync(Limit);
        }
        Assert.Empty(displayed);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), []);

        if (changeLayout)
        {
            string[] names = ["X2", "X1", "Y2", "Y1", "Z2", "Z1"];
            for (int i = 0; i < names.Length; i++) protocol.FieldMappings[i].Name = names[i];
        }
        double[] raw = changeLayout ? [10, 40, 20, 50, 30, 60] : [40, 50, 60, 10, 20, 30];
        double[] corrected = (joint, changeLayout) switch
        {
            (true, true) => [-12, 39, 10, 48, 29, 57],
            (true, false) => [39, 48, 57, -12, 10, 29],
            (false, true) => [6, 39, 15, 48, 24, 57],
            (false, false) => [39, 48, 57, 6, 15, 24]
        };
        var frame = changeLayout ? "10,40,20,50,30,60\n"u8.ToArray() : "40,50,60,10,20,30\n"u8.ToArray();
        using var peer = await StartAsync(frame, protocol);
        var id = Engine.SaveState.SessionId!;
        await WaitUntilAsync(() => displayed.Count == 1);
        var first = Assert.Single(displayed);
        Assert.Equal(changeLayout ? raw : corrected, first.ChannelValues);
        Assert.Equal(!changeLayout, first.IsOrthogonalityCorrected);
        if (changeLayout)
        {
            Assert.Contains("协议", Engine.LastDiagnostic);
            // 运行中显式换成当前布局对应的新快照，下一帧即可应用。
            Engine.SetDisplay(new(correct: true, first: profile, second: second, firstChannels: "1,3,5", secondChannels: "0,2,4"));
        }
        await peer.GetStream().WriteAsync(frame);
        await WaitForBytesAsync(2 * frame.Length);
        await Engine.StopAsync().WaitAsync(Limit);
        Assert.Equal(2, displayed.Count);
        Assert.Equal(corrected, displayed.Last().ChannelValues);
        Assert.Equal(raw, displayed.Last().OriginalChannelValues);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync(), s => s.Id == id), [raw, raw]);
        Assert.All(_accepted, r => Assert.False(r.IsOrthogonalityCorrected));
        Assert.False(await _storage.HasCorrectedReadingsAsync(id));
    }

    [Fact]
    public async Task JointDisplay_OnlyTransformsTheDisplayStreamAndPreservesFirstAndLastFrames()
    {
        var profile = JointProfile();
        var displayed = new ConcurrentQueue<MagnetometerReading>();
        _bus.ProcessedReadingReceived += displayed.Enqueue;
        Engine.SetDisplay(new(correct: true, first: profile, firstChannels: "3,4,5", secondChannels: "0,1,2"));
        var frame = "10,20,30,40,50,60\n"u8.ToArray();
        using var peer = await StartAsync(frame, ProtocolConfig.CreateDefaultAsciiDualTriaxial());
        await WaitUntilAsync(() => displayed.Count == 1);
        var first = Assert.Single(displayed);
        double[] raw = [10, 20, 30, 40, 50, 60];
        Assert.Equal(new double[] { -12, 10, 29, 39, 48, 57 }, first.ChannelValues);
        Assert.Equal(raw, first.OriginalChannelValues);
        Assert.True(first.IsOrthogonalityCorrected);
        Assert.Equal(Assert.Single(_accepted).TimestampUtc, first.TimestampUtc);

        Engine.SetDisplay(new(correct: true, first: profile, firstChannels: "3,4,5", secondChannels: "0,1,3"));
        await peer.GetStream().WriteAsync(frame);
        await WaitUntilAsync(() => displayed.Count == 2);
        Assert.Contains("重叠", Engine.LastDiagnostic);
        Engine.SetDisplay(new(correct: false, first: profile, firstChannels: "3,4,5", secondChannels: "0,1,2"));
        await peer.GetStream().WriteAsync(frame);
        await WaitForBytesAsync(3 * frame.Length);
        await Engine.StopAsync().WaitAsync(Limit);
        Assert.Equal(3, displayed.Count);
        Assert.All(displayed.Skip(1), row =>
        {
            Assert.Equal(raw, row.ChannelValues);
            Assert.False(row.IsOrthogonalityCorrected);
        });
        Assert.All(_accepted, row => Assert.False(row.IsOrthogonalityCorrected));
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, [raw, raw, raw]);
        Assert.False(await _storage.HasCorrectedReadingsAsync(session.Id));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ImmediateFirstFrameAndMixedInputMatchTheOriginalAcquisition(bool binary, bool record)
    {
        // 与 App.Tests 的 AcquisitionBoundaryTests 使用同一组输入，含坏帧和残尾。
        var protocol = binary ? ProtocolConfig.CreateDefaultBinaryTriaxialSegments() : ProtocolConfig.CreateDefaultAsciiTriaxial();
        var first = binary ? Convert.FromHexString("AA550C0000C8420000004000004040390DAA55") : "00100.00,2,3\r\n4,"u8.ToArray();
        var rest = binary ? Convert.FromHexString("0C000080400000A0400000C040AC0D" +
            "AA550C0000F0C00000004100001041D30DAA550C000000000000304100004041830DAA55")
            : ",6\r\n-7.5,8,9\n0,11,12\n13,14"u8.ToArray();
        var recorder = record ? new PausedRecorder() : null;
        recorder?.Release.TrySetResult();
        using var peer = await StartAsync(first, protocol, recorder, record: record);
        await peer.GetStream().WriteAsync(rest);
        await WaitForBytesAsync(first.Length + rest.Length);
        await Engine.StopAsync().WaitAsync(Limit);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, [[100, 2, 3], [-7.5, 8, 9], [0, 11, 12]]);
        recorder?.CheckSegments([[.. first, .. rest]]);
        Assert.True(Engine.ParseErrors > 0);
        Assert.Equal(protocol.DerivedChannelNames, session.ChannelNames);
        Assert.Equal(protocol.DerivedChannelUnits, session.ChannelUnits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameClockSampleIncludesTheLastFrameInTheSession(bool smallSync)
    {
        var start = _time.UtcNow;
        using var peer = await StartAsync("1,2,3\n4,5,6\n7,8,9\n"u8.ToArray());
        if (smallSync)
        {
            _time.Jump(TimeSpan.FromSeconds(-1));
            await peer.GetStream().WriteAsync("7,8,0\n"u8.ToArray());
            await WaitForBytesAsync(24);
        }
        await Engine.StopAsync().WaitAsync(Limit);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, smallSync
            ? [[1, 2, 3], [4, 5, 6], [7, 8, 9], [7, 8, 0]]
            : [[1, 2, 3], [4, 5, 6], [7, 8, 9]]);
        Assert.Equal(start.AddTicks(2), session.EndedAtUtc);
    }

    [Fact]
    public async Task SlowRecorderKeepsReceiptTimesAndConcurrentStopsDrainOneTail()
    {
        var recorder = new PausedRecorder();
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        var first = "1,2,3\n4,5,"u8.ToArray();
        var rest = "6\n7,8,9\n"u8.ToArray();
        var start = _time.UtcNow;
        using var peer = await StartAsync(first, protocol, recorder);
        try
        {
            await recorder.Entered.Task.WaitAsync(Limit);
            protocol.FieldMappings[0].Scale = 100; // 采集开始后更改草稿，不能改变还在排队的字节的含义。
            _time.Advance(TimeSpan.FromSeconds(2));
            _time.Jump(TimeSpan.FromHours(-8));
            await peer.GetStream().WriteAsync(rest);
            await WaitForBytesAsync(first.Length + rest.Length);
            Assert.Empty(_accepted);
            Assert.Equal(0, Engine.SaveState.Accepted);
            _time.Advance(TimeSpan.FromSeconds(1));
            var stop = Engine.StopAsync();
            await WaitUntilAsync(() => Engine.IsStoppedUnsaved);
            var again = Engine.StopAsync();
            Assert.False(stop.IsCompleted);
            Assert.False(again.IsCompleted);
            Assert.True(_bus.IsLiveAcquisitionActive);
            _time.Advance(TimeSpan.FromMinutes(10));
            recorder.Release.TrySetResult();
            await Task.WhenAll(stop, again).WaitAsync(Limit);
        }
        finally { recorder.Release.TrySetResult(); }

        Assert.Equal(1, _ended);
        Assert.Equal(1, _stopped);
        recorder.CheckSegments([[.. first, .. rest]]);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, [[1, 2, 3], [4, 5, 6], [7, 8, 9]]);
        Assert.Equal(start.AddSeconds(3), session.EndedAtUtc);
        Assert.Equal(TimeSpan.FromHours(-8), Assert.Single(session.ClockJumps).Change);
        var completed = start.AddSeconds(2);
        Assert.Equal(new[] { start, completed, completed.AddTicks(1) }, _accepted.Select(r => r.TimestampUtc));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("7,8", 3)]
    [InlineData("\n", 1)]
    public async Task CrProtocolOnlyIgnoresThePairedLfAtSegmentEnd(string tail, int expectedPartial)
    {
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        protocol.AsciiLineEnding = "\r";
        Engine.DiagnosticsChanged += () => { }; // 保留分段诊断，检查实际字节数。
        using (var peer = await StartAsync("1,2,3\r"u8.ToArray(), protocol, reconnect: true))
        {
            await peer.GetStream().WriteAsync("\n"u8.ToArray());
            await WaitForBytesAsync(7);
        }
        using var again = await _listener.AcceptTcpClientAsync().WaitAsync(Limit);
        await again.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes("4,5,6\r\n" + tail));
        await WaitForBytesAsync(14 + tail.Length);
        await Engine.StopAsync().WaitAsync(Limit);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), [[1, 2, 3], [4, 5, 6]]);
        var partials = Engine.DrainDiagnostics().Records.Where(r => r.Detail.Contains("残帧")).ToArray();
        Assert.Equal(expectedPartial == 0 ? 0 : 1, Engine.ParseErrors);
        if (expectedPartial == 0) Assert.Empty(partials);
        else Assert.Equal(expectedPartial, Assert.Single(partials).ByteCount);
    }

    [Fact]
    public async Task DisconnectAndStopReportEachPartialFrameBeforeAnotherBlockArrives()
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Engine.DiagnosticsChanged += () => { if (Engine.ParseErrors > 0) changed.TrySetResult(); };
        using (var peer = await StartAsync("1,2,3\n4,5"u8.ToArray(), reconnect: true)) { }
        using var again = await _listener.AcceptTcpClientAsync().WaitAsync(Limit);
        await changed.Task.WaitAsync(Limit); // 新段还没有任何字节
        var first = Assert.Single(Engine.DrainDiagnostics().Records, r => r.Detail.Contains("残帧"));
        Assert.Equal(3, first.ByteCount);
        Assert.Contains("3 字节", first.Detail);
        await again.GetStream().WriteAsync("7,8,9\n10,1"u8.ToArray());
        await WaitForBytesAsync(19);
        await Engine.StopAsync().WaitAsync(Limit);
        var second = Assert.Single(Engine.DrainDiagnostics().Records, r => r.Detail.Contains("残帧"));
        Assert.Equal(4, second.ByteCount);
        Assert.Contains("4 字节", second.Detail);
        Assert.Equal(2, Engine.ParseErrors);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), [[1, 2, 3], [7, 8, 9]]);
    }

    [Fact]
    public async Task QueuedHalfFrameCannotCrossAReconnectOrAManualRestart()
    {
        var recorder = new PausedRecorder();
        var first = "1,2,3\n4,5,"u8.ToArray();
        var next = "6\n7,8,9\n10,11,"u8.ToArray();
        string? id;
        try
        {
            using (var peer = await StartAsync(first, recorder: recorder, reconnect: true))
            {
                id = Engine.SaveState.SessionId;
                Assert.NotNull(id);
                await recorder.Entered.Task.WaitAsync(Limit);
            }
            using var reconnected = await _listener.AcceptTcpClientAsync().WaitAsync(Limit);
            await reconnected.GetStream().WriteAsync(next);
            await WaitForBytesAsync(first.Length + next.Length);
            Assert.Equal(id, Engine.SaveState.SessionId);
            Assert.Empty(_accepted);
            recorder.Release.TrySetResult();
            await Engine.StopAsync().WaitAsync(Limit);
        }
        finally { recorder.Release.TrySetResult(); }
        recorder.CheckSegments([first, next]);
        var original = Assert.Single(await _storage.GetSessionsAsync());
        Assert.Equal(id, original.Id);
        await CheckRowsAsync(original, [[1, 2, 3], [7, 8, 9]]);
        // 两段都在同一次时钟采样内，序号增量跨段连续，手动重开才清零。
        Assert.Equal(new[] { _time.UtcNow, _time.UtcNow.AddTicks(1) }, _accepted.Select(r => r.TimestampUtc));

        _accepted.Clear();
        using var fresh = await StartAsync("12\n13,14,15\n"u8.ToArray());
        await Engine.StopAsync().WaitAsync(Limit);
        var sessions = await _storage.GetSessionsAsync();
        Assert.Equal(2, sessions.Count);
        Assert.Equal(2, sessions.Single(s => s.Id == id).TotalReadings);
        await CheckRowsAsync(sessions.Single(s => s.Id != id), [[13, 14, 15]]);
        Assert.Equal(_time.UtcNow, Assert.Single(_accepted).TimestampUtc);
        Assert.Equal(2, _ended);
        Assert.Equal(2, _stopped);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    public async Task RefusedFramesRemainVisibleAcrossStopAndRetry(bool drainFirst, int frames)
    {
        var bytes = "1,2,3\n4,5,6\n7,8,9\n"u8[..(6 * frames)].ToArray();
        var recorder = new PausedRecorder();
        recorder.Release.TrySetResult();
        using var peer = await StartAsync([], recorder: recorder);
        using var db = SqliteConnections.Open(_database.ConnectionString);
        await db.ExecuteAsync("CREATE TRIGGER refuse BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'test fault'); END;");
        using var allowParser = new ManualResetEventSlim();
        using var allowNotification = new ManualResetEventSlim();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _bus.ReadingReceived += _ =>
        {
            first.TrySetResult();
            allowParser.Wait(Limit + Limit);
        };
        // 会话先收到停收通知。暂缓返回，让解析在引擎收到同一通知之前完成。
        Engine.SaveChanged += () =>
        {
            if (Engine.SaveState.Failure != null && failure.TrySetResult() && drainFirst)
                allowNotification.Wait(Limit + Limit);
        };
        _bus.ConnectionChanged += connection =>
        {
            if (connection == null) drained.TrySetResult(Engine.DatabaseFault == null);
        };
        try
        {
            Task stopping;
            var turn = _database.WriteTurns.Turn;
            await turn.WaitAsync();
            try
            {
                await peer.GetStream().WriteAsync(bytes);
                await WaitForBytesAsync(bytes.Length);
                await first.Task.WaitAsync(Limit);
                stopping = Engine.StopAsync();
                await WaitUntilAsync(() => Engine.IsStoppedUnsaved);
            }
            finally { turn.Release(); }
            await failure.Task.WaitAsync(Limit);
            if (!drainFirst) await WaitUntilAsync(() => Engine.DatabaseFault != null);
            allowParser.Set();
            Assert.Equal(drainFirst, await drained.Task.WaitAsync(Limit));
            allowNotification.Set();
            await Assert.ThrowsAsync<IOException>(() => stopping.WaitAsync(Limit));
            Assert.Equal(1, Engine.SaveState.Pending);
            Assert.Equal(bytes.Length - 6, Engine.UnacceptedBytes);
            Assert.Equal(0, Engine.ParseErrors);
            recorder.CheckSegments([bytes]);
        }
        finally
        {
            allowParser.Set();
            allowNotification.Set();
            await db.ExecuteAsync("DROP TRIGGER refuse;");
            await Engine.RetryAsync().WaitAsync(Limit);
        }
        Assert.Equal(bytes.Length - 6, Engine.UnacceptedBytes);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), [[1, 2, 3]]);
    }

    [Fact]
    public async Task NormalStopWithoutRefusedFramesReportsNoMissingBytes()
    {
        using var peer = await StartAsync("1,2,3\n4,5,6\n"u8.ToArray());
        await Engine.StopAsync().WaitAsync(Limit);
        Assert.Equal(0, Engine.UnacceptedBytes);
        await CheckRowsAsync(Assert.Single(await _storage.GetSessionsAsync()), [[1, 2, 3], [4, 5, 6]]);
    }

    [Fact]
    public async Task SqliteFailureDrainsReceivedBlocksButRetryOnlySavesTheUncommittedReading()
    {
        var first = "1,2,3\n"u8.ToArray();
        var pending = "4,5,6\n"u8.ToArray();
        var tail = "7,8,9\n"u8.ToArray();
        var recorder = new PausedRecorder(first.Length + pending.Length);
        using var peer = await StartAsync(first, recorder: recorder);
        await WaitUntilAsync(() => Engine.SaveState.Saved == 1);
        using var db = SqliteConnections.Open(_database.ConnectionString);
        await db.ExecuteAsync("CREATE TRIGGER fail_live BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;");
        try
        {
            var turn = _database.WriteTurns.Turn;
            await turn.WaitAsync();
            try
            {
                _time.Advance(TimeSpan.FromSeconds(1));
                await peer.GetStream().WriteAsync(pending);
                await WaitUntilAsync(() => _storage.WriteStatus.PendingReadings == 1);
                Assert.Equal(2, Engine.SaveState.Accepted);
                Assert.Equal(1, Engine.SaveState.Saved);
                // 后一帧已经收齐，仍在记录环节等待；这时让前一批事务失败。
                await peer.GetStream().WriteAsync(tail);
                await WaitForBytesAsync(first.Length + pending.Length + tail.Length);
                await recorder.Entered.Task.WaitAsync(Limit);
            }
            finally { turn.Release(); }
            await WaitUntilAsync(() => Engine.IsStoppedUnsaved && !Engine.SaveState.Recording);
            recorder.Release.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => Engine.StopAsync().WaitAsync(Limit));
            Assert.True(_bus.IsLiveAcquisitionActive);
            Assert.Equal(0, _stopped);
            Assert.Equal(1, Engine.SaveState.Pending);
            var failure = Assert.IsType<AcquisitionFault>(Engine.DatabaseFault);
            Assert.Equal(AcquisitionFaultSource.Database, failure.Source);
            Assert.Contains("disk failure", failure.Reason);
            Assert.Same(Engine.SaveState.Failure, Engine.StopError);
            Assert.Contains("disk failure", Engine.StopError!.Message);
            Assert.Equal(Engine.SaveState.SessionId, failure.Location);
            Assert.Equal(2, failure.AcceptedReadings);
            Assert.Equal(1, failure.SavedReadings);
            Assert.Equal(1, failure.Segment);
            Assert.Equal(first.Length + pending.Length + tail.Length, failure.ByteOffset);
            Assert.Equal(tail.Length, Engine.UnacceptedBytes);
            Assert.Null(Assert.Single(await _storage.GetSessionsAsync()).EndedAt);
            Assert.Equal(1, await db.ExecuteScalarAsync<long>("SELECT count(*) FROM readings"));
            recorder.CheckSegments([[.. first, .. pending, .. tail]]);
            _time.Advance(TimeSpan.FromHours(1));
        }
        finally
        {
            recorder.Release.TrySetResult();
            await db.ExecuteAsync("DROP TRIGGER fail_live;");
            await Engine.RetryAsync().WaitAsync(Limit);
        }
        recorder.CheckSegments([[.. first, .. pending, .. tail]]);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        await CheckRowsAsync(session, [[1, 2, 3], [4, 5, 6]]);
        Assert.Equal(TimeSpan.FromSeconds(1), session.Duration);
        Assert.Equal(1, _ended);
        Assert.Equal(1, _stopped);
    }

    [Fact]
    public async Task ReceiveTimeoutReportsTheFirstMissingBlockAndDrainsTheWholePrefix()
    {
        _instance = new AcquisitionEngine(_bus, _storage, _time, 5 * (ReceiveQueue.BlockOverhead + 1), TimeSpan.FromMilliseconds(100));
        var recorder = new PausedRecorder();
        using var peer = await StartAsync("1"u8.ToArray(), recorder: recorder);
        try
        {
            await recorder.Entered.Task.WaitAsync(Limit);
            int count = 1;
            foreach (byte value in ",2,3\n4"u8.ToArray())
            {
                await peer.GetStream().WriteAsync(new byte[] { value });
                await WaitForBytesAsync(++count);
            }
            await WaitUntilAsync(() => Engine.IsStoppedUnsaved);
            var fault = Assert.IsType<AcquisitionFault>(Engine.ReceiveFault);
            Assert.Equal(AcquisitionFaultSource.ReceiveBacklog, fault.Source);
            Assert.Equal(1, fault.Segment);
            Assert.Equal(7, fault.BlockSequence);
            Assert.Equal(6, fault.ByteOffset);
            Assert.Empty(_accepted);
            Assert.Equal(0, Engine.UnacceptedBytes); // 仍在排队的 6 字节不能提前报成损失。
        }
        finally { recorder.Release.TrySetResult(); }
        await Engine.StopAsync().WaitAsync(Limit);
        recorder.CheckSegments(["1,2,3\n"u8.ToArray()]);
        Assert.Equal(1, Engine.UnacceptedBytes);
        Assert.Equal(1, Engine.SaveState.Saved);
        Assert.Equal(1, Assert.Single(await _storage.GetSessionsAsync()).TotalReadings);
    }

    [Fact]
    public async Task AFailedAppendStopsReceptionWithoutParsingOrReplayingTheFailedBlock()
    {
        var recorder = new RejectAfterFirstFrame();
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: recorder);
        await WaitUntilAsync(() => Engine.SaveState.Accepted == 1);
        await peer.GetStream().WriteAsync("4,5,6\n"u8.ToArray());
        await WaitUntilAsync(() => !Engine.IsActive);
        var fault = Assert.IsType<AcquisitionFault>(Engine.ReceiveFault);
        Assert.Equal(AcquisitionFaultSource.Recording, fault.Source);
        Assert.Equal(1, fault.Segment);
        Assert.Equal(recorder.FailedSequence, fault.BlockSequence);
        Assert.Equal(6, fault.ByteOffset);
        Assert.Equal(recorder.Location, fault.Location);
        Assert.Contains("模拟追加失败", fault.Reason);
        Assert.Null(Engine.DatabaseFault);
        Assert.Equal(Engine.ReceivedBytes - 6, Engine.UnacceptedBytes);
        Assert.Equal(1, Engine.SaveState.Accepted);
        Assert.Equal(1, Engine.SaveState.Saved);
        await Engine.RetryAsync();
        Assert.Equal(recorder.FailedSequence, recorder.Calls);
        var session = Assert.Single(await _storage.GetSessionsAsync());
        Assert.Equal([1d, 2, 3], Assert.Single(await _storage.GetReadingsAsync(session.Id)).ChannelValues);
    }

    [Fact]
    public async Task ThrowingRecorderLocationCannotHideAppendFailureOrBreakCleanup()
    {
        using var peer = await StartAsync("1,2,3\n"u8.ToArray(), recorder: new BrokenRecorder());
        await WaitUntilAsync(() => !Engine.IsActive);
        await Engine.StopAsync().WaitAsync(Limit);
        var failure = Assert.IsType<AcquisitionFault>(Engine.ReceiveFault);
        Assert.Equal(AcquisitionFaultSource.Recording, failure.Source);
        Assert.Contains("追加失败", failure.Reason);
        Assert.Equal(0, failure.ByteOffset);
        Assert.Equal(0, Engine.SaveState.Accepted);
        Assert.NotNull(Assert.Single(await _storage.GetSessionsAsync()).EndedAtUtc);
    }

    private sealed class BrokenRecorder : IBlockRecorder
    {
        public string Location => throw new IOException("路径不可读");
        public ValueTask AppendAsync(ReceivedBlock block) => throw new IOException("追加失败");
    }

    private sealed class RejectAfterFirstFrame : IBlockRecorder
    {
        public string Location => "rx-0001.bin";
        private int _bytes;
        public long FailedSequence { get; private set; }
        public long Calls { get; private set; }
        public ValueTask AppendAsync(ReceivedBlock block)
        {
            Calls++;
            if (_bytes >= 6)
            {
                FailedSequence = block.Sequence;
                throw new IOException("模拟追加失败");
            }
            _bytes += block.Data.Length;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ConnectionFailureIdentifiesTheEndpointBeforeTheFirstBlock()
    {
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _listener.Stop();
        await Assert.ThrowsAsync<SocketException>(() => Engine.StartAsync(new ConnectionFactory(),
            new ConnectionConfig { Type = ConnectionType.Tcp, IpAddress = "127.0.0.1", Port = port, AutoReconnect = false },
            ProtocolConfig.CreateDefaultAsciiTriaxial(), 100, new PausedRecorder()));
        var fault = Assert.IsType<AcquisitionFault>(Engine.ConnectionFault);
        Assert.Equal(AcquisitionFaultSource.Connection, fault.Source);
        Assert.Equal($"127.0.0.1:{port}", fault.Location);
        Assert.NotEmpty(fault.Reason);
        Assert.Equal(0, fault.BlockSequence);
        Assert.False(Engine.IsActive);
        Assert.Null(Engine.DatabaseFault);
        Assert.Null(Engine.ReceiveFault);
    }

    private async Task<TcpClient> StartAsync(byte[] first, ProtocolConfig? protocol = null, IBlockRecorder? recorder = null,
        bool reconnect = false, bool record = true)
    {
        if (record && recorder == null)
        {
            var ready = new PausedRecorder();
            ready.Release.TrySetResult();
            recorder = ready;
        }
        var accept = _listener.AcceptTcpClientAsync();
        var start = Engine.StartAsync(new ConnectionFactory(), new ConnectionConfig
        {
            Type = ConnectionType.Tcp, IpAddress = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            AutoReconnect = reconnect, ReconnectDelayMs = 50, MaxReconnectAttempts = 2
        }, protocol ?? ProtocolConfig.CreateDefaultAsciiTriaxial(), 1000, recorder);
        if (await Task.WhenAny(accept, start).WaitAsync(Limit) == start) await start;
        var peer = await accept.WaitAsync(Limit);
        try
        {
            await peer.GetStream().WriteAsync(first); // 对端接通即发，不等 StartAsync 返回
            await start.WaitAsync(Limit);
            await WaitForBytesAsync(first.Length);
            return peer;
        }
        catch { peer.Dispose(); throw; }
    }

    private async Task WaitForBytesAsync(long count)
    {
        await WaitUntilAsync(() => Engine.ReceivedBytes >= count);
        Assert.Equal(count, Engine.ReceivedBytes);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private async Task CheckRowsAsync(SessionInfo session, double[][] expected)
    {
        var state = Engine.SaveState;
        Assert.Null(state.SessionId);
        Assert.False(state.Recording);
        Assert.Null(state.Failure);
        Assert.Null(state.WriteError);
        Assert.Null(Engine.ReceiveFault);
        Assert.Null(Engine.DatabaseFault);
        Assert.False(_bus.IsLiveAcquisitionActive);
        Assert.Null(_bus.CurrentConnection);
        Assert.NotNull(session.EndedAtUtc);
        Assert.Equal(expected.Length, state.Accepted);
        Assert.Equal(expected.Length, state.Saved);
        Assert.Equal(0, state.Pending);
        Assert.Equal(0, _storage.WriteStatus.PendingReadings);
        Assert.Equal(expected.Length, session.TotalReadings);
        Assert.Equal(expected, _accepted.Select(r => r.ChannelValues).ToArray());
        var rows = (await _storage.GetReadingsAsync(session.Id)).OrderBy(r => r.Id).ToArray();
        Assert.Equal(expected, rows.Select(r => r.ChannelValues).ToArray());
        Assert.Equal(_accepted.Select(r => r.TimestampUtc), rows.Select(r => r.TimestampUtc));
    }

    private sealed class PausedRecorder(int passBytes = 0) : IBlockRecorder
    {
        public string Location => "测试记录";
        private readonly List<(long Sequence, long Segment, DateTime ReceivedAtUtc, byte[] Data)> _blocks = [];
        private int _written;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask AppendAsync(ReceivedBlock block)
        {
            if (_written >= passBytes)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(Limit + Limit);
            }
            _blocks.Add((block.Sequence, block.Segment, block.ReceivedAtUtc, block.Data.ToArray()));
            _written += block.Data.Length;
        }

        public void CheckSegments(byte[][] expected)
        {
            Assert.NotEmpty(_blocks);
            Assert.Equal(Enumerable.Range(1, _blocks.Count).Select(i => (long)i), _blocks.Select(b => b.Sequence));
            Assert.All(_blocks, b => Assert.Equal(DateTimeKind.Utc, b.ReceivedAtUtc.Kind));
            // TCP 可以任意切包；逐字节核对所属段和内容，不能假定一次 Write 就是一个块。
            Assert.Equal(expected.SelectMany((data, i) => data.Select(value => ((long)i + 1, value))),
                _blocks.SelectMany(b => b.Data.Select(value => (b.Segment, value))));
        }
    }
}
