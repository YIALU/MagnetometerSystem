using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Recording;
using Microsoft.Win32.SafeHandles;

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
                throw new RecordingChangedException();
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
        output = Path.Combine(target, Path.GetFileName(output));
        if (File.Exists(output)) throw new IOException("目标已存在，请另选文件名。");
        void Check()
        {
            if (source.Fingerprint(ct, progress) != fingerprint ||
                Canonical(source.Root) != root || Canonical(folder) != target)
                throw new RecordingChangedException();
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
            File.Move(temp, output);
            created = false;
        }
        finally
        {
            if (created)
            {
                // 拔盘或权限变化可能同时阻止清理，保留导致另存失败的首次异常。
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static string Canonical(string directory)
    {
        const string error = "无法确认目录的实际位置，请检查路径和访问权限。";
        if (!OperatingSystem.IsWindows())
        {
            // realpath 也处理祖先中的多层链接，例如 macOS 的临时目录。
            var path = RealPath(directory, IntPtr.Zero);
            if (path == IntPtr.Zero) throw new IOException(error);
            try { return Marshal.PtrToStringUTF8(path) ?? throw new IOException(error); }
            finally { Free(path); }
        }

        // 通过目录句柄取得规范长名。卷 GUID 不受盘符、SUBST、挂载点或联接影响。
        const uint backupSemantics = 0x02000000, volumeNameGuid = 1;
        using var handle = CreateFileW(directory, 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException(error);
        var buffer = new char[512];
        uint flags = volumeNameGuid;
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, flags);
            if (length == 0)
            {
                // 网络共享没有卷 GUID，改取规范 UNC 路径。
                if (flags != volumeNameGuid || Marshal.GetLastPInvokeError() != 3) throw new IOException(error);
                flags = 0;
                continue;
            }
            if (length < buffer.Length)
                return Path.TrimEndingDirectorySeparator(new string(buffer, 0, (int)length));
            buffer = new char[checked(length + 1)];
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint size, uint flags);

    [DllImport("libc", EntryPoint = "realpath")]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr address);
}
