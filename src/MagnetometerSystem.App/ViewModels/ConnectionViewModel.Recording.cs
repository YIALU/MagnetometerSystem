using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.App.ViewModels;

public partial class ConnectionViewModel
{
    private readonly RawRecordingCatalog? _rawCatalog;
    private readonly IDialogService _rawDialogs;
    private DispatcherTimer? _rawTimer;
    private bool _alerted;
    private RawSpaceLevel _warnedLevel;
    [ObservableProperty] private bool _canRetryFrameIndex;
    private int _stopVersion;
    [ObservableProperty] private bool _saveRawMessages = true;
    [ObservableProperty] private string _rawDirectory = "";
    [ObservableProperty] private string? _rawSummary;
    [ObservableProperty] private string? _rawWarning;
    [ObservableProperty] private string? _rawFailure;
    internal event Action<string>? RawFailureRaised;
    internal event Action<string>? RawWarningRaised;

    internal string? RawSessionId => _engine.RawSessionId;
    public bool CanConfigureRaw => !IsAcquiring && !IsConnecting;
    public string RawLocation => string.IsNullOrWhiteSpace(RawDirectory)
        ? _rawCatalog?.DefaultDirectory ?? "数据库旁的 raw 目录" : RawDirectory;
    public string RawOpenLocation => _engine.RawProgress?.Directory ?? RawLocation;
    internal void RefreshRawLocation()
    {
        OnPropertyChanged(nameof(RawLocation));
        OnPropertyChanged(nameof(RawOpenLocation));
    }
    partial void OnRawDirectoryChanged(string value) => RefreshRawLocation();

    [RelayCommand]
    private void SelectRawDirectory()
    {
        if (CanConfigureRaw && _rawDialogs.PickFolder("选择原始报文保存位置") is { } folder)
            RawDirectory = folder;
    }

    [RelayCommand]
    private void DefaultRawDirectory()
    {
        if (CanConfigureRaw) RawDirectory = "";
    }

    [RelayCommand]
    private Task OpenRawRootAsync() => RawFolders.OpenAsync(RawLocation, _rawDialogs);

    [RelayCommand]
    private Task OpenRawDirectoryAsync() => RawFolders.OpenAsync(RawOpenLocation, _rawDialogs);

    private async Task<RawFileRecorder?> PrepareRawAsync(int version)
    {
        RawFailure = RawWarning = RawSummary = null;
        _alerted = CanRetryFrameIndex = false;
        _warnedLevel = RawSpaceLevel.Normal;
        if (_rawCatalog == null) return null;
        if (!SaveRawMessages) return _rawCatalog.Create(enabled: false);
        string root = RawLocation;
        try
        {
            var volume = await _rawCatalog.CheckAsync(root);
            if (version != _stopVersion) return null;
            var warning = string.Join("。", new[] { volume.SpaceWarning(0), volume.MediaWarning(0, 0) }
                .Where(message => message != null));
            if (warning.Length > 0 &&
                !_rawDialogs.Confirm($"{warning}。\n原始报文保存位置：{root}\n继续连接吗？", "检查原始报文保存位置"))
            {
                StatusMessage = "已取消连接，可更换原始报文保存位置。";
                return null;
            }
            _warnedLevel = volume.Level(0);
            return _rawCatalog.Create(root);
        }
        catch (Exception ex)
        {
            if (version != _stopVersion) return null;
            var reason = ex is TimeoutException ? "目录检查超时" : ex.Message;
            RawFailure = $"原始报文写入失败，未开始采集。{reason}。位置：{root}。请检查空间和权限，或更换保存位置后重新连接。";
            ReportError(RawFailure);
            AlertOnce();
            return null;
        }
    }

