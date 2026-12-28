using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>编辑框只绑定字符串，未完成或无效的编辑不能沿用旧的预览或导出上次结果。</summary>
public partial class RestoreField : ObservableObject
{
    public string Label { get; }
    [ObservableProperty] private string _channel;
    [ObservableProperty] private string _scale;
    [ObservableProperty] private string _offset;

    public RestoreField(string label, int channel, double scale, double offset)
    {
        Label = label;
        _channel = channel.ToString(CultureInfo.InvariantCulture);
        _scale = scale.ToString("R", CultureInfo.InvariantCulture);
        _offset = offset.ToString("R", CultureInfo.InvariantCulture);
    }

    public (int Channel, double Scale, double Offset) Parse()
    {
        if (!int.TryParse(Channel, out int index) ||
            !double.TryParse(Scale, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) ||
            !double.TryParse(Offset, NumberStyles.Float, CultureInfo.InvariantCulture, out var offset) ||
            !double.IsFinite(scale) || !double.IsFinite(offset))
            throw new InvalidDataException("通道序号、倍率或偏移无效，请检查临时参数。");
        return (index, scale, offset);
    }
}

public sealed record RestoreLine(string Category, string Text, long Segment, long Offset, int Length,
    long? Block, string Time = "") : IByteRange;

public partial class OfflineRestoreViewModel : ObservableObject
{
    private readonly IDialogService _dialogs = new WpfDialogService();
    private RawRecordingReader? _source;
    private CancellationTokenSource? _running;
    private long _viewRevision, _page;
    private string? _snapshot, _expected;
    private const int Width = 128;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _protocolJson = "";
    [ObservableProperty] private string _protocolName = "";
    [ObservableProperty] private string _delimiter = "";
    [ObservableProperty] private bool _canEditDelimiter;
    [ObservableProperty] private IReadOnlyList<RestoreField> _fields = [];
    [ObservableProperty] private RestoreResult? _result;
    [ObservableProperty] private RecordingReport? _report;
    [ObservableProperty] private bool _includeSource;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _hex = "";
    [ObservableProperty] private string _plain = "";
    [ObservableProperty] private string _segmentText = "1";
    [ObservableProperty] private string _offsetText = "0";
    [ObservableProperty] private string _pageText = "";
    [ObservableProperty] private RestoreLine[] _readings = [], _issues = [], _original = [];
    [ObservableProperty] private ProtocolConfig? _choice;

    public IReadOnlyList<ProtocolConfig> Protocols { get; } =
    [
        ProtocolConfig.CreateDefaultAsciiTriaxial(), ProtocolConfig.CreateDefaultAsciiDualTriaxial(),
        ProtocolConfig.CreateDefaultBinaryTriaxial(), ProtocolConfig.CreateDefaultBinaryTriaxialSegments(),
        ProtocolConfig.CreateCct5Gradiometer(), ProtocolConfig.CreateZdzC08(),
        ProtocolConfig.CreateZdzC08MagneticOnly(), ProtocolConfig.CreateCtmbs3X2000()
    ];

