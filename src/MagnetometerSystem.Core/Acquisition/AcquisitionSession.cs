using System.Diagnostics;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;

namespace MagnetometerSystem.Core.Acquisition;

public sealed record AcquisitionSaveState(string? SessionId, bool Recording, long Accepted, long Saved,
    long Pending, bool DatabaseBusy, string? WriteError, Exception? Failure, bool IsBacklogged);

/// <summary>一个引擎只有一个关键接纳者。批量提交和重试交给存储服务，直至保存并结束成功才释放会话。</summary>
internal sealed class AcquisitionSession
{
    private const int FlushBatchSize = 500, FlushIntervalMs = 200;
    private readonly IDataStorageService _storage;
    private readonly DataBus _bus;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _enqueue = new();
    private readonly List<MagnetometerReading> _buffer = new(FlushBatchSize);
    private Timer? _timer;
    private long? _lastFlush, _pendingSince;
    private long _lastSaved;
    private bool _stalled;
    private string? _id;
    private bool _accepting;
    private long _accepted, _baseline;
    private DateTime? _stoppedAt;
    private Exception? _error;
    private string? _writeError;

    public string Name { get; private set; } = "";
    public DateTime StartedUtc { get; private set; }
    public event Action? Changed;
    public Exception? CreationFailure { get; private set; }

    public AcquisitionSession(DataBus bus, IDataStorageService storage, TimeProvider time)
    {
        (_bus, _storage, _time) = (bus, storage, time);
        bus.AcquisitionStarting += StartAsync;
        bus.AcquisitionStopping += StopAsync;
        bus.RegisterAcquisitionReadingAcceptor(Accept);
        bus.ReadingReceived += OnAccepted;
        bus.AcceptanceFaulted += OnFault;
        storage.WriteStatusChanged += OnWriteStatus;
    }

    // 正常的 200 ms 批量保存也有待写。只有积压达到两批，或一秒没有提交进展时才提示。
    private void OnWriteStatus(StorageWriteStatus status)
    {
        lock (_buffer)
        {
            if (status.SavedReadings > _lastSaved)
            {
                _lastSaved = status.SavedReadings;
                _pendingSince = _accepted > _lastSaved - _baseline ? _time.GetTimestamp() : null;
                _stalled = false;
            }
        }
        Changed?.Invoke();
    }

    private void CheckProgress(string id)
    {
        lock (_buffer)
        {
            if (_id != id || !_accepting || _stalled || _pendingSince is not { } since ||
                _time.GetElapsedTime(since) < TimeSpan.FromSeconds(1)) return;
            _stalled = true;
        }
        Changed?.Invoke();
    }

    public AcquisitionSaveState State
    {
        get
        {
            var status = _storage.WriteStatus;
            lock (_buffer)
            {
                long saved = Math.Max(0, status.SavedReadings - _baseline);
                return new(_id, _accepting, _accepted, saved, Math.Max(0, _accepted - saved),
                    status.IsDatabaseBusy, _writeError ?? status.LastError, _error,
                    _accepted > saved && (_stalled || _accepted - saved >= 2 * FlushBatchSize));
            }
        }
    }

