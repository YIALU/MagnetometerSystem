using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Infrastructure.Database;

namespace MagnetometerSystem.Infrastructure.Recording;

public sealed record RawVolume(long Available, DriveType Type, string Format)
{
    public const long CriticalBytes = 256L * 1024 * 1024;
    public const long WarnBytes = 1024L * 1024 * 1024;
    public bool Fat32 => Format.Equals("FAT32", StringComparison.OrdinalIgnoreCase);

    public RawSpaceLevel Level(double bytesPerSecond) =>
        Available < CriticalBytes ? RawSpaceLevel.Critical :
        Available < WarnBytes || bytesPerSecond * 1800 > Available ? RawSpaceLevel.Low : RawSpaceLevel.Normal;

    public string? SpaceWarning(double bytesPerSecond)
    {
        var remaining = Available < 1048576 ? $"{Available:N0} 字节" : $"{Available / 1048576} MiB";
        return Level(bytesPerSecond) switch
        {
            RawSpaceLevel.Critical => $"空间即将用完，写满后会停止采集，最后一批读数可能存不下。原始报文剩余空间 {remaining}",
            RawSpaceLevel.Low => $"原始报文剩余空间 {remaining}，" +
                (bytesPerSecond * 1800 > Available ? "按当前速率不足 30 分钟" : "低于 1 GiB") + "，请及时腾出空间",
            _ => null
        };
    }

    public string? MediaWarning(double rxPerSecond, long segmentBytes)
    {
        var warnings = new List<string>();
        if (Type is DriveType.Network or DriveType.Removable)
            warnings.Add(Type == DriveType.Network ? "网络盘中断会停止采集" : "移除移动盘会停止采集");
        if (string.IsNullOrEmpty(Format)) warnings.Add("无法识别文件系统，请注意单个文件的大小限制");
        if (Fat32)
        {
            string duration = rxPerSecond > 0
                ? $"按当前速率约还能记录 {Math.Max(0, uint.MaxValue - segmentBytes) / rxPerSecond / 60:F1} 分钟"
                : "收到数据后按实际速率估算剩余时间";
            warnings.Add($"FAT32 单个文件最多 4 GB，不分卷。{duration}");
        }
        return warnings.Count == 0 ? null : string.Join("。", warnings);
    }

    internal static RawVolume Inspect(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            var drive = DriveInfo.GetDrives().Where(d => path.StartsWith(d.Name, StringComparison.Ordinal))
                .MaxBy(d => d.Name.Length) ?? throw new IOException("无法识别原始报文所在磁盘");
            return new(drive.AvailableFreeSpace, drive.DriveType, drive.DriveFormat);
        }

        // 用目标目录查询可用配额，不能用盘符代替挂载目录或 UNC 共享。
        var root = new StringBuilder(32768);
        var format = new StringBuilder(128);
        if (!GetDiskFreeSpaceEx(Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar, out long available, IntPtr.Zero, IntPtr.Zero))
            throw new IOException("无法查询原始报文剩余空间：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        if (!GetVolumePathName(path, root, root.Capacity)) return new(available, DriveType.Unknown, "");
        if (!GetVolumeInformation(root.ToString(), IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, format, format.Capacity)) return new(available, GetDriveType(root.ToString()), "");
        return new(available, GetDriveType(root.ToString()), format.ToString());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string path, out long available, IntPtr total, IntPtr free);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathName(string path, StringBuilder root, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, IntPtr name, int nameSize, IntPtr serial,
        IntPtr max, IntPtr flags, StringBuilder format, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern DriveType GetDriveType(string root);
}

public sealed record RawAttachment(string Id, string? Directory, string State, long Size = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayState => State == "完整" ? "待核验" : State;
}
internal sealed record RawManifest(int Version, string Id, string Name, DateTime StartedUtc, double SampleRate,
    string TimeRule, string State, RawProgress Progress, RawEnd? End,
    long BlockIndexBytes, long FrameIndexBytes, long ProtocolBytes);

/// <summary>登记留在实际数据库旁。只保存关联，不改 SQLite；删除会话不会删除登记和报文。</summary>
public sealed class RawRecordingCatalog(DatabaseInitializer database)
{
    private string Base => Path.GetDirectoryName(Path.GetFullPath(database.DatabasePath))!;
    public string DefaultDirectory => Path.Combine(Base, "raw");
    public string CatalogDirectory => Path.Combine(Base, "raw-catalog");
    public string[] ScanCatalogs => database.LegacyDirectory is { } legacy &&
        File.Exists(Path.Combine(Base, DatabaseLocation.MigratedMarkerFileName))
        ? [CatalogDirectory, Path.Combine(legacy, "raw-catalog")] : [CatalogDirectory];
    internal Func<string, RawVolume> Inspect { get; init; } = RawVolume.Inspect;
    private string Entry(string id) => Path.Combine(CatalogDirectory, $"{Guid.Parse(id):D}.json");

    public RawFileRecorder Create(string? root = null, bool enabled = true) =>
        new(this, string.IsNullOrWhiteSpace(root) ? DefaultDirectory : Path.GetFullPath(root), enabled);

    public async Task<RawVolume> CheckAsync(string root) =>
        await Task.Run(() => Check(root)).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

