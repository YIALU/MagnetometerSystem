using System.Text;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Recording;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed partial class HeadlessAcquisitionTests
{
    [Fact]
    public async Task LiveCommitOverlapsHistoricalCorrectionPagingExportAndRestore()
    {
        var old = Catalog.Create();
        using (var history = await StartAsync(ConcurrentHistory.Input(), recorder: old))
            await Engine.StopAsync().WaitAsync(Limit);
        string id = Assert.Single(await _storage.GetSessionsAsync()).Id;
        var row = (await _storage.GetReadingsAsync(id)).First();
        await _storage.SaveCorrectedReadingsAsync([CorrectedReading.FromOriginal(row, [11, 2, 3], "v1")]);
        _accepted.Clear();
        var protocol = ConcurrentHistory.LiveProtocol();
        using var peer = await StartAsync([], protocol, Catalog.Create());
        string current = Engine.SaveState.SessionId!;
        byte[] data = "7,8,9\n10,11,12\n"u8.ToArray();
        await ConcurrentHistory.RunAsync(_database, _storage, Engine, id, old.Location,
            () => peer.GetStream().WriteAsync(data).AsTask());
        await WaitForBytesAsync(data.Length);
        Assert.Equal(0, peer.Available);
        await Engine.StopAsync().WaitAsync(Limit);
        double[][] expected = [[9, 8, 7], [12, 11, 10]];
        var session = await RecordingAcceptance.CheckAsync(Engine, _storage, current, protocol, expected, data);
        await CheckRowsAsync(session, expected);
    }

    [Fact]
    public async Task CtmbsAcrossUtcMidnightUsesCapturedReceiptThroughCsv()
    {
        static byte[] Frame(string time, string values)
        {
            string payload = $" {time} SC01 STATION 07 4 3125 3124 3123 3129 {values}";
            int length = payload.Length + 2;
            return Encoding.ASCII.GetBytes($"${length}\n{length}{payload}\nack\n");
        }
        var file = Catalog.Create();
        var protocol = ProtocolConfig.CreateCtmbs3X2000();
        var midnight = _time.UtcNow.Date.AddDays(1);
        _time.Advance(midnight.AddMilliseconds(-200) - _time.UtcNow);
        var first = Frame("235959", "1 2 3 4");
        var second = Frame("000000", "5 6 7 8");
        using var peer = await StartAsync(first[..^1], protocol, file);
        string id = Engine.SaveState.SessionId!;
        _time.Advance(TimeSpan.FromMilliseconds(300));
        await peer.GetStream().WriteAsync(first.AsMemory(first.Length - 1));
        await WaitUntilAsync(() => Engine.SaveState.Accepted == 1);
        _time.Advance(TimeSpan.FromMilliseconds(100));
        await peer.GetStream().WriteAsync(second);
        await WaitForBytesAsync(first.Length + second.Length);
        await Engine.StopAsync().WaitAsync(Limit);
        double[][] rows = [[1, 2, 3, 4], [5, 6, 7, 8]];
        var session = await RecordingAcceptance.CheckAsync(Engine, _storage, id, protocol, rows, [.. first, .. second]);
        await CheckRowsAsync(session, rows);
        var expected = new[] { midnight.AddSeconds(-1), midnight };
        Assert.Equal(expected, _accepted.Select(r => r.TimestampUtc));
        var reader = new RawRecordingReader(file.Location);
        var result = OfflineRestoreEngine.Restore(reader, reader.ReadProtocol()!);
        var csv = Path.Combine(_directory, "ctmbs.csv");
        OfflineCsvExporter.Save(reader, result, csv, true);
        var lines = File.ReadAllLines(csv);
        Assert.Equal(3, lines.Length);
        Assert.Equal(2, result.Valid);
        for (int n = 0; n < 2; n++)
        {
            var row = result.Rows[n];
            var received = midnight.AddMilliseconds(100 * (n + 1));
            Assert.Equal(received, row.ReceivedUtc);
            Assert.Equal(expected[n], row.TimestampUtc);
            Assert.Equal(expected[n], row.DeviceUtc);
            var fields = lines[n + 1].Split(',');
            Assert.Equal(expected[n].ToString("O"), fields[0]);
            Assert.Equal(received.ToString("O"), fields[^7]);
            Assert.Equal(fields[0], fields[^5]);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8192)]
    public async Task AsciiDeliveryPreservesEverySegmentAndTrailingPartial(int maxChunk)
    {
        var file = Catalog.Create();
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        var random = new Random(60);
        byte[] first = "00100.00,2,3\r\n100,,3\r\n#comment\r\n$ack\r\n4,5,6\r\n7,8,"u8.ToArray();
        byte[] next = "9\r\n10,11,12\r\n13,"u8.ToArray();
        using (var peer = await StartAsync([], protocol, file, reconnect: true))
            await Send(peer.GetStream(), first, 0);
        using var reconnected = await _listener.AcceptTcpClientAsync().WaitAsync(Limit);
        await Send(reconnected.GetStream(), next, first.Length);
        string id = Engine.SaveState.SessionId!;
        await Engine.StopAsync().WaitAsync(Limit);
        double[][] rows = [[100, 2, 3], [4, 5, 6], [10, 11, 12]];
        await RecordingAcceptance.CheckAsync(Engine, _storage, id, protocol, rows, first, next);
        var blocks = Blocks(file.Location, id).Where(b => b.Kind == BlockKind.Data).ToArray();
        if (maxChunk == 1) Assert.All(blocks, b => Assert.Equal(1, b.Count));
        var source = new RawRecordingReader(file.Location);
        var replay = OfflineRestoreEngine.Restore(source, source.ReadProtocol()!);
        Assert.Equal(rows, replay.Rows.Select(r => r.Values).ToArray());
        Assert.Equal(2, replay.Partial);
        Assert.Equal(_accepted.Select(r => r.TimestampUtc), replay.Rows.Select(r => r.TimestampUtc));
        Assert.Equal(new[] { 1L, 2L, 3L }, replay.Report.OriginalFrames
            .Where(f => f.Kind == RawFrameKind.Accepted).Select(f => f.Ordinal));

        async Task Send(Stream stream, byte[] bytes, int prior)
        {
            for (int at = 0; at < bytes.Length;)
            {
                int n = Math.Min(bytes.Length - at, maxChunk == 7 ? random.Next(1, 8) : maxChunk);
                await stream.WriteAsync(bytes.AsMemory(at, n));
                at += n;
                await WaitForBytesAsync(prior + at);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrongLiveProtocolCanBeCorrectedWithoutChangingTheSession(bool rejectAll)
    {
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        if (rejectAll) protocol.AsciiDelimiter = ";";
        else protocol.FieldMappings[0].Scale = 0.1;
        var file = Catalog.Create();
        byte[] input = "00100.00,2,3\r\n100,2,3\r\n100,,3\r\n"u8.ToArray();
        using var peer = await StartAsync(input, protocol, file);
        string id = Engine.SaveState.SessionId!;
        await Engine.StopAsync().WaitAsync(Limit);
        double[][] expected = rejectAll ? [] : [[10, 2, 3], [10, 2, 3]];
        var session = await RecordingAcceptance.CheckAsync(Engine, _storage, id, protocol, expected, input);
        var before = RecordingAcceptance.Snapshot(file.Location);
        var reader = new RawRecordingReader(file.Location);
        var original = OfflineRestoreEngine.Restore(reader, reader.ReadProtocol()!);
        Assert.Equal(expected, original.Rows.Select(r => r.Values).ToArray());
        Assert.Equal(rejectAll ? 3 : 1, original.Rejected);
        RecordingAcceptance.Unchanged(file.Location, before);

        var result = OfflineRestoreEngine.Restore(reader, ProtocolConfig.CreateDefaultAsciiTriaxial());
        Assert.Equal(2, result.Valid);
        Assert.All(result.Rows, r => Assert.Equal([100d, 2, 3], r.Values));
        var bad = Assert.Single(result.Diagnostics);
        Assert.Contains("为空", bad.Reason);
        Assert.Equal((1L, 23L, 8), (bad.Segment, bad.Offset, bad.Length));
        Assert.Equal(@"100,,3\r\n", reader.ReadBytes(bad.Segment, bad.Offset, bad.Length).Text);
        string csv = Path.Combine(_directory, "restored.csv");
        OfflineCsvExporter.Save(reader, result, csv);
        var exported = File.ReadAllLines(csv);
        Assert.Equal(3, exported.Length);
        Assert.All(exported.Skip(1), line => Assert.EndsWith(",100,2,3", line));
        RecordingAcceptance.Unchanged(file.Location, before);
        await CheckRowsAsync(session, expected);
        Assert.False(await _storage.HasCorrectedReadingsAsync(id));
    }

    [Fact]
    public async Task ByteOrderAndChannelOrderChangeValuesButNeverWireBytes()
    {
        static ProtocolConfig Config(bool big, bool swap)
        {
            var p = ProtocolConfig.CreateDefaultBinaryTriaxialSegments();
            p.Segments.RemoveAll(s => s.Type is SegmentType.LengthField or SegmentType.Checksum);
            var fields = p.Segments.Where(s => s.Type == SegmentType.DataField).ToArray();
            foreach (var f in fields)
            {
                f.DataType = FieldDataType.UInt16;
                f.BigEndian = big;
            }
            fields[2].Unit = "°C";
            if (swap) (fields[0].ChannelIndex, fields[2].ChannelIndex) = (2, 0);
            p.ComputeSegmentOffsets();
            return p;
        }

        byte[] input = Convert.FromHexString("AA550102030405060D");
        (bool Big, bool Swap, double[] Values)[] cases =
        [
            (false, false, [513, 1027, 1541]),
            (true, false, [258, 772, 1286]),
            (true, true, [1286, 772, 258])
        ];
        foreach (var sample in cases)
        {
            _accepted.Clear();
            var file = Catalog.Create();
            var protocol = Config(sample.Big, sample.Swap);
            using var peer = await StartAsync(input, protocol, file);
            string id = Engine.SaveState.SessionId!;
            await Engine.StopAsync().WaitAsync(Limit);
            var session = await RecordingAcceptance.CheckAsync(Engine, _storage, id, protocol, [sample.Values], input);
            Assert.Equal(sample.Swap ? "Z通道" : "X通道", session.ChannelNames[0]);
            Assert.Equal(sample.Swap ? "°C" : "nT", session.ChannelUnits[0]);
            var before = RecordingAcceptance.Snapshot(file.Location);
            var reader = new RawRecordingReader(file.Location);
            foreach (var variant in cases)
            {
                var replay = OfflineRestoreEngine.Restore(reader, Config(variant.Big, variant.Swap));
                Assert.Equal(variant.Values, Assert.Single(replay.Rows).Values);
                RecordingAcceptance.Unchanged(file.Location, before);
            }
        }
    }
}