    private async Task StartAsync(SensorConfig config)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_id != null) throw new InvalidOperationException("上一个会话尚未完成保存，请先重试存储。");
            CreationFailure = null;
            StartedUtc = _bus.Clock.UtcNow;
            var name = Name = AcquisitionEngine.DefaultSessionName(config.ProtocolType, StartedUtc.ToLocalTime());
            long baseline = _storage.WriteStatus.SavedReadings;
            var id = await _storage.StartSessionAsync(name, config, _bus.AcquisitionConnectionConfig ?? new()).ConfigureAwait(false);
            StartedUtc = _storage.GetSessionStartUtc(id) ?? StartedUtc;
            lock (_buffer)
            {
                _id = id;
                _baseline = _lastSaved = baseline;
                _pendingSince = null;
                _stalled = false;
                _accepted = 0;
                _error = null;
                _writeError = null;
                _lastFlush = null;
                _stoppedAt = null;
                _accepting = true;
            }
            Trace.TraceInformation($"采集会话已创建 {id}（{name}），通道 {string.Join("、", config.ChannelNames)}");
            _timer = new Timer(_ =>
            {
                _bus.Clock.Check();
                FlushIfNeeded(id, periodic: true);
                CheckProgress(id);
            }, null, FlushIntervalMs, FlushIntervalMs);
        }
        catch (Exception ex)
        {
            // 未建成的会话没有待写数据，连接操作负责显示失败原因。
            if (_id == null) CreationFailure = ex;
            else lock (_buffer) _error = ex;
            Trace.TraceError($"创建会话失败，本次不打开连接: {ex}");
            throw;
        }
        finally { _lifecycle.Release(); }
        Changed?.Invoke();
    }

    // 仅 DataBus 接纳锁 → 缓冲锁。传进来的已经是专属副本。
    private bool Accept(MagnetometerReading reading)
    {
        lock (_buffer)
        {
            if (!_accepting || _id == null) return false;
            reading.SessionId = _id;
            _buffer.Add(reading);
            _accepted++;
            return true;
        }
    }

    private void OnAccepted(MagnetometerReading _)
    {
        string? id;
        lock (_buffer)
        {
            id = _id;
            if (_accepted > _lastSaved - _baseline) _pendingSince ??= _time.GetTimestamp();
        }
        if (id != null) FlushIfNeeded(id, periodic: false);
        Changed?.Invoke();
    }

    private void FlushIfNeeded(string id, bool periodic)
    {
        try
        {
            lock (_buffer)
                if (_id != id || !_accepting || _buffer.Count == 0 ||
                    (!periodic && _buffer.Count < FlushBatchSize && _lastFlush is { } last &&
                     _time.GetElapsedTime(last).TotalMilliseconds < FlushIntervalMs)) return;
            var write = Enqueue(id);
            if (!write.IsCompletedSuccessfully) _ = ObserveWriteAsync(write, id);
        }
        catch (Exception ex) { ReportWriteFailure(ex, id); }
    }

    // 定时器与解析线程不能先后取走两批却倒序入队。只串行到存储接手，不等待提交。
    private Task Enqueue(string id)
    {
        lock (_enqueue)
        {
            MagnetometerReading[] batch;
            lock (_buffer)
            {
                if (_id != id || _buffer.Count == 0) return Task.CompletedTask;
                batch = _buffer.ToArray();
                _buffer.Clear();
                _lastFlush = _time.GetTimestamp();
            }
            try { return _storage.SaveReadingsAsync(batch); }
            catch
            {
                // 未能交给存储。已交接的异步失败由存储保留，不能在这里再加一次。
                lock (_buffer) _buffer.InsertRange(0, batch);
                throw;
            }
        }
    }

    private async Task ObserveWriteAsync(Task write, string id)
    {
        try { await write.ConfigureAwait(false); }
        catch (Exception ex) { ReportWriteFailure(ex, id); }
    }

    private void ReportWriteFailure(Exception error, string id)
    {
        _bus.PublishAcquisitionFault(error, () =>
        {
            lock (_buffer) return _id == id && _accepting;
        });
    }

    public void MarkStopped(DateTime atUtc)
    {
        lock (_buffer) _stoppedAt ??= atUtc;
    }

    // 普通帧用接收时钟加帧序，最后一帧可能比停止时的同一次时钟采样多几个 tick。
    public void IncludeReadingTime(DateTime atUtc)
    {
        lock (_buffer)
            if (_stoppedAt < atUtc) _stoppedAt = atUtc;
    }

    // 调用方持有缓冲锁。写入通知与停止时的等待可能交错，优先保留第一次写入失败的原因。
    private void RememberFailure(StorageWriteStatus status, Exception error)
    {
        if (_writeError == null && status.LastError != null)
        {
            _writeError = status.LastError;
            _error = status.WriteFailure ?? _error ?? error;
        }
        _error ??= error;
    }

    private void OnFault(Exception ex, long generation)
    {
        var now = _bus.Clock.UtcNow;
        var status = _storage.WriteStatus;
        Timer? timer;
        lock (_buffer)
        {
            if (generation != _bus.AcceptanceGeneration || _id == null) return;
            _accepting = false;
            _stoppedAt ??= now;
            RememberFailure(status, ex);
            timer = _timer;
        }
        try { timer?.Change(Timeout.Infinite, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
        Changed?.Invoke();
    }

    private async Task FlushAndWaitAsync(string id)
    {
        var tail = Enqueue(id);
        _ = tail.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        // 先告知存储正在等尾批，数据库占用才能切换到停止时限。
        await _storage.WaitForPendingWritesAsync().ConfigureAwait(false);
        await tail.ConfigureAwait(false);
    }

    private async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_id is not { } id) return;
            MarkStopped(_bus.Clock.UtcNow);
            lock (_buffer) _accepting = false;
            Changed?.Invoke();
            var timer = Interlocked.Exchange(ref _timer, null);
            if (timer != null) await timer.DisposeAsync().ConfigureAwait(false);
            await FlushAndWaitAsync(id).ConfigureAwait(false);
            await _storage.EndSessionAsync(id, _stoppedAt).ConfigureAwait(false);
            var saved = State;
            Trace.TraceInformation($"采集会话已结束 {id}: 接纳 {saved.Accepted} 条，已提交 {saved.Saved} 条");
            lock (_buffer) { _id = null; _error = null; _writeError = null; }
        }
        catch (Exception ex)
        {
            var status = _storage.WriteStatus;
            lock (_buffer) RememberFailure(status, ex);
            throw;
        }
        finally { _lifecycle.Release(); Changed?.Invoke(); }
    }

    // 物理断开可能尚未完成，重试失败仍应及时返回。成功后由引擎在连接门内结束同一个会话。
    public async Task<string?> RetryAsync()
    {
        string? id;
        lock (_buffer) id = _id;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (id == null || id != _id || _accepting) return null;
            Trace.TraceInformation($"重试保存会话 {id}，待保存 {State.Pending} 条");
            await _storage.RetryPendingWritesAsync().ConfigureAwait(false);
            await FlushAndWaitAsync(id).ConfigureAwait(false);
            lock (_buffer) { _error = null; _writeError = null; }
            return id;
        }
        catch (Exception ex)
        {
            var status = _storage.WriteStatus;
            lock (_buffer) RememberFailure(status, ex);
            throw;
        }
        finally { _lifecycle.Release(); Changed?.Invoke(); }
    }
}
