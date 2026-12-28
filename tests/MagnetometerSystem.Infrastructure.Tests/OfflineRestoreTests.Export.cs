using System.Diagnostics;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed partial class OfflineRestoreTests
{
    private static void LinkDirectory(string alias, string real)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(alias, real);
            return;
        }
        // NTFS 联接无需启用开发者模式。
        var info = new ProcessStartInfo("cmd.exe", "/d /c mklink /J \"%ALIAS_DIR%\" \"%REAL_DIR%\"")
            { UseShellExecute = false, CreateNoWindow = true };
        info.Environment["ALIAS_DIR"] = alias;
        info.Environment["REAL_DIR"] = real;
        using var command = Process.Start(info)!;
        Assert.True(command.WaitForExit(10000));
        Assert.Equal(0, command.ExitCode);
    }

    [Fact]
    public async Task RecordingFileCannotLinkToExternalBytes()
    {
        if (OperatingSystem.IsWindows()) return; // Windows 普通用户可能没有创建文件符号链接的权限。
        await MakeAsync();
        string outside = Path.Combine(_root, "outside.bin");
        File.Move(FileAt("rx-0001.bin"), outside);
        File.CreateSymbolicLink(FileAt("rx-0001.bin"), outside);
        Assert.Throws<InvalidDataException>(() => Source.Scan());
        Assert.Throws<InvalidDataException>(() => Source.ReadBytes(1, 0, 3));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetShortPathNameW(string path, StringBuilder shortPath, uint capacity);

    [WindowsFact]
    public async Task WindowsAlternatePathCannotWriteBackToTheRecording()
    {
        await MakeAsync();
        var report = Source.Scan();
        var buffer = new StringBuilder(32768);
        Assert.InRange(GetShortPathNameW(_dir, buffer, (uint)buffer.Capacity), 1u, (uint)buffer.Capacity - 1);
        string shortPath = buffer.ToString();
        Assert.True(Directory.Exists(shortPath));
        Assert.Throws<InvalidDataException>(() => OfflineCsvExporter.SaveReport(Source, report, Path.Combine(shortPath, "check.json")));
        output.WriteLine($"OFFLINE-ALIAS shortNameAvailable={shortPath != _dir}");

        // 仅在一次性托管运行器上使用临时盘符，不能更改开发者电脑的驱动器配置。
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") return;
        string drive = "ZYXWVUTSRQPONMLKJIHG".Select(c => c + ":")
            .First(d => !Environment.GetLogicalDrives().Contains(d + "\\", StringComparer.OrdinalIgnoreCase));
        await Subst(_dir);
        try
        {
            Assert.Throws<InvalidDataException>(() => OfflineCsvExporter.SaveReport(Source, report, drive + @"\check.json"));
            Assert.False(File.Exists(FileAt("check.json")));
            output.WriteLine("OFFLINE-ALIAS substBlocked=True");
        }
        finally { await Subst("/D"); }

        async Task Subst(string argument)
        {
            var info = new ProcessStartInfo("subst.exe") { UseShellExecute = false, ArgumentList = { drive, argument } };
            using var process = Process.Start(info)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, process.ExitCode);
        }
    }

    [Fact]
    public async Task TemporaryCleanupFailurePreservesCancellation()
    {
        await MakeAsync();
        var preview = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        var path = Path.Combine(_root, "cancelled.json");
        using var cancel = new CancellationTokenSource();
        var progress = new InlineProgress(_ =>
        {
            // JSON 在发布前再核对来源，此时临时文件已关闭。让清理遇到同名目录。
            if (Directory.GetFiles(_root, "*.tmp") is not [var temp]) return;
            File.Delete(temp);
            Directory.CreateDirectory(temp);
            cancel.Cancel();
        });
        Assert.ThrowsAny<OperationCanceledException>(() =>
            OfflineCsvExporter.SaveReport(Source, preview.Report, path, cancel.Token, progress));
        Assert.True(cancel.IsCancellationRequested);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task ExportViaUnrelatedLinkedAncestorAllowsCsvAndReport()
    {
        await MakeAsync();
        var before = Snapshot();
        var preview = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        var destination = Directory.CreateDirectory(Path.Combine(_root, "desk", "docs")).FullName;
        string alias = Path.Combine(_root, "linked desk");
        LinkDirectory(alias, Directory.GetParent(destination)!.FullName);
        try
        {
            OfflineCsvExporter.Save(Source, preview, Path.Combine(alias, "docs", "new.csv"));
            OfflineCsvExporter.SaveReport(Source, preview.Report, Path.Combine(alias, "docs", "check.json"));
            Assert.Equal(3, File.ReadAllLines(Path.Combine(destination, "new.csv")).Length);
            Assert.True(File.Exists(Path.Combine(destination, "check.json")));
            Unchanged(before);
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportCannotReachRecordingThroughAlias(bool subfolder)
    {
        await MakeAsync();
        var before = Snapshot();
        string alias = Path.Combine(_root, "linked source");
        string destination = subfolder ? Directory.CreateDirectory(FileAt("child")).FullName : _dir;
        LinkDirectory(alias, _dir);
        try
        {
            var preview = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
            string target = subfolder ? Path.Combine(alias, "child") : alias;
            Assert.Throws<InvalidDataException>(() => OfflineCsvExporter.Save(Source, preview, Path.Combine(target, "out.csv")));
            var aliasedSource = new RawRecordingReader(alias);
            Assert.Throws<InvalidDataException>(() => OfflineCsvExporter.SaveReport(aliasedSource, preview.Report,
                Path.Combine(destination, "check.json")));
            Assert.Empty(Directory.GetFiles(destination, "*.tmp"));
            Assert.False(File.Exists(Path.Combine(destination, "out.csv")));
            Assert.False(File.Exists(Path.Combine(destination, "check.json")));
            Unchanged(before);
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CsvRoundTripsCalibrationAndPreservesEverySourceByte(bool dual, bool provenance)
    {
        var config = dual ? ProtocolConfig.CreateDefaultAsciiDualTriaxial() : ProtocolConfig.CreateDefaultAsciiTriaxial();
        string line = dual ? "1.25,2,-3,4,5,6\n" : "1.25,2,-3\n";
        await MakeAsync(config, new ReceivedBlock(1, 1, Start, Encoding.ASCII.GetBytes(line + line), 43));
        var original = Snapshot();
        var preview = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        string path = Path.Combine(_root, "export.csv");
        OfflineCsvExporter.Save(Source, preview, path, provenance);
        var lines = File.ReadAllLines(path);
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("2026-12-28T00:00:00.2000001Z,", lines[2]);
        Assert.Equal(provenance, lines[0].EndsWith(",ReceivedUtc,ElapsedTicks,DeviceUtc,Segment,BlockSequence,Offset,Length"));
        if (provenance) Assert.EndsWith($",2026-12-28T00:00:00.2000000Z,43,,1,1,{line.Length},{line.Length}", lines[2]);
        var csv = CalibrationCsvImporter.Parse(lines, dual);
        Assert.Null(csv.Error);
        Assert.Equal("nT", csv.Unit);
        Assert.Equal(0, csv.SkippedLines);
        Assert.Equal(2, csv.First.Count);
        Assert.All(csv.First, a => Assert.Equal([1.25, 2, -3], a));
        Assert.Equal(dual ? 2 : 0, csv.Second.Count);
        Assert.All(csv.Second, a => Assert.Equal([4d, 5, 6], a));
        Unchanged(original);
        output.WriteLine($"OFFLINE-CSV dual={dual} sources={provenance} first={csv.First.Count} second={csv.Second.Count} skipped={csv.SkippedLines} unchanged={original.Count}");
    }

    [Fact]
    public async Task ExportEscapesCustomHeadingsAndReportOmitsSourcePathsAndProtocolText()
    {
        var config = ProtocolConfig.CreateDefaultAsciiTriaxial();
        config.FieldMappings[0].Name = "X,\"北\"";
        config.FieldMappings[1].Name = "Y;东";
        await MakeAsync(config, new ReceivedBlock(1, 1, Start, "1,2,3\n"u8.ToArray()));
        var before = Snapshot();
        var result = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        var csv = Path.Combine(_root, "quoted.csv");
        var report = Path.Combine(_root, "check.json");
        OfflineCsvExporter.Save(Source, result, csv);
        OfflineCsvExporter.SaveReport(Source, result.Report, report);
        byte[] bytes = File.ReadAllBytes(csv);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
        Assert.StartsWith("Timestamp,\"X,\"\"北\"\" [nT]\",\"Y;东 [nT]\",Z [nT]\r\n", File.ReadAllText(csv));
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(report));
        Assert.Equal(result.Report.Fingerprint, doc.RootElement.GetProperty("Fingerprint").GetString());
        Assert.DoesNotContain(Path.GetFileName(_root), doc.RootElement.GetRawText());
        Assert.DoesNotContain("FieldMappings", doc.RootElement.GetRawText());
        Unchanged(before);
    }

    [Fact]
    public async Task TailNeverEntersCsvAndInvalidDestinationsOrChangedInputAreRefused()
    {
        await MakeAsync();
        File.AppendAllText(FileAt("rx-0001.bin"), "4,5,6\n");
        var preview = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        var original = Snapshot();
        string path = Path.Combine(_root, "partial.csv");
        Assert.Throws<InvalidDataException>(() => OfflineCsvExporter.Save(Source, preview, FileAt("out.csv")));
        OfflineCsvExporter.Save(Source, preview, path);
        Assert.Equal(3, File.ReadAllLines(path).Length);
        Assert.ThrowsAny<IOException>(() => OfflineCsvExporter.Save(Source, preview, path));
        Unchanged(original);
        Corrupt(FileAt("rx-0001.bin"), 32); // 同长度，且篡改的是未索引尾部。
        Assert.Throws<RecordingChangedException>(() => OfflineCsvExporter.Save(Source, preview, path + ".csv"));
        Assert.False(File.Exists(path + ".csv"));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task AChangedSnapshotDuringExportNeverPublishesTheTemporaryFile()
    {
        await MakeAsync();
        var preview = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        var path = Path.Combine(_root, "changed.csv");
        var snapshot = FileAt("protocol.json");
        var modified = File.GetLastWriteTimeUtc(snapshot);
        bool changed = false;
        var progress = new InlineProgress(p =>
        {
            if (changed || p.Phase != "核验原文并还原") return;
            changed = true;
            Corrupt(snapshot, 22);
            File.SetLastWriteTimeUtc(snapshot, modified);
        });
        Assert.Throws<RecordingChangedException>(() => OfflineCsvExporter.Save(Source, preview, path, progress: progress));
        Assert.True(changed);
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task PreviewIsBoundedAndCancelledExportDoesNotPublish()
    {
        await MakeAsync(null, new ReceivedBlock(1, 1, Start, Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(Lines, 500)))));
        var original = Snapshot();
        var preview = OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!);
        Assert.Equal(1000, preview.Valid);
        Assert.Equal(500, preview.Rejected);
        Assert.Equal(200, preview.Rows.Count);
        Assert.Equal(200, preview.Diagnostics.Count);
        Assert.Equal(201, OfflineRestoreEngine.Restore(Source, Source.ReadProtocol()!, start: 200).Rows[0].Ordinal);
        string path = Path.Combine(_root, "all.csv");
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(p => { if (p.Phase == "核验原文并还原") cancellation.Cancel(); });
        Assert.ThrowsAny<OperationCanceledException>(() =>
            OfflineCsvExporter.Save(Source, preview, path, false, cancellation.Token, progress));
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        OfflineCsvExporter.Save(Source, preview, path);
        Assert.Equal(1001, File.ReadLines(path).Count());
        Unchanged(original);
    }

    private sealed class InlineProgress(Action<RestoreProgress> update) : IProgress<RestoreProgress>
    {
        public void Report(RestoreProgress value) => update(value);
    }

    [Fact]
    public async Task DiscoveryFindsDeletedSessionAndSkipsActiveAndBusyCopies()
    {
        await MakeAsync();
        string root = Path.GetDirectoryName(_dir)!;
        string id = Source.Scan().SessionId!.Value.ToString();
        Assert.Empty(RawDirectoryScanner.Discover([root], [], id));
        File.WriteAllBytes(FileAt("manifest.json"), _initial);
        Assert.Equal("未正常结束", Assert.Single(RawDirectoryScanner.Discover([root, root], [], null)).State);
        if (OperatingSystem.IsWindows())
        {
            using var busy = new FileStream(FileAt("blocks.idx"), FileMode.Open, FileAccess.Write, FileShare.Read);
            Assert.ThrowsAny<IOException>(() => Source.Scan());
            Assert.Equal("正在使用或暂不可查", Assert.Single(RawDirectoryScanner.Discover([root], [], null)).State);
        }
    }

    [Fact]
    public void MoreThanTwoGiBHasBoundedPreviewAndMemory()
    {
        _dir = Path.Combine(_root, "large");
        Directory.CreateDirectory(_dir);
        var protocol = ProtocolConfig.CreateDefaultAsciiTriaxial();
        File.WriteAllText(FileAt("protocol.json"), protocol.ToJson());
        const int count = 65537, width = 32768;
        var input = new byte[width];
        "1,2,3\n1,,3\n#"u8.CopyTo(input);
        input[^1] = 10;
        uint crc = Crc32.HashToUInt32(input);
        using (var raw = File.Create(FileAt("rx-0001.bin")))
        using (var blocks = File.Create(FileAt("blocks.idx")))
        {
            blocks.Write(RawIndex.Header("MSB1", Guid.NewGuid()));
            byte[] row = new byte[64];
            new BlockRow(BlockKind.Begin, 0, 1, 0, Start.Ticks).Write(row);
            blocks.Write(row);
            for (int n = 0; n < count; ++n)
            {
                raw.Write(input);
                new BlockRow(BlockKind.Data, n + 1, 1, (long)n * width, Start.Ticks + n, n, width, crc).Write(row);
                blocks.Write(row);
            }
        }
        using var process = Process.GetCurrentProcess();
        long baseline = GC.GetTotalMemory(true), peak = baseline, working = process.WorkingSet64;
        var progress = new InlineProgress(_ =>
        {
            peak = Math.Max(peak, GC.GetTotalMemory(false));
            process.Refresh();
            working = Math.Max(working, process.WorkingSet64);
        });
        var watch = Stopwatch.StartNew();
        var result = OfflineRestoreEngine.Restore(Source, protocol, progress: progress);
        output.WriteLine($"OFFLINE-LARGE bytes={result.Report.VerifiedBytes} elapsedMs={watch.ElapsedMilliseconds} managedStart={baseline} managedPeak={peak} workingSetPeak={working} valid={result.Valid} rejected={result.Rejected} rows={result.Rows.Count}");
        Assert.False(result.Report.Complete);
        Assert.Equal((long)width * count, result.Report.VerifiedBytes);
        Assert.Equal(count, result.Valid);
        Assert.Equal(count, result.Rejected);
        Assert.Equal(200, result.Rows.Count);
        Assert.Equal(200, result.Diagnostics.Count);
        Assert.True(peak - baseline < 384L * 1024 * 1024);
    }
}