    private string RecordingFailure(AcquisitionFault fault)
    {
        var raw = _engine.RawProgress;
        var save = _engine.SaveState;
        long received = _engine.ReceivedBytes;
        long confirmed = raw?.Flushed ?? 0;
        bool framesOnly = fault.FrameIndexOffset != null && confirmed == received;
        string conclusion = framesOnly ? "帧索引写入失败，原始报文完整" : "原始报文写入失败";
        bool finished = !_engine.IsActive || _engine.StopError != null;
        string stopped = !finished ? "正在停止采集" :
            fault.Segment == 0 && received == 0 ? "未开始采集" : "已停止采集";
        string detail = fault.Segment == 0 ? "" : $"第 {fault.Segment} 段，";
        if (fault.FrameIndexOffset is { } frameOffset) detail += $"帧索引字节位置 {frameOffset:N0}。";
        else if (fault.BlockSequence > 0 && fault.ByteOffset < received)
            detail += $"第 {fault.BlockSequence} 块，字节位置 {fault.ByteOffset:N0}。";
        if (fault.Segment > 0)
            detail += raw is { Flushed: > 0, FlushedSequence: > 0 }
                ? $"原文已确认刷盘 {confirmed:N0} 字节，块索引已写至第 {raw.FlushedSequence} 块。" : $"已确认刷盘 {confirmed:N0} 字节。";
        if (finished && raw != null)
        {
            detail += ByteOutcome(received, raw);
            long unparsed = confirmed - (received - _engine.UnacceptedBytes);
            if (unparsed > 0) detail += $"另有 {unparsed:N0} 字节未形成读数，已在原始报文里。";
            if (raw.FrameIndexFailed) detail += raw.FrameIndexPending
                ? "帧索引尚未补齐，请腾出空间后点“重试写入”。"
                : raw.FrameIndexRepaired ? "帧索引已补写，会话仍标为不完整。" : "帧索引未确认，请保留报文目录。";
        }
        string advice = save.Pending > 0 && finished ? "未提交的读数仍在内存里，请不要关闭软件，腾出空间后点“重试写入”。"
            : "请检查磁盘空间、连接和权限，或更换保存位置后重新连接。";
        return $"{conclusion}，{stopped}。{fault.Reason}。位置：{fault.Location}。{detail}" +
            $"已接纳 {save.Accepted:N0} 条，已提交 {save.Saved:N0} 条。{advice}";
    }

    private static string ByteOutcome(long received, RawProgress raw, long from = 0)
    {
        long lost = received - Math.Max(from, raw.Written);
        long unconfirmed = raw.Written - Math.Max(from, raw.Flushed);
        return (lost > 0 ? $"{lost:N0} 字节没有写入，已丢失。" : "") +
            (unconfirmed > 0 ? $"{unconfirmed:N0} 字节已写入，未确认刷盘。" : "");
    }

    internal static string DescribeUnaccepted(long missing, long received, RawProgress? raw)
    {
        if (raw == null) return $" 另有 {missing:N0} 字节未形成已接纳的读数，没有保存。";
        long confirmed = Math.Clamp(raw.Flushed - (received - missing), 0, missing);
        if (confirmed == missing) return $" 另有 {missing:N0} 字节未接纳，已在原始报文里。";
        string saved = confirmed > 0 ? $"其中 {confirmed:N0} 字节已在原始报文里。" : "";
        return $" 另有 {missing:N0} 字节未接纳。{saved}{ByteOutcome(received, raw, received - missing)}";
    }

    private void ShowRecordingState()
    {
        if (_rawCatalog == null) return;
        RefreshRawLocation();
        RefreshRawProgress();
        if (_engine.IsActive && _engine.RawProgress != null && Application.Current?.Dispatcher is { } dispatcher)
        {
            _rawTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
                (_, _) => RefreshRawProgress(), dispatcher);
            _rawTimer.Start();
        }
        else _rawTimer?.Stop();

        if (_engine.ReceiveFault is { Source: AcquisitionFaultSource.Recording } fault)
        {
            RawFailure = RecordingFailure(fault);
            RawWarning = _engine.RawProgress?.ManifestWarning;
            if (!_engine.IsActive || _engine.StopError != null) AlertOnce();
        }
    }

    private void AlertOnce()
    {
        if (_alerted || RawFailure == null) return;
        _alerted = true;
        RawFailureRaised?.Invoke(RawFailure);
    }

    private void RefreshRawProgress()
    {
        if (_rawCatalog == null) return;
        if (_engine.RawProgress is not { } raw)
        {
            RawSummary = IsAcquiring && !SaveRawMessages ? "未开启原始报文，本次只保存读数，无法还原报文。" : null;
            RawWarning = null;
            return;
        }
        ReceivedByteCount = _engine.ReceivedBytes;
        bool receiving = IsAcquiring && !IsStoppedUnsaved && _engine.ReceiveFault == null;
        bool finished = !_engine.IsActive || _engine.StopError != null;
        CanRetryFrameIndex = !_engine.IsActive && raw.FrameIndexPending;
        RawWarning = receiving ? raw.Warning : raw.ManifestWarning;
        if (receiving && raw.SpaceLevel > _warnedLevel && RawWarning != null)
        {
            _warnedLevel = raw.SpaceLevel;
            RawWarningRaised?.Invoke(RawWarning);
        }
        long pending = Math.Max(0, ReceivedByteCount - raw.Written);
        string tail = finished ? ByteOutcome(ReceivedByteCount, raw) : $"待写 {pending:N0} 字节";
        RawSummary = $"原始报文  {RawFolders.Size(raw.FileBytes)}    已写入 {raw.Written:N0} 字节    已刷盘 {raw.Flushed:N0} 字节    {tail}";
        if (receiving && raw.MediaWarning != null) RawSummary += "    " + raw.MediaWarning;
    }
}