    internal RawVolume Check(string root)
    {
        if (!Directory.Exists(root))
        {
            if (!string.Equals(Path.GetFullPath(root), DefaultDirectory, StringComparison.OrdinalIgnoreCase))
                throw new DirectoryNotFoundException("原始报文保存目录不存在，请重新选择已有目录。");
            Directory.CreateDirectory(root);
        }
        var volume = Inspect(root);
        if (volume.Available < 0) throw new IOException("无法查询原始报文剩余空间。");
        string path = Path.Combine(root, $".probe-{Guid.NewGuid():N}");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                   1, FileOptions.DeleteOnClose))
        {
            stream.WriteByte(42);
            stream.Flush(true);
            stream.Position = 0;
            if (stream.ReadByte() != 42) throw new IOException("原始报文目录写入校验失败");
        }
        if (File.Exists(path)) throw new IOException("无法删除原始报文目录中的测试文件");
        return volume;
    }

    internal static void Save(string path, byte[] bytes, bool replace, Func<bool>? canPublish = null)
    {
        string tmp = path + $".{Guid.NewGuid():N}.tmp";
        bool created = false;
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                file.Write(bytes);
                file.Flush(true);
            }
            for (int attempt = 0; canPublish?.Invoke() != false; attempt++)
            {
                try
                {
                    File.Move(tmp, path, replace);
                    created = false;
                    return;
                }
                catch (Exception ex) when (replace && attempt < 4 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(25 << attempt);
                }
            }
        }
        finally
        {
            if (created)
            {
                try { File.Delete(tmp); }
                catch (Exception) { Trace.TraceWarning("原始报文临时清单清理未完成。"); }
            }
        }
    }

    internal void Register(RawAttachment item, bool replace = false)
    {
        Directory.CreateDirectory(CatalogDirectory);
        if (item.Directory != null)
        {
            string relative = Path.GetRelativePath(Base, item.Directory);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
                item = item with { Directory = relative };
        }
        Save(Entry(item.Id), JsonSerializer.SerializeToUtf8Bytes(item), replace);
    }

    private static T? ReadShared<T>(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(input);
    }

    internal static RawManifest ReadManifest(string id, string directory)
    {
        var manifest = ReadShared<RawManifest>(Path.Combine(directory, "manifest.json"));
        if (manifest == null || manifest.Version != RawIndex.Version || manifest.Id != id)
            throw new InvalidDataException("原始报文版本或会话编号不匹配");
        return manifest;
    }

    private static RawAttachment FromManifest(string id, string directory)
    {
        var manifest = ReadManifest(id, directory);
        string state = manifest.State;
        long size = 0;
        // 列表只做轻量的完整性检查。逐块重新校验原文和恢复连续前缀留给离线读取。
        if (state == "完整")
        {
            bool Matches(string name, long expected)
            {
                var info = new FileInfo(Path.Combine(directory, name));
                return info.Exists && expected > 0 && info.Length == expected;
            }
            if (!Matches("blocks.idx", manifest.BlockIndexBytes) ||
                !Matches("frames.idx", manifest.FrameIndexBytes) ||
                !Matches("protocol.json", manifest.ProtocolBytes)) state = "不完整";
        }
        long bytes = 0, segments = 0;
        foreach (var info in new DirectoryInfo(directory).EnumerateFiles())
        {
            if (info.Name.StartsWith("rx-", StringComparison.Ordinal) && info.Extension == ".bin")
            {
                bytes += info.Length;
                segments++;
                if (!File.Exists(Path.Combine(directory, $"rx-{segments:D4}.bin"))) state = "不完整";
            }
            size += info.Length;
        }
        if (state == "完整" && (bytes != manifest.Progress.Flushed || segments != manifest.Progress.Segment))
            state = "不完整";
        return new(id, directory, state, size);
    }

    public RawAttachment Relink(string id, string directory)
    {
        var result = FromManifest(id, Path.GetFullPath(directory));
        Register(result, replace: true);
        return result;
    }

    public RawAttachment Lookup(string id)
    {
        if (!Guid.TryParse(id, out _)) return new(id, null, "未登记");
        string entry = Entry(id), root = Base;
        // 若应用把回退位置的历史库复制到了程序目录，按原登记的基准目录查找，不搬动报文。
        if (!File.Exists(entry) && database.LegacyDirectory is { } legacy &&
            File.Exists(Path.Combine(Base, DatabaseLocation.MigratedMarkerFileName)))
        {
            root = legacy;
            entry = Path.Combine(root, "raw-catalog", Path.GetFileName(entry));
        }
        if (!File.Exists(entry)) return new(id, null, "未登记");
        string? path = null;
        try
        {
            var item = ReadShared<RawAttachment>(entry);
            if (item == null || item.Id != id) throw new InvalidDataException("登记不匹配");
            if (item.Directory == null) return item;
            path = Path.GetFullPath(item.Directory, root);
            var result = FromManifest(id, path);
            return item.State == "清单未更新" && result.State == "未完成" ? result with { State = item.State } : result;
        }
        catch (Exception)
        {
            Trace.TraceWarning($"原始报文登记不可用 {id}");
            return new(id, path, "路径或清单失效");
        }
    }
}
