using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;

namespace MagnetometerSystem.Infrastructure.Recording;

public sealed record BytePreview(string Hex, string Text);

public sealed class RecordingChangedException() : IOException("原始报文已变化，请重新打开目录。") { }

/// <summary>只读打开一个独立的记录目录。无需目录登记、数据库或现场连接。</summary>
public sealed class RawRecordingReader(string directory) : IReadOnlyRecording
{
    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    private const int JsonLimit = 4 * 1024 * 1024;

    internal static string SegmentName(long number) => $"rx-{number:D4}.bin";

    internal static long? SegmentNumber(string name)
    {
        if (!name.StartsWith("rx-", StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || name.Length < 11) return null;
        return long.TryParse(name.AsSpan(3, name.Length - 7), NumberStyles.None, CultureInfo.InvariantCulture,
            out long n) && n > 0 && SegmentName(n).Equals(name, StringComparison.OrdinalIgnoreCase) ? n : null;
    }

    internal FileStream Open(string name)
    {
        string path = Path.Combine(Root, name);
        // 云占位文件也带 ReparsePoint。只拒绝实际重定向到其他文件的链接。
        if (Path.GetFileName(name) != name || new FileInfo(path).LinkTarget != null)
            throw new InvalidDataException("原始报文目录内不允许链接。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
    }

    internal string? ReadJson(string name)
    {
        try
        {
            using var file = Open(name);
            if (file.Length is 0 or > JsonLimit) return null;
            using var reader = new StreamReader(file, new UTF8Encoding(false, true));
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DecoderFallbackException) { return null; }
    }

    internal RawManifest? Manifest()
    {
        try { return ReadJson("manifest.json") is { } json ? JsonSerializer.Deserialize<RawManifest>(json) : null; }
        catch (JsonException) { return null; }
    }

    internal static bool MatchesTimeRule(ProtocolConfig snapshot, RawManifest? manifest) =>
        manifest == null || manifest.Version == RawIndex.Version && manifest.TimeRule ==
            (snapshot.ParserKind == ParserKind.Ctmbs3X2000 ? "ctmbs-device-v1" : "host-receipt-v1");

    public ProtocolConfig? ReadProtocol() =>
        Snapshot() is { } snapshot && MatchesTimeRule(snapshot, Manifest()) ? snapshot : null;

    internal ProtocolConfig? Snapshot()
    {
        try
        {
            if (ReadJson("protocol.json") is not { } text) return null;
            // v1 写入冻结后的完整配置。不能把空对象或缺少类型的片段解释成默认 ASCII。
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty(nameof(ProtocolConfig.Category), out _) ||
                !doc.RootElement.TryGetProperty(nameof(ProtocolConfig.ParserKind), out _)) return null;
            var snapshot = ProtocolConfig.FromJson(text);
            snapshot?.Validate();
            return snapshot;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException
            or FormatException or OverflowException or NullReferenceException) { return null; }
    }

    public BytePreview ReadBytes(long segment, long offset, int count)
    {
        if (segment < 1 || offset < 0 || count is < 1 or > 4096) throw new ArgumentOutOfRangeException();
        using var file = Open(SegmentName(segment));
        if (offset > file.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        file.Position = offset;
        var bytes = new byte[Math.Min((long)count, file.Length - offset)];
        file.ReadExactly(bytes);
        var text = new StringBuilder();
        foreach (byte b in bytes)
            text.Append(b switch
            {
                13 => @"\r", 10 => @"\n", 9 => @"\t", 92 => @"\\",
                >= 32 and <= 126 => ((char)b).ToString(), _ => $"\\x{b:X2}"
            });
        return new(BitConverter.ToString(bytes).Replace('-', ' '), text.ToString());
    }

    internal sealed record Entry(string Name, long Length, long Modified);
    internal Entry[] Files()
    {
        var entries = new DirectoryInfo(Root).EnumerateFiles()
            .Where(f => f.Name is "manifest.json" or "protocol.json" or "blocks.idx" or "frames.idx" ||
                        f.Name.StartsWith("rx-", StringComparison.OrdinalIgnoreCase) &&
                        f.Extension.Equals(".bin", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => new Entry(f.Name, f.Length, f.LastWriteTimeUtc.Ticks)).ToArray();
        if (entries.Length == 0) throw new InvalidDataException("请选择含原始报文或索引的会话目录。");
        return entries;
    }

    public string Fingerprint(CancellationToken ct = default, IProgress<RestoreProgress>? progress = null)
        => Fingerprint(Files(), ct, progress);

    private string Fingerprint(Entry[] files, CancellationToken ct, IProgress<RestoreProgress>? progress)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[256 * 1024];
        long total = files.Sum(e => e.Length), done = 0;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        foreach (var entry in files)
        {
            ct.ThrowIfCancellationRequested();
            using var input = Open(entry.Name);
            digest.AppendData(Encoding.UTF8.GetBytes(entry.Name + "\0"));
            BinaryPrimitives.WriteInt64LittleEndian(buffer, entry.Length);
            digest.AppendData(buffer, 0, 8);
            while (input.Read(buffer) is > 0 and var size)
            {
                ct.ThrowIfCancellationRequested();
                digest.AppendData(buffer, 0, size);
                done += size;
                if (progress != null && (timer.ElapsedMilliseconds >= 200 || done == total))
                {
                    progress.Report(new("核对源文件", done, total));
                    timer.Restart();
                }
            }
        }
        if (!files.SequenceEqual(Files())) throw new RecordingChangedException();
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    public RecordingReport Scan(Action<RecordingBlock>? consume = null, CancellationToken ct = default,
        IProgress<RestoreProgress>? progress = null, long frameStart = 0)
    {
        ct.ThrowIfCancellationRequested();
        var files = Files();
        string fingerprint = Fingerprint(files, ct, progress);
        var report = new RawRecordingVerifier(this, files, ct, progress).Verify(fingerprint, consume, frameStart);
        if (!files.SequenceEqual(Files())) throw new RecordingChangedException();
        return report;
    }
}
