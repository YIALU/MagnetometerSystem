using System.Text;
using System.Text.Json;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Recording;
using Xunit.Abstractions;

namespace MagnetometerSystem.Infrastructure.Tests;

[Collection(ExclusiveTests.Name)]
public sealed partial class OfflineRestoreTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"restore-{Guid.NewGuid():N}");
    private static readonly DateTime Start = new(2026, 12, 28, 0, 0, 0, 200, DateTimeKind.Utc);
    private const string Lines = "00100.00,2,3\r\n100,2,3\r\n100,,3\r\n";
    private string _dir = null!;
    private string FileAt(string name) => Path.Combine(_dir, name);
    private RawRecordingReader Source => new(_dir);
    private byte[] _initial = [];

    private async Task MakeAsync(ProtocolConfig? protocol = null, params ReceivedBlock[] input)
    {
        var catalog = new RawRecordingCatalog(new DatabaseInitializer(Path.Combine(_root, "unused.db")));
        var file = catalog.Create();
        protocol ??= ProtocolConfig.CreateDefaultAsciiTriaxial();
        await file.PrepareAsync(new(Guid.NewGuid().ToString(), "测试", Start, protocol.ToJson(), 100,
            protocol.ParserKind == ParserKind.Ctmbs3X2000 ? "ctmbs-device-v1" : "host-receipt-v1"));
        _dir = file.Location;
        _initial = File.ReadAllBytes(FileAt("manifest.json"));
        bool sample = input.Length == 0;
        if (sample) input = [new(1, 1, Start, Encoding.ASCII.GetBytes(Lines[..14]), 5),
            new(2, 1, Start.AddSeconds(1), Encoding.ASCII.GetBytes(Lines[14..]), 10)];
        foreach (var block in input) await file.AppendAsync(block);
        if (sample)
        {
            file.IndexFrame(new(RawFrameKind.Accepted, 1, 0, 14, 1, ""));
            file.IndexFrame(new(RawFrameKind.Accepted, 1, 14, 9, 2, ""));
            file.IndexFrame(new(RawFrameKind.Rejected, 1, 23, 8, 0, "缺列"));
        }
        file.EndWriting();
        await file.CloseAsync(new(input.Sum(x => x.Data.Length), sample ? 2 : 0, sample ? 2 : 0,
            sample ? 23 : 0, "正常停止", null));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private Dictionary<string, byte[]> Snapshot() => Directory.GetFiles(_dir).ToDictionary(p => p, File.ReadAllBytes);

    private void Unchanged(Dictionary<string, byte[]> before)
    {
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(_dir).Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("valid", 31, 0, 0)]
    [InlineData("missingManifest", 31, 0, 0)]
    [InlineData("badManifest", 31, 0, 0)]
    [InlineData("crash", 31, 0, 0)]
    [InlineData("stop", 31, 0, 0)]
    [InlineData("noIndex", 0, 31, 0)]
    [InlineData("beginCut", 0, 31, 0)]
    [InlineData("header", 0, 0, 31)]
    [InlineData("shortIndex", 14, 17, 0)]
    [InlineData("extra", 31, 6, 0)]
    [InlineData("shortRx", 14, 0, 16)]
    [InlineData("crc", 14, 0, 17)]
    [InlineData("range", 14, 0, 17)]
    [InlineData("frameCrc", 31, 0, 0)]
    [InlineData("frameCut", 31, 0, 0)]
    [InlineData("frameLength", 31, 0, 0)]
    [InlineData("frameOffset", 31, 0, 0)]
    public async Task OnlyVerifiedPrefixIsRecoverable(string damage, int valid, int tail, int uncertain)
    {
        await MakeAsync();
        string manifest = FileAt("manifest.json"), blocks = FileAt("blocks.idx");
        string frames = FileAt("frames.idx"), rx = FileAt("rx-0001.bin");
        static void Cut(string path, long bytes)
        {
            using var file = File.OpenWrite(path);
            file.SetLength(bytes);
        }
        switch (damage)
        {
            case "missingManifest": File.Delete(manifest); break;
            case "badManifest": File.WriteAllText(manifest, "{"); break;
            case "crash": File.WriteAllBytes(manifest, _initial); break;
            case "stop": Cut(blocks, new FileInfo(blocks).Length - 64); break;
            case "noIndex": File.Delete(blocks); break;
            case "beginCut": Cut(blocks, RawIndex.HeaderSize + 7); break;
            case "header": Cut(blocks, 31); break;
            case "shortIndex": Cut(blocks, 32 + 2 * 64 + 33); break;
            case "extra": File.AppendAllText(rx, "4,5,6\n"); break;
            case "shortRx": Cut(rx, 30); break;
            case "crc": Corrupt(rx, 17); break;
            case "range":
                var rows = File.ReadAllBytes(blocks);
                BitConverter.GetBytes(long.MaxValue).CopyTo(rows, 160 + 24);
                RawIndex.Seal(rows.AsSpan(160, 64));
                File.WriteAllBytes(blocks, rows);
                break;
            case "frameCrc": Corrupt(frames, 50); break;
            case "frameCut": Cut(frames, new FileInfo(frames).Length - 1); break;
            case "frameLength":
            case "frameOffset":
                var bytes = File.ReadAllBytes(frames);
                BitConverter.GetBytes(int.MaxValue).CopyTo(bytes, damage == "frameLength" ? 36 : 48);
                RawIndex.Seal(bytes.AsSpan(32, 40));
                File.WriteAllBytes(frames, bytes);
                break;
        }
        var before = Snapshot();
        var report = Source.Scan();
        Assert.Equal(damage == "valid", report.Complete);
        Assert.Equal(valid, report.VerifiedBytes);
        Assert.Equal(tail, report.UnindexedBytes);
        Assert.Equal(uncertain, report.UncertainBytes);
        if (damage == "shortRx") Assert.Equal(1, report.MissingBytes);
        if (damage.StartsWith("frame")) Assert.NotNull(report.FrameError);
        if (damage != "valid") Assert.NotEmpty(report.Problems);
        Unchanged(before);
    }

    private static void Corrupt(string file, int index)
    {
        var bytes = File.ReadAllBytes(file);
        bytes[index] ^= 1;
        File.WriteAllBytes(file, bytes);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("wrongRule")]
    [InlineData("unknownRule")]
    public async Task InvalidSnapshotOrUnsupportedTimeRuleRequiresExplicitProtocol(string fault)
    {
        await MakeAsync();
        if (fault == "empty") File.WriteAllText(FileAt("protocol.json"), "{}");
        else
        {
            var file = FileAt("manifest.json");
            File.WriteAllText(file, File.ReadAllText(file).Replace("host-receipt-v1",
                fault == "wrongRule" ? "ctmbs-device-v1" : "host-receipt-v2"));
        }
        var before = Snapshot();
        Assert.Null(Source.ReadProtocol());
        var result = Core.Offline.OfflineRestoreEngine.Restore(Source, ProtocolConfig.CreateDefaultAsciiTriaxial());
        Assert.False(result.Report.Complete);
        Assert.Equal(2, result.Valid);
        Unchanged(before);
    }

    [Fact]
    public async Task CanInspectUnindexedBytesWithoutParsingOrRewritingThem()
    {
        await MakeAsync();
        File.Delete(FileAt("blocks.idx"));
        var before = Snapshot();
        var view = Source.ReadBytes(1, 23, 8);
        Assert.Equal("31 30 30 2C 2C 33 0D 0A", view.Hex);
        Assert.Equal(@"100,,3\r\n", view.Text);
        Unchanged(before);
    }
}
