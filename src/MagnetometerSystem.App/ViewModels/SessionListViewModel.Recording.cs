using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.App.ViewModels;

public partial class SessionListViewModel
{
    private readonly RawRecordingCatalog? _rawCatalog;
    private readonly SemaphoreSlim _lookup = new(1, 1);
    private long _revision;
    private string? _configuredRoot;
    private CancellationTokenSource? _scan;

    [ObservableProperty] private IReadOnlyList<RecordingCandidate> _candidates = [];
    [ObservableProperty] private string _scanNotice = "检查原始报文目录";
    internal string? BusyRecordingId => _engine.IsActive || _engine.RawProgress?.FrameIndexPending == true
        ? _engine.RawSessionId ?? _engine.SaveState.SessionId : null;

    internal void StartDiscovery(string? configuredRoot)
    {
        _configuredRoot = configuredRoot;
        _ = DiscoverAsync();
    }

    [RelayCommand]
    private async Task DiscoverAsync()
    {
        if (_rawCatalog == null) return;
        _scan?.Cancel();
        using var scan = new CancellationTokenSource();
        _scan = scan;
        string[] roots = [_rawCatalog.DefaultDirectory, _configuredRoot ?? ""];
        var active = BusyRecordingId;
        var catalogs = _rawCatalog.ScanCatalogs;
        ScanNotice = "正在检查原始报文目录…";
        try
        {
            var candidates = await Task.Run(() => RawDirectoryScanner.Discover(roots, catalogs, active, scan.Token))
                .WaitAsync(TimeSpan.FromSeconds(15));
            if (scan.IsCancellationRequested) return;
            Candidates = candidates.Where(c => !RawDirectoryScanner.IsActiveDirectory(c.DirectoryPath, BusyRecordingId)).ToArray();
            int flagged = Candidates.Count(c => c.State is not ("待核验" or "未收到数据"));
            ScanNotice = flagged > 0 ? $"发现 {flagged} 个异常或暂不可查目录，打开后可核验" : $"原始报文目录 {Candidates.Count} 个 · 打开后核验";
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            scan.Cancel();
            if (_scan == scan) ScanNotice = "部分目录暂不可查，请手动选择或重新扫描";
        }
        finally { if (_scan == scan) _scan = null; }
    }


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedRaw))]
    private IReadOnlyDictionary<string, RawAttachment> _rawAttachments = new Dictionary<string, RawAttachment>();
    public RawAttachment? SelectedRaw => SelectedSession == null ? null : RawAttachments.GetValueOrDefault(SelectedSession.Id);

    private void RefreshRawAttachments()
    {
        if (_rawCatalog == null) return;
        long revision = Interlocked.Increment(ref _revision);
        if (Sessions.Count > 0) _ = LoadRawAttachmentsAsync(revision);
        else RawAttachments = new Dictionary<string, RawAttachment>();
    }

    // 文件系统可能位于移动盘或网络盘。一次只做一轮查询，不等待磁盘才显示数据库会话。
    private async Task LoadRawAttachmentsAsync(long revision)
    {
        await _lookup.WaitAsync();
        try
        {
            if (revision != Interlocked.Read(ref _revision)) return;
            // 数据库先结束时 SessionId 已清空，记录器仍可能在替换清单。
            string? active = _engine.IsActive ? _engine.RawSessionId ?? _engine.SaveState.SessionId : null;
            var ids = Sessions.Select(s => s.Id).Where(id => id != active).Distinct().ToArray();
            var catalog = _rawCatalog!;
            var attachments = await Task.Run(() =>
            {
                var found = new Dictionary<string, RawAttachment>();
                foreach (var id in ids)
                {
                    if (revision != Interlocked.Read(ref _revision)) break;
                    found[id] = catalog.Lookup(id);
                }
                return found;
            });
            if (revision != Interlocked.Read(ref _revision)) return;
            if (_engine.IsActive && active != null)
            {
                attachments[active] = _engine.RawProgress is { } progress
                    ? new(active, progress.Directory, progress.ManifestWarning != null ? "清单未更新" :
                        progress.Complete ? "完整" : _engine.ReceiveFault != null ? "不完整" : "保存中", progress.FileBytes)
                    : new(active, null, "未开启");
            }
            RawAttachments = attachments;
        }
        catch (Exception) { Trace.TraceError("原始报文登记读取失败。"); }
        finally { _lookup.Release(); }
    }

    private async Task<string> RawDeletionNoticeAsync(string id)
    {
        if (_rawCatalog == null) return "";
        string message = "\n只删除数据库会话和读数，原始报文及位置登记将保留。";
        try
        {
            var item = await Task.Run(() => _rawCatalog.Lookup(id)).WaitAsync(TimeSpan.FromSeconds(10));
            if (item.Directory == null) return item.State == "未开启" ? "\n此会话未开启原始报文。" : message;
            string size = item.State == "路径或清单失效" ? "大小未知" : RawFolders.Size(item.Size);
            return $"{message}\n原始报文（{size}）：{item.Directory}\n登记编号：{id}";
        }
        catch (TimeoutException) { return $"{message}\n目录暂时无法访问，大小未知。登记编号：{id}"; }
    }

    [RelayCommand(CanExecute = nameof(CanUseSelectedSession))]
    private Task OpenAttachmentAsync() => RawFolders.OpenAsync(SelectedRaw?.Directory, _dialogs);

    [RelayCommand]
    private Task OpenCatalogAsync() => RawFolders.OpenAsync(_rawCatalog?.CatalogDirectory, _dialogs);

    [RelayCommand(CanExecute = nameof(CanUseSelectedSession))]
    private async Task RelinkRawAsync()
    {
        if (_rawCatalog == null || SelectedSession is not { } selected || selected.Id == ActiveSessionId ||
            _dialogs.PickFolder("选择包含 manifest.json 的原始报文目录") is not { } folder) return;
        try
        {
            var item = await Task.Run(() => _rawCatalog.Relink(selected.Id, folder));
            _dialogs.Notify($"已按会话编号重新关联原始报文。\n{item.Directory}", "原始报文");
            RefreshRawAttachments();
        }
        catch (Exception ex) { _dialogs.Notify("未更改原始报文登记。" + ex.Message, "原始报文"); }
    }
}