    public bool CanExport => !Busy && Result is { Valid: > 0 };
    public bool CanSaveReport => !Busy && Report != null;
    public bool CanNext => !Busy && Result is { } r &&
        Math.Max(Math.Max(r.Valid, r.Rejected + r.Skipped + r.Partial),
            Math.Max(r.Report.FrameCount, r.Report.ClockJumpCount)) > _page + OfflineRestoreEngine.PageSize;
    public bool CanPrevious => !Busy && _page > 0;
    public bool Ready => !Busy && _source != null;
    private void Buttons()
    {
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanSaveReport));
        OnPropertyChanged(nameof(CanNext));
        OnPropertyChanged(nameof(CanPrevious));
        OnPropertyChanged(nameof(Ready));
    }

    partial void OnChoiceChanged(ProtocolConfig? value)
    {
        if (value != null) ProtocolJson = value.ToJson();
    }

    partial void OnProtocolJsonChanged(string value)
    {
        Invalidate();
        var p = ProtocolConfig.FromJson(value);
        ProtocolName = p == null ? "请选择协议" : p.Name + (value == _snapshot ? " · 采集快照" : " · 临时协议");
        CanEditDelimiter = p is { ParserKind: ParserKind.Auto, Category: ProtocolCategory.Ascii };
        Delimiter = p?.AsciiDelimiter?.Replace(@"\", @"\\").Replace("\t", @"\t") ?? "";
        Fields = p == null || p.ParserKind != ParserKind.Auto ? [] : UsesBinarySegments(p)
            ? p.Segments.Where(s => s.Type == SegmentType.DataField)
                .Select(s => new RestoreField($"{s.Name} [{s.Unit}]", s.ChannelIndex, s.Scale, s.Offset)).ToArray()
            : p.FieldMappings.Select(f => new RestoreField($"{f.Name} [{f.Unit}] · 源 {f.ByteOffset}",
                f.ChannelIndex, f.Scale, f.Offset)).ToArray();
        foreach (var field in Fields) field.PropertyChanged += (_, _) => Invalidate();
    }

    partial void OnDelimiterChanged(string value) => Invalidate();

    private static bool UsesBinarySegments(ProtocolConfig p) => p.Category == ProtocolCategory.Binary && p.UsesSegments;

    private static string ParseDelimiter(string text)
    {
        // 只解释编辑框展示的两种转义。保留复合分隔符的空格，也区分 Tab 和字面量反斜杠加 t。
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '\\' or 't')
                result.Append(text[++i] == 't' ? '\t' : '\\');
            else result.Append(text[i]);
        }
        return result.ToString();
    }

    private void Invalidate()
    {
        if (!_loading) _running?.Cancel();
        _page = 0;
        PageText = "";
        Readings = Issues = [];
        Result = null;
        if (Report != null) Status = "参数已变化，请重新还原。";
        Buttons();
    }

    private ProtocolConfig Edited()
    {
        var p = ProtocolConfig.FromJson(ProtocolJson) ?? throw new InvalidDataException("请先选择有效的协议。");
        if (CanEditDelimiter) p.AsciiDelimiter = ParseDelimiter(Delimiter);
        int n = 0;
        if (p.ParserKind == ParserKind.Auto && UsesBinarySegments(p))
        {
            foreach (var s in p.Segments.Where(s => s.Type == SegmentType.DataField))
                (s.ChannelIndex, s.Scale, s.Offset) = Fields[n++].Parse();
        }
        else if (p.ParserKind == ParserKind.Auto)
        {
            foreach (var f in p.FieldMappings) (f.ChannelIndex, f.Scale, f.Offset) = Fields[n++].Parse();
        }
        p.Validate();
        return p;
    }

    [RelayCommand]
    private void ResetSnapshot()
    {
        Choice = null;
        ProtocolJson = "";
        ProtocolJson = _snapshot ?? "";
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        if (_dialogs.PickOpenFile("临时载入协议", "JSON 协议|*.json", ".json") is not { } file) return;
        try
        {
            if (new FileInfo(file).Length > 4_000_000) throw new InvalidDataException();
            var protocol = ProtocolConfig.FromJson(await File.ReadAllTextAsync(file)) ?? throw new InvalidDataException();
            protocol.Validate();
            Choice = null;
            ProtocolJson = "";
            ProtocolJson = protocol.ToJson();
        }
        catch (Exception) { Status = "无法读取该协议，请检查格式和通道映射。"; }
    }

    public async Task OpenAsync(string directory, string? expectedId = null)
    {
        Cancel();
        _source = new RawRecordingReader(directory);
        _expected = expectedId;
        _snapshot = null;
        Report = null;
        Summary = Hex = Plain = "";
        Original = [];
        Invalidate();
        await ExecuteAsync(async (source, ct, progress) =>
        {
            var snapshot = await Task.Run(source.ReadProtocol, ct);
            ct.ThrowIfCancellationRequested();
            _snapshot = snapshot?.ToJson();
            // 载入快照不触发用户编辑的取消逻辑。
            _loading = true;
            try { ResetSnapshot(); }
            finally { _loading = false; }
            if (snapshot != null)
                await CalculateAsync(source, snapshot, 0, ct, progress);
            else
            {
                var report = await Task.Run(() => source.Scan(ct: ct, progress: progress), ct);
                ct.ThrowIfCancellationRequested();
                Present(report);
                Status = "协议快照或时间规则不可用。可查看原文，或选择其他协议后还原。";
            }
        });
        if (Report?.Segments.FirstOrDefault() is { } first)
            await LocateAsync(first.Segment, first.Verified < first.Bytes ? first.Verified : 0);
    }

    private bool _loading;

    [RelayCommand]
    private Task RestoreAsync() => ShowPageAsync(0);

    [RelayCommand]
    private Task PreviousAsync() => ShowPageAsync(Math.Max(0, _page - OfflineRestoreEngine.PageSize));

    [RelayCommand]
    private Task NextAsync() => ShowPageAsync(_page + OfflineRestoreEngine.PageSize);

    private Task ShowPageAsync(long start) =>
        ExecuteAsync((source, ct, progress) => CalculateAsync(source, Edited(), start, ct, progress));

    private async Task CalculateAsync(RawRecordingReader source, ProtocolConfig p, long start, CancellationToken ct,
        IProgress<RestoreProgress> progress)
    {
        var result = await Task.Run(() => OfflineRestoreEngine.Restore(source, p, ct: ct, progress: progress, start: start), ct);
        ct.ThrowIfCancellationRequested();
        if (Report != null && result.Report.Fingerprint != Report.Fingerprint)
            throw new RecordingChangedException();
        Present(result.Report);
        _page = start;
        Result = result;
        string[] labels = p.DerivedChannelNames.Zip(p.DerivedChannelUnits, (n, u) => $"{n} [{u}]").ToArray();
        Readings = result.Rows.Select(r => new RestoreLine($"第 {r.Ordinal} 条",
            string.Join("    ", labels.Zip(r.Values, (name, v) => $"{name}  {v:R}")), r.Segment,
            r.Offset, r.Length, r.BlockSequence, r.TimestampUtc.ToString("O"))).ToArray();
        Issues = result.Diagnostics.Select(d => new RestoreLine(d.Kind, d.Reason, d.Segment, d.Offset, d.Length, d.BlockSequence)).ToArray();
        PageText = $"第 {start / OfflineRestoreEngine.PageSize + 1} 页 · 每类最多 200 条";
        Status = $"有效 {result.Valid:N0} 条 · 拒收 {result.Rejected:N0} · 跳过 {result.Skipped:N0} · 残帧 {result.Partial:N0}" +
            (result.Valid == 0 ? "。没有有效读数，请查看拒收原因或更换协议。" : "。另存包含所有有效读数。");
    }

    private void Present(RecordingReport report)
    {
        if (_expected != null && (!Guid.TryParse(_expected, out var id) || report.SessionId != id))
        {
            _source = null;
            throw new InvalidDataException("会话编号不一致或无法核对，请单独打开该目录。");
        }
        Report = report;
        Summary = $"原始报文{report.State}  ·  共 {report.TotalBytes:N0} 字节，核验通过 {report.VerifiedBytes:N0}，" +
            $"未索引 {report.UnindexedBytes:N0}（仅查看），无法确认 {report.UncertainBytes:N0}，已知缺失 {report.MissingBytes:N0}";
        Original = report.OriginalFrames.Select(f => new RestoreLine(f.Kind switch
        {
            Core.Acquisition.RawFrameKind.Accepted => $"接纳 {f.Ordinal}",
            Core.Acquisition.RawFrameKind.NotAccepted => "未接纳",
            Core.Acquisition.RawFrameKind.Partial => "残帧",
            Core.Acquisition.RawFrameKind.Rejected => "拒收",
            _ => "跳过"
        }, f.Detail, f.Segment, f.Offset, f.Length, null)).ToArray();
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (Result is not { Valid: > 0 } preview || Busy) return;
        if (!preview.Report.Complete && !_dialogs.Confirm(Summary + "\n仅另存核验通过的连续范围中的读数，是否继续？", "部分还原")) return;
        string fileName = preview.Report.Complete ? "离线还原.csv" : "部分还原.csv";
        if (_dialogs.PickSaveFile("另存到原始报文目录以外", "CSV 文件|*.csv", ".csv", fileName) is not { } path) return;
        bool provenance = IncludeSource;
        await ExecuteAsync(async (source, ct, progress) =>
        {
            await Task.Run(() => OfflineCsvExporter.Save(source, preview, path, provenance, ct, progress), ct);
            Status = $"已另存 {preview.Valid:N0} 条读数，源文件核对一致。";
        });
    }

    [RelayCommand]
    private async Task SaveReportAsync()
    {
        if (Report is not { } report || Busy) return;
        if (_dialogs.PickSaveFile("另存核验报告", "JSON 报告|*.json", ".json", "核验报告.json") is not { } path) return;
        await ExecuteAsync(async (source, ct, progress) =>
        {
            await Task.Run(() => OfflineCsvExporter.SaveReport(source, report, path, ct, progress), ct);
            Status = "核验报告已另存。";
        });
    }

    [RelayCommand]
    public void Cancel()
    {
        _running?.Cancel();
        _viewRevision++;
    }

    private async Task ExecuteAsync(Func<RawRecordingReader, CancellationToken, IProgress<RestoreProgress>, Task> work)
    {
        if (_source is not { } source) return;
        using var operation = new CancellationTokenSource();
        _running?.Cancel();
        _running = operation;
        Busy = true;
        Percent = 0;
        Buttons();
        Status = "正在读取原始报文…";
        var progress = new Progress<RestoreProgress>(p =>
        {
            if (operation != _running || operation.IsCancellationRequested) return;
            Percent = 100d * p.Current / Math.Max(1, p.Total);
            Status = $"{p.Phase}  {Percent:F0}%";
        });
        try { await work(source, operation.Token, progress); }
        catch (Exception error)
        {
            if (operation != _running) return;
            if (error is RecordingChangedException)
            {
                // 旧的完整性结论、展示的字节和导出资格只能用于同一份原始报文。
                Cancel();
                _source = null;
                Report = null;
                Summary = Hex = Plain = "";
                Original = [];
                Invalidate();
            }
            Status = error switch
            {
                OperationCanceledException => "已取消，未生成文件。",
                InvalidDataException or RecordingChangedException => error.Message,
                ArgumentException or JsonException => "协议参数无效，请检查列号、倍率和通道映射。",
                _ => "文件被占用或无法访问。请检查读写权限、空间，另存时请选择新文件名。"
            };
        }
        finally
        {
            if (operation == _running)
            {
                Busy = false;
                _running = null;
                Buttons();
            }
        }
    }

    [RelayCommand]
    private Task InspectAsync() => long.TryParse(SegmentText, out long segment) && long.TryParse(OffsetText, out long offset)
        ? LocateAsync(segment, offset) : Task.CompletedTask;

    public async Task LocateAsync(long segment, long offset)
    {
        if (_source is not { } source) return;
        long revision = ++_viewRevision;
        SegmentText = segment.ToString();
        OffsetText = offset.ToString();
        try
        {
            var bytes = await Task.Run(() => source.ReadBytes(segment, offset, Width));
            if (revision != _viewRevision) return;
            Hex = bytes.Hex;
            Plain = bytes.Text.Length == 0 ? "已到段尾" : bytes.Text;
        }
        catch (Exception)
        {
            if (revision != _viewRevision) return;
            Hex = "";
            Plain = "无法读取，请检查段号、字节偏移和文件状态。";
        }
    }

    [RelayCommand]
    private Task MoveBytesAsync(string direction) =>
        long.TryParse(SegmentText, out long segment) && long.TryParse(OffsetText, out long offset)
            ? LocateAsync(segment, direction == "-" ? Math.Max(0, offset - Width) : offset + Width) : Task.CompletedTask;
}
