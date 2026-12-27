using System.Diagnostics;
using MagnetometerSystem.Core.Acquisition;

namespace MagnetometerSystem.Infrastructure.Recording;

public sealed partial class RawFileRecorder
{
    private RawEnd? _end;
    private string _state = "未完成";

    public async Task CloseAsync(RawEnd end)
    {
        if (!_abandoned.IsEmpty)
        {
            if (_frameFailure) _progress = Progress with { FrameIndexFailed = true };
            await ReleaseHandlesAsync().ConfigureAwait(false);
            return;
        }

        RawRecordingException? failure = null;
        try
        {
            await RunAsync(() =>
            {
                try { FinishSegments(end); }
                catch (Exception ex) { failure = new RawRecordingException(ex.Message, ex, _flushing); }
                if (_failed || failure != null) FlushPrefix();

                // 原文、帧索引和清单互不短路。已经失败的帧批次只能核对半行之后再补。
                bool pending = _frameFailure && _frameRows.Length != 0;
                try
                {
                    if (!_frameFailure) FlushFrames(_frames);
                    _frames.Flush(true);
                }
                catch (Exception ex)
                {
                    _frameFailure = pending = true;
                    failure ??= new RawRecordingException(ex.Message, ex, frameIndexOffset: _frameBytes);
                }
                if (!_abandoned.IsEmpty) return;
                _blockBytes = _blocks.Position;
                RefreshSize();
                _progress = Progress with { FrameIndexPending = pending, FrameIndexFailed = _frameFailure };
            }, writing: true).ConfigureAwait(false);
        }
        finally { await ReleaseHandlesAsync().ConfigureAwait(false); }

        if (failure != null && end.Fault?.Source != AcquisitionFaultSource.Recording)
        {
            _failed = true;
            var fault = new AcquisitionFault(AcquisitionFaultSource.Recording, failure.Message, Location,
                Progress.Segment, Progress.LastSequence, Progress.Written, end.Accepted, end.Saved, failure.FrameIndexOffset);
            end = end with { Reason = failure.Message, Fault = fault };
        }
        bool complete = !_failed && failure == null && Progress.Flushed == end.Received &&
            end.Fault?.Source is not (AcquisitionFaultSource.Recording or AcquisitionFaultSource.ReceiveBacklog);
        _state = end.Received == 0 && end.Fault?.Source == AcquisitionFaultSource.Connection
            ? "未收到数据" : complete ? "完整" : "不完整";
        _end = end;
        await PublishEndAsync(end).ConfigureAwait(false);
        if (failure != null) throw failure;
    }

    private void FinishSegments(RawEnd end)
    {
        if (_failed) return;
        if (_rx != null) EndSegment(default);
        WriteJumps();
        foreach (var (path, length) in _segments)
            if (new FileInfo(path).Length != length) throw new IOException("原始报文段长度发生变化");
        if (_segments.Sum(s => s.Bytes) != Progress.Written) throw new IOException("原始报文总长度不符");
        if (end.Fault == null && end.Received != Progress.Written) throw new IOException("原始报文未全部写入");
        WriteRow(new(BlockKind.Stop, end.Fault?.BlockSequence ?? Progress.LastSequence,
            Progress.Segment, end.Fault?.ByteOffset ?? Progress.Written, Status: end.Fault == null ? 0 : (int)end.Fault.Source + 1));
        _blocks.Flush(true);
    }

    private void FlushPrefix()
    {
        // 只核实已经落到原文的前缀。半块不发布给解析器，也不伪造检查点或覆盖最初的故障。
        try
        {
            if (_rx != null)
            {
                long length = _rx.Length;
                long written = Progress.Written - Progress.SegmentBytes + length;
                _progress = Progress with { Written = written, SegmentBytes = length };
                BeforeIo?.Invoke("flush");
                _rx.Flush(true);
                if (_abandoned.IsEmpty)
                    _progress = Progress with { Flushed = written, FlushedSequence = Progress.LastSequence };
            }
        }
        catch (Exception) { Trace.TraceWarning($"原始报文补刷未完成，会话 {_session.Id}"); }
        try { _blocks.Flush(true); }
        catch (Exception) { Trace.TraceWarning($"块索引补刷未完成，会话 {_session.Id}"); }
    }

    public async Task RetryCloseAsync(long saved)
    {
        if (_end == null || !_abandoned.IsEmpty || (!Progress.FrameIndexPending && Progress.ManifestWarning == null &&
            (_state != "不完整" || saved == _end.Saved))) return;
        // 重试可能在很久之后。目录被移动或被另一个会话占用时，不覆盖新的清单。
        try { await RunAsync(() => RawRecordingCatalog.ReadManifest(_session.Id, Location)).ConfigureAwait(false); }
        catch (RawRecordingException)
        {
            Trace.TraceWarning($"补写前无法核对清单，会话 {_session.Id}");
            return;
        }
        if (Progress.FrameIndexPending)
        {
            long before = _frameBytes;
            try
            {
                await RunAsync(RetryFrames).ConfigureAwait(false);
                _progress = Progress with { FrameIndexPending = false, FrameIndexRepaired = true };
            }
            catch (RawRecordingException) { Trace.TraceWarning($"帧索引补写未完成，会话 {_session.Id}"); }
            if (!_abandoned.IsEmpty)
            {
                _progress = Progress with { FrameIndexPending = false };
                return;
            }
            _progress = Progress with { FileBytes = Progress.FileBytes + _frameBytes - before };
        }
        _end = _end with { Saved = saved };
        await PublishEndAsync(_end).ConfigureAwait(false);
    }

    private async Task PublishEndAsync(RawEnd end)
    {
        long before = _manifestBytes;
        _progress = Progress with { ManifestWarning = null };
        try
        {
            await RunAsync(() => Manifest(_state, end, replace: true)).ConfigureAwait(false);
            _progress = Progress with { Complete = _state == "完整", FileBytes = Progress.FileBytes - before + _manifestBytes };
        }
        catch (RawRecordingException)
        {
            Trace.TraceWarning($"原始报文清单未更新，会话 {_session.Id}");
            string prefix = Progress.Flushed == end.Received ? "原始报文已确认刷盘，" : "";
            _progress = Progress with { ManifestWarning = $"{prefix}清单未更新，请保留报文目录并检查空间和文件占用。" };
        }
        if (!_abandoned.IsEmpty) return;
        try
        {
            var item = new RawAttachment(_session.Id, Location, Progress.ManifestWarning == null ? _state : "清单未更新",
                Progress.FileBytes);
            await RunAsync(() => _catalog.Register(item, replace: true)).ConfigureAwait(false);
        }
        catch (RawRecordingException) { Trace.TraceWarning($"原始报文登记摘要更新失败，会话 {_session.Id}"); }
    }
}
