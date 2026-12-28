using System.Text.Json;

namespace MagnetometerSystem.Infrastructure.Recording;

public sealed record RecordingCandidate(string DirectoryPath, string State)
{
    public string Display => $"{State}  ·  {Path.GetFileName(DirectoryPath)}";
}

/// <summary>启动时不读整段文件，也不依赖会话表。这里只能标记可疑项，绝不宣告完整。</summary>
public static class RawDirectoryScanner
{
    public static IReadOnlyList<RecordingCandidate> Discover(IEnumerable<string> roots, IEnumerable<string> catalogs,
        string? activeId, CancellationToken ct = default)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<RecordingCandidate>();
        void Inspect(string folder)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (IsActiveDirectory(path, activeId) || !paths.Add(path)) return;
            try
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
                var reader = new RawRecordingReader(path);
                if (!File.Exists(Path.Combine(path, "manifest.json")) && !File.Exists(Path.Combine(path, "blocks.idx")) &&
                    !Directory.EnumerateFiles(path, "rx-*.bin").Any()) return;
                var manifest = reader.Manifest();
                if (activeId != null && string.Equals(manifest?.Id, activeId, StringComparison.OrdinalIgnoreCase)) return;
                result.Add(new(path, QuickState(reader, manifest)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { result.Add(new(path, "正在使用或暂不可查")); }
        }

        foreach (var root in roots.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (var folder in Directory.EnumerateDirectories(root)) Inspect(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { result.Add(new(root, "暂不可查")); }
        }
        foreach (var catalog in catalogs)
        {
            try
            {
                if (!Directory.Exists(catalog)) continue;
                foreach (var file in Directory.EnumerateFiles(catalog, "*.json"))
                {
                    ct.ThrowIfCancellationRequested();
                    string id = Path.GetFileNameWithoutExtension(file);
                    if (!Guid.TryParse(id, out _) || string.Equals(id, activeId, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        if (stream.Length > 65536) continue;
                        var entry = JsonSerializer.Deserialize<RawAttachment>(stream);
                        if (entry?.Id == id && !string.IsNullOrWhiteSpace(entry.Directory))
                            Inspect(Path.GetFullPath(entry.Directory, Directory.GetParent(catalog)!.FullName));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { result.Add(new(catalog, "暂不可查")); }
        }
        return result.OrderBy(c => c.State == "待核验").ThenByDescending(c => c.Display, StringComparer.Ordinal).ToArray();
    }

    public static bool IsActiveDirectory(string path, string? activeId) => activeId != null &&
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).EndsWith("_" + activeId, StringComparison.OrdinalIgnoreCase);

    private static string QuickState(RawRecordingReader source, RawManifest? m)
    {
        if (!File.Exists(Path.Combine(source.Root, "blocks.idx"))) return "不完整";
        using var index = source.Open("blocks.idx");
        if (m?.State is "未完成" or "recording") return "未正常结束";
        if (m?.State == "未收到数据") return "未收到数据";
        if (m is not { State: "完整", Version: 1, End: not null, Progress.Complete: true } ||
            !Guid.TryParse(m.Id, out var id) || index.Length != m.BlockIndexBytes ||
            index.Length < 96 || (index.Length - 32) % 64 != 0) return "不完整";
        var header = new byte[RawIndex.HeaderSize];
        index.ReadExactly(header);
        if (!header.SequenceEqual(RawIndex.Header("MSB1", id))) return "不完整";
        var row = new byte[BlockRow.Size];
        index.Seek(-BlockRow.Size, SeekOrigin.End);
        index.ReadExactly(row);
        try { if (BlockRow.Read(row).Kind != BlockKind.Stop) return "不完整"; }
        catch (InvalidDataException) { return "不完整"; }
        var files = source.Files();
        var segments = files.Where(f => RawRecordingReader.SegmentNumber(f.Name) != null).ToArray();
        if (segments.Length != m.Progress.Segment || segments.Sum(f => f.Length) != m.End.Received ||
            !files.Any(f => f.Name == "protocol.json" && f.Length == m.ProtocolBytes) ||
            !files.Any(f => f.Name == "frames.idx" && f.Length == m.FrameIndexBytes)) return "不完整";
        using var frames = source.Open("frames.idx");
        if (frames.Length < header.Length) return "不完整";
        frames.ReadExactly(header);
        return header.SequenceEqual(RawIndex.Header("MSF1", id)) ? "待核验" : "不完整";
    }
}
