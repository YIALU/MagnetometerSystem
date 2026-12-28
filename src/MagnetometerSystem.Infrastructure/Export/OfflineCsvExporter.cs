using System.Globalization;
using System.Text;
using System.Text.Json;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.Infrastructure.Export;

public static class OfflineCsvExporter
{
    private const string Sources = ",ReceivedUtc,ElapsedTicks,DeviceUtc,Segment,BlockSequence,Offset,Length";
    private static string Utc(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);

    public static void Save(RawRecordingReader source, RestoreResult preview, string destination,
        bool provenance = false, CancellationToken ct = default, IProgress<RestoreProgress>? progress = null)
    {
        if (preview.Valid == 0) throw new InvalidDataException("没有可另存的有效读数。");
        var protocol = ProtocolConfig.FromJson(preview.ProtocolJson) ?? throw new InvalidDataException("协议不可用。");
        var names = protocol.DerivedChannelNames;
        var units = protocol.DerivedChannelUnits;
        var columns = names.Select((name, i) => CsvExporter.Escape(
            (string.IsNullOrWhiteSpace(name) ? $"通道 {i}" : name) +
            (string.IsNullOrEmpty(units[i]) ? "" : $" [{units[i]}]")));
        Publish(source, preview.Report.Fingerprint, destination, ct, progress, file =>
        {
            using var writer = new StreamWriter(file, new UTF8Encoding(true), 65536, leaveOpen: true) { NewLine = "\r\n" };
            writer.WriteLine("Timestamp," + string.Join(",", columns) + (provenance ? Sources : ""));
            var result = OfflineRestoreEngine.Restore(source, protocol, row =>
            {
                if (row.Values.Length != names.Count || !row.Values.All(double.IsFinite))
                    throw new InvalidDataException($"第 {row.Ordinal} 条读数通道不足或值无效。");
                writer.Write(Utc(row.TimestampUtc));
                foreach (var number in row.Values)
                {
                    writer.Write(',');
                    writer.Write(number.ToString("R", CultureInfo.InvariantCulture));
                }
                if (provenance)
                {
                    var device = row.DeviceUtc is { } time ? Utc(time) : "";
                    writer.Write(FormattableString.Invariant($",{Utc(row.ReceivedUtc)},{row.ElapsedTicks},{device},{row.Segment},{row.BlockSequence},{row.Offset},{row.Length}"));
                }
                writer.WriteLine();
            }, ct, progress);
            if (result.Report.Fingerprint != preview.Report.Fingerprint || result.Valid != preview.Valid ||
                result.Rejected != preview.Rejected || result.Partial != preview.Partial ||
                result.Skipped != preview.Skipped || result.ProtocolJson != preview.ProtocolJson)
                throw new InvalidDataException("还原结果发生变化，请重新核验。");
        });
    }

    public static void SaveReport(RawRecordingReader source, RecordingReport report, string destination,
        CancellationToken ct = default, IProgress<RestoreProgress>? progress = null) =>
        Publish(source, report.Fingerprint, destination, ct, progress, file =>
            JsonSerializer.Serialize(file, new
            {
                Version = 1, report.SessionId, report.Fingerprint, report.State, report.TimeRule, report.TotalBytes,
                report.VerifiedBytes, report.UnindexedBytes, report.UncertainBytes, report.MissingBytes,
                report.Received, report.Accepted, report.Saved, report.Segments, report.FrameCount,
                report.FrameError, report.ClockJumpCount, report.Problems
            }, new JsonSerializerOptions { WriteIndented = true }));

    private static void Publish(RawRecordingReader source, string fingerprint, string path, CancellationToken ct,
        IProgress<RestoreProgress>? progress, Action<FileStream> write)
    {
        string output = Path.GetFullPath(path);
        string folder = Path.GetDirectoryName(output) ?? throw new InvalidDataException("输出目录无效。");
        string root = Canonical(source.Root);
        string target = Canonical(folder);
        if (Path.GetFileName(output).Contains(':') || string.Equals(root, target, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请在原始报文目录以外另存。");
        if (File.Exists(output)) throw new IOException("目标已存在，请另选文件名。");
        void Check()
        {
            if (source.Fingerprint(ct, progress) != fingerprint)
                throw new InvalidDataException("源文件已变化，请重新核验。");
            ct.ThrowIfCancellationRequested();
        }
        Check();
        string temp = Path.Combine(target, $".{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                write(file);
                file.Flush(true);
            }
            Check();
            File.Move(temp, Path.Combine(target, Path.GetFileName(output)));
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }

    private static string Canonical(string directory)
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists) throw new DirectoryNotFoundException("输出目录不可用。");
        // 不允许利用目录联接或符号链接把临时文件放回源目录。
        for (var ancestor = info; ancestor != null; ancestor = ancestor.Parent)
            if (ancestor.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("请选择实际目录，不能通过目录链接另存。");
        return Path.TrimEndingDirectorySeparator(info.FullName);
    }
}
