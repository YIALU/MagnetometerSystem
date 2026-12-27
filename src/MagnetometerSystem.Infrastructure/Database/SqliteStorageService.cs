using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Dapper;
using Microsoft.Data.Sqlite;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 基于 SQLite + Dapper 的数据存储服务实现。
/// 新读数以有序数组写入 JSON，保留重名通道和辅助通道；兼容读取旧版按名称存储的字典。
/// 入队与提交分别计数，失败批次保留在内存并公开错误，等待明确重试。
/// </summary>
public partial class SqliteStorageService : IDataStorageService, IDisposable
{
    private readonly DatabaseInitializer _dbInit;
    private readonly DataBus _dataBus;
    private readonly Channel<PendingBatch> _writeChannel;
    private readonly Task _consumerTask;
    private bool _disposed;
    private readonly object _writeLock = new();
    private readonly List<PendingBatch> _failedBatches = [];
    private long _pendingReadings;
    private long _savedReadings;
    private int _queuedBatches;
    private Exception? _writeError;
    private long _pendingBytes;
    private long _nextBatchSequence;
    private bool _databaseBusy;
    /// <summary>最近一次让实时保存等待的占用错误；等待超时时作为原因附上。</summary>
    private SqliteException? _busyError;
    /// <summary>停止或重试时，为写完剩余读数等了多久；结束会话的重试时限从中扣除。</summary>
    private TimeSpan _drainWaited;
    private long? _drainStarted;
    private readonly StorageBusyLimits _busyLimits;
    /// <param name="Sequence">接收顺序；失败后保留的批次按它重写，不受谁先进入保留列表影响。</param>
    /// <param name="Receipts">各会话交来这批读数的时间；等待、重试时沿用。</param>
    private sealed record PendingBatch(MagnetometerReading[] Readings, long Sequence, Receipt[] Receipts)
    {
        public long Bytes { get; } = Readings.Sum(StorageBusyLimits.EstimateBytes);
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public event Action<StorageWriteStatus>? WriteStatusChanged;
    public StorageWriteStatus WriteStatus
    {
        get { lock (_writeLock) return new(_savedReadings, _pendingReadings, _writeError is null ? null : DatabaseErrorText.Text(_writeError), _databaseBusy) { WriteFailure = _writeError }; }
    }

    // 仅用于等待失败队列转入保留列表；落库确认依据待保存读数计数。
    private volatile bool _writerIdle;

    // 缓存 session_id -> 通道名（一个会话不会变）
    private readonly Dictionary<string, string[]> _channelNamesCache = new();
    private readonly object _channelNamesLock = new();

    private const int BatchSize = 500;

    // 本实例正在采集的会话：会话锁直到会话成功结束才释放，进程异常退出时由操作系统释放；计时用于得出结束时间。
    private readonly Dictionary<string, ActiveSession> _activeSessions = new();

    public SqliteStorageService(DatabaseInitializer dbInit, DataBus dataBus) : this(dbInit, dataBus, StorageBusyLimits.Default) { }

    internal SqliteStorageService(DatabaseInitializer dbInit, DataBus dataBus, StorageBusyLimits busyLimits)
    {
        _busyLimits = busyLimits;
        _dbInit = dbInit;
        _writeTurn = dbInit.WriteTurns.Turn;
        _dataBus = dataBus;

        _writeChannel = Channel.CreateUnbounded<PendingBatch>(
            new UnboundedChannelOptions { SingleReader = true });

        _consumerTask = Task.Run(ConsumeWriteQueueAsync);
        _dataBus.Clock.Jumped += OnClockJumped;
    }

    /// <inheritdoc />
    public DateTime? GetSessionStartUtc(string sessionId)
    {
        lock (_activeSessions) return _activeSessions.GetValueOrDefault(sessionId)?.Clock.StartedUtc;
    }

    public async Task<string> StartSessionAsync(string name, SensorConfig sensorConfig, ConnectionConfig connectionConfig)
    {
        var sessionId = Guid.NewGuid().ToString();
        var channelNames = sensorConfig.ChannelNames.ToArray();
        var channelUnits = sensorConfig.ChannelUnits.ToArray();
        if (!double.IsFinite(sensorConfig.SampleRate) || sensorConfig.SampleRate <= 0)
            throw new ArgumentException("采样率必须是正有限数值。", nameof(sensorConfig));
        if (channelNames.Length == 0 || channelNames.Length != sensorConfig.ChannelCount)
            throw new ArgumentException("会话通道名称数量必须与通道数一致。", nameof(sensorConfig));
        if (channelUnits.Length != channelNames.Length)
            throw new ArgumentException("会话通道单位数量必须与通道数一致。", nameof(sensorConfig));

        const string sql = """
            INSERT INTO sessions (id, name, started_at, sensor_type, sample_rate,
                channel_count, channel_names, channel_units, device_info, connection_type)
            VALUES (@Id, @Name, @StartedAt, @SensorType, @SampleRate,
                @ChannelCount, @ChannelNames, @ChannelUnits, @DeviceInfo, @ConnectionType)
            """;

        // 先持有会话锁再写入会话：其他实例看得到会话时，锁一定已被持有。
        var hold = DatabaseLocks.HoldNewSession(_dbInit.DatabasePath, sessionId);
        ActiveSession? active = null;
        try
        {
            active = new ActiveSession(sessionId, hold, _dataBus.Clock.BeginSession());
            lock (_activeSessions) _activeSessions[sessionId] = active;
            await ExecuteInTurnAsync(sql, new
            {
                Id = sessionId,
                Name = name,
                StartedAt = active.Clock.StartedUtc.ToString("O"),
                SensorType = sensorConfig.Type.ToString(),
                SampleRate = sensorConfig.SampleRate,
                ChannelCount = sensorConfig.ChannelCount,
                ChannelNames = JsonSerializer.Serialize(channelNames),
                ChannelUnits = JsonSerializer.Serialize(channelUnits),
                DeviceInfo = sensorConfig.SerialNumber,
                ConnectionType = connectionConfig.Type.ToString(),
            });
            active.IsCreated = true;
            if (active.Clock.Jumps.Count > 0) SaveClockJumps(); // 写入会话行期间发现的调整

            lock (_channelNamesLock)
            {
                _channelNamesCache[sessionId] = channelNames;
            }

            _dataBus.PublishSessionStarted(sessionId);
            return sessionId;
        }
        catch
        {
            // 调用方拿不到会话 ID，无法再结束它：在这里归还会话锁和采集时钟。会话行已写入时保留锁文件，以后按未正常结束处理。
            lock (_activeSessions) _activeSessions.Remove(sessionId);
            hold.DeleteFileOnRelease = active is not { IsCreated: true };
            if (active is null) hold.Dispose(); else active.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task EndSessionAsync(string sessionId, DateTime? stoppedAtUtc = null)
    {
        await WaitForPendingWritesAsync();
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        var count = await CountReadingsAsync(conn, sessionId);
        var clock = _dataBus.Clock;
        ActiveSession? active;
        lock (_activeSessions) active = _activeSessions.GetValueOrDefault(sessionId);
        var endedAt = stoppedAtUtc?.ToUniversalTime() ?? clock.UtcNow;
        // 采集引擎给出的停收时刻已包含普通读数同块内的 tick 增量。设备时间仍须检查是否超前。
        if (await LastReadingAsync(conn, sessionId) is { } last && last > endedAt)
            endedAt = last > (active is null ? clock.UtcNow : clock.LatestUtc(active.Clock)) ? clock.UtcNow : last;
        if (await StartedAtAsync(conn, sessionId) is { } startedAt && endedAt < startedAt) endedAt = startedAt;

        const string sql = """
            UPDATE sessions
            SET ended_at = @EndedAt, total_readings = @TotalReadings
            WHERE id = @Id
            """;

        var row = new
        {
            Id = sessionId,
            EndedAt = endedAt.ToString("O"),
            TotalReadings = count,
        };
        TimeSpan waited;
        lock (_writeLock) (waited, _drainWaited) = (_drainWaited, TimeSpan.Zero);
        await _dbInit.WriteTurns.WriteSessionEndAsync(async (conn, tx) =>
        {
            var updated = await conn.ExecuteAsync(sql, row, tx);
            if (active != null) await WriteClockJumpsAsync(conn, tx, [active]);
            return updated;
        }, waited);

        // 结束信息已提交才释放；失败时继续持有，其他实例仍不能删除。
        lock (_activeSessions)
        {
            if (_activeSessions.Remove(sessionId, out var ended))
            {
                ended.Hold.DeleteFileOnRelease = true;
                ended.Dispose();
            }
        }

        _dataBus.PublishSessionEnded(sessionId);
    }

    /// <summary>会话最后一条读数的时间（UTC）；没有读数时为 null。</summary>
    private static async Task<DateTime?> LastReadingAsync(SqliteConnection conn, string sessionId) =>
        await conn.ExecuteScalarAsync<string?>(
            "SELECT timestamp FROM readings WHERE session_id = @sessionId ORDER BY timestamp DESC LIMIT 1", new { sessionId })
            is { } last ? ParseUtc(last) : null;

    /// <summary>
    /// 与 <see cref="LastReadingAsync"/> 相同，但适用于早期版本创建的会话：带不同时区偏移的文本，最大的不一定是最晚的。
    /// 本次运行采集的会话只有当前格式，不需要这样扫描。
    /// </summary>
    private DateTime? LatestInstant(string sessionId)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
        using var tx = conn.BeginTransaction(deferred: true);
        DateTime? latest = null;
        long skipped = 0, firstSkipped = 0;
        void Skip(long id) { if (skipped++ == 0) firstSkipped = id; }
        foreach (var (id, text) in conn.Query<(long, string)>(
                     "SELECT id, timestamp FROM readings WHERE session_id = @sessionId AND timestamp GLOB @UtcTextFormat ORDER BY timestamp DESC",
                     new { sessionId, UtcTextFormat }, tx, buffered: false))
        {
            latest = TryParseUtc(text);
            if (latest != null) break;
            Skip(id);
        }
        foreach (var (id, text) in conn.Query<(long, string)>(
                     "SELECT id, timestamp FROM readings WHERE session_id = @sessionId AND timestamp NOT GLOB @UtcTextFormat",
                     new { sessionId, UtcTextFormat }, tx, buffered: false))
        {
            if (TryParseUtc(text) is not { } utc) Skip(id);
            else if (latest == null || utc > latest) latest = utc;
        }
        // 不能因为个别读数让整个会话无法恢复；读数本身保留不变，之后读取时仍会明确报出。
        if (skipped > 0)
            Trace.TraceWarning($"恢复会话 {sessionId}：{skipped} 条读数的时间无法识别，没有用来确定结束时间；第一条是第 {firstSkipped} 号读数");
        return latest;
    }

    private static async Task<DateTime?> StartedAtAsync(SqliteConnection conn, string sessionId, SqliteTransaction? tx = null) =>
        await conn.ExecuteScalarAsync<string?>("SELECT started_at FROM sessions WHERE id = @sessionId", new { sessionId }, tx)
            is { } started ? ParseUtc(started) : null;

    /// <summary>与批量任务轮流执行一条写入，遇到其他程序占用时最多等约 2 秒。整个过程在后台线程，不会因界面线程繁忙而占着轮次。</summary>
    private Task ExecuteInTurnAsync(string sql, object parameters) => Task.Run(async () =>
    {
        await _writeTurn.WaitAsync();
        try
        {
            using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
            await conn.ExecuteAsync(sql, parameters);
        }
        finally { _writeTurn.Release(); }
    });

    /// <inheritdoc />
    public Task SaveReadingsAsync(IEnumerable<MagnetometerReading> readings)
    {
        ArgumentNullException.ThrowIfNull(readings);
        var snapshot = readings.Select(r => r.DeepClone()).ToArray();
        if (snapshot.Length == 0) return Task.CompletedTask;
        var receipts = TakeReceipts(snapshot);
        var tasks = new List<Task>();
        Exception? limitError = null;
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var chunk in snapshot.Chunk(BatchSize))
            {
                var batch = new PendingBatch(chunk, _nextBatchSequence++, receipts);
                _pendingReadings += chunk.Length;
                _pendingBytes += batch.Bytes;
                // 磁盘写入慢、等写入轮次时，SQLite 可能一直不报忙。交接新批次时就检查，
                // 达到上限的整批和随后交来的已接纳尾批照样保留。重试只移动旧批次，不再计入。
                if (_writeError == null && _pendingBytes >= _busyLimits.PendingBytes)
                {
                    limitError = _databaseBusy && _busyError != null
                        ? _busyError
                        : new IOException($"待写读数已达到内存上限（{_busyLimits.PendingBytes:N0} 字节），请重试写入。");
                    _writeError = limitError;
                    _databaseBusy = false;
                    _drainStarted = null;
                }
                if (_writeError != null)
                {
                    _failedBatches.Add(batch);
                    batch.Completion.TrySetException(_writeError);
                }
                else if (!_writeChannel.Writer.TryWrite(batch))
                {
                    throw new InvalidOperationException("存储写入队列已关闭。");
                }
                else Interlocked.Increment(ref _queuedBatches);
                tasks.Add(batch.Completion.Task);
            }
        }
        if (limitError != null) _dataBus.PublishAcquisitionFault(limitError);
        PublishWriteStatus();
        return Task.WhenAll(tasks);
    }

    /// <inheritdoc />
    public async Task WaitForPendingWritesAsync(int timeoutMs = 5000)
    {
        if (timeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        var elapsed = Stopwatch.StartNew();
        long? saved = null;
        while (true)
        {
            Exception? busy;
            lock (_writeLock)
            {
                busy = _databaseBusy ? _busyError : null;
                // 占用解除后积压较多时逐批写完即可，只要还在写就不算超时。
                if (saved != _savedReadings) elapsed.Restart();
                saved = _savedReadings;
                if (_writeError != null)
                    throw new IOException(DatabaseErrorText.IsBusy(_writeError)
                        ? "读数尚未全部保存：" + DatabaseErrorText.Text(_writeError)
                        : "读数尚未全部保存，请修复存储问题后重试。", _writeError);
                if (_pendingReadings == 0) return;
                _drainStarted ??= Stopwatch.GetTimestamp();
            }
            if (elapsed.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException($"超过 {timeoutMs} ms 没有读数写入数据库；仍有 {WriteStatus.PendingReadings} 条待保存。", busy);
            await Task.Delay(15).ConfigureAwait(false);
        }
    }

    public async Task RetryPendingWritesAsync()
    {
        lock (_writeLock)
            if (_pendingReadings > 0) _drainStarted ??= Stopwatch.GetTimestamp();
        // 失败后新批次直接留在内存，等待消费者把先前队列转入保留列表。
        while (Volatile.Read(ref _queuedBatches) > 0 || !_writerIdle)
            await Task.Delay(15).ConfigureAwait(false);
        Task[] tasks;
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failedBatches.Count > 0) _drainStarted = Stopwatch.GetTimestamp();
            tasks = _failedBatches.OrderBy(old => old.Sequence).Select(old => new PendingBatch(old.Readings, old.Sequence, old.Receipts)).Select(batch =>
            {
                _writeChannel.Writer.TryWrite(batch);
                Interlocked.Increment(ref _queuedBatches);
                return batch.Completion.Task;
            }).ToArray();
            _failedBatches.Clear();
            _writeError = null;
        }
        PublishWriteStatus();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        await WaitForPendingWritesAsync().ConfigureAwait(false);
    }

    private void PublishWriteStatus()
    {
        var status = WriteStatus;
        if (WriteStatusChanged is not { } handlers) return;
        foreach (Action<StorageWriteStatus> handler in handlers.GetInvocationList())
        {
            try { handler(status); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError($"存储状态订阅者异常: {ex}"); }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SessionInfo>> GetSessionsAsync()
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        const string sql = """
            SELECT id, name, started_at, ended_at, sensor_type, sample_rate,
                   channel_count, channel_names, channel_units, device_info, connection_type,
                   notes, total_readings, legacy_data_table,
                   EXISTS(SELECT 1 FROM session_deletions d WHERE d.session_id = sessions.id) AS deletion_pending
            FROM sessions
            ORDER BY started_at DESC
            """;

        var rows = await conn.QueryAsync(sql);
        var sessions = new List<SessionInfo>();
        var clockJumps = (await conn.QueryAsync<(string SessionId, string OccurredAt, double ChangeSeconds)>(
                "SELECT session_id, occurred_at, change_seconds FROM session_clock_events ORDER BY session_id, seq"))
            .ToLookup(e => e.SessionId, e => new ClockJump(ParseUtc(e.OccurredAt), TimeSpan.FromSeconds(e.ChangeSeconds)));

        foreach (var row in rows)
        {
            SessionInfo session = MapRowToSession(row);
            // 不在这里统计条数：大库中每个未结束的会话都要扫描整段索引，开始采集前的列表刷新也会变慢。
            session.IsCollecting = session.EndedAt == null && DatabaseLocks.IsSessionHeld(_dbInit.DatabasePath, session.Id);
            session.IsDeleting = session.IsDeletionPending && DatabaseLocks.IsSessionHeld(_dbInit.DatabasePath, session.Id);
            // 停止接收之后、保存完成之前才调整的，不属于采集途中。
            session.ClockJumps = clockJumps[session.Id].Where(jump => session.EndedAtUtc is not { } end || jump.AtUtc <= end).ToArray();
            sessions.Add(session);
        }

        // 早期版本写入的开始时间可能带不同的时区偏移，文本顺序不等于先后。
        return sessions.OrderByDescending(s => s.StartedAtUtc).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MagnetometerReading>> GetReadingsAsync(
        string sessionId, DateTime? startTime = null, DateTime? endTime = null)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
        using var tx = conn.BeginTransaction(deferred: true); // 删除标记与数据取自同一快照

        var sensorTypeName = await conn.ExecuteScalarAsync<string?>(
            "SELECT sensor_type FROM sessions WHERE id = @Id", new { Id = sessionId }, tx);
        if (sensorTypeName == null) throw SessionGone();
        await ThrowIfDeletionPendingAsync(conn, tx, sessionId);
        var legacyTable = await conn.ExecuteScalarAsync<string?>(
            "SELECT legacy_data_table FROM sessions WHERE id = @Id", new { Id = sessionId }, tx);
        if (legacyTable != null)
            throw new NotSupportedException($"旧版原始数据保留在 {legacyTable}，需迁移后读取。");
        var channelNames = await GetChannelNamesAsync(conn, sessionId, tx);
        Enum.TryParse<SensorType>(sensorTypeName, out var sensorType);

        var sql = "SELECT id, session_id, timestamp, data FROM readings WHERE session_id = @SessionId";

        var parameters = new DynamicParameters();
        parameters.Add("SessionId", sessionId);

        if (startTime.HasValue || endTime.HasValue)
            sql += TimeRangeCondition(conn, parameters, startTime, endTime);

        sql += " ORDER BY timestamp, id"; // 沿索引读取；当前格式的文本顺序就是时间先后

        var rows = await conn.QueryAsync(sql, parameters, tx);
        var readings = new List<MagnetometerReading>();

        foreach (var row in rows)
        {
            readings.Add(MapRowToReading(row, channelNames, sensorType));
        }

        // 早期版本写入的文本可能带不同的时区偏移，与分页读取一样按 UTC 时刻和 ID 排列。
        readings.Sort((a, b) => a.TimestampUtc != b.TimestampUtc ? a.TimestampUtc.CompareTo(b.TimestampUtc) : a.Id.CompareTo(b.Id));
        return readings;
    }

    /// <inheritdoc />
    public async Task<ReadingPage> GetReadingsPageAsync(
        string sessionId, DateTime startTime, DateTime endTime, ReadingPageCursor? after, int limit,
        long maxReadings = long.MaxValue, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        DateTime startUtc = startTime.ToUniversalTime(), endUtc = endTime.ToUniversalTime();
        if (after != null && (after.SessionId != sessionId || after.StartUtc != startUtc || after.EndUtc != endUtc))
            throw new ArgumentException("续读位置属于另一个会话或时间区间，不能用于这次读取。", nameof(after));
        try { return await ReadPageAsync(sessionId, startUtc, endUtc, after, limit, maxReadings, ct); }
        catch (SqliteException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
    }

    private async Task<ReadingPage> ReadPageAsync(
        string sessionId, DateTime startUtc, DateTime endUtc, ReadingPageCursor? after, int limit, long maxReadings, CancellationToken ct)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
        using var tx = conn.BeginTransaction(deferred: true); // 删除标记与数据取自同一快照
        // 确认大会话的格式要扫描整段索引，一条语句就可能要一秒以上：取消时让 SQLite 立即停下。
        using var interrupt = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle!));
        ct.ThrowIfCancellationRequested();

        var sensorTypeName = await conn.ExecuteScalarAsync<string?>(
            "SELECT sensor_type FROM sessions WHERE id = @Id", new { Id = sessionId }, tx);
        if (sensorTypeName == null) throw SessionGone(); // 返回空页会被当成已读完
        await ThrowIfDeletionPendingAsync(conn, tx, sessionId);
        var legacyTable = await conn.ExecuteScalarAsync<string?>(
            "SELECT legacy_data_table FROM sessions WHERE id = @Id", new { Id = sessionId }, tx);
        if (legacyTable != null)
            throw new NotSupportedException($"旧版原始数据保留在 {legacyTable}，需迁移后读取。");
        var channelNames = await GetChannelNamesAsync(conn, sessionId, tx);
        Enum.TryParse<SensorType>(sensorTypeName, out var sensorType);

        // 首页确认会话里有没有当前格式以外的时间文本；没有时文本顺序就是 UTC 顺序。
        after ??= new ReadingPageCursor(sessionId, startUtc, endUtc)
        {
            OrderedIds = await HasOldFormatAsync(conn, tx, sessionId)
                ? OrderIdsByUtc(conn, tx, sessionId, startUtc, endUtc, maxReadings, ct) : null
        };
        ct.ThrowIfCancellationRequested();
        if (after.OrderedIds != null)
            return await ReadOrderedPageAsync(conn, tx, after, limit, channelNames, sensorType);

        // 键集分页：沿 (session_id, timestamp) 索引及隐含的 id 前进，每页只取 limit 行，不重复、不遗漏。
        var parameters = new DynamicParameters();
        parameters.Add("SessionId", sessionId);
        var sql = "SELECT id, session_id, timestamp, data FROM readings WHERE session_id = @SessionId"
            + TimeRangeCondition(conn, parameters, startUtc, endUtc);
        if (after.Position > 0)
        {
            sql += " AND (timestamp, id) > (@AfterTimestamp, @AfterId)";
            parameters.Add("AfterTimestamp", after.Timestamp);
            parameters.Add("AfterId", after.Id);
        }
        sql += " ORDER BY timestamp, id LIMIT @Limit";
        parameters.Add("Limit", limit);

        var readings = new List<MagnetometerReading>();
        string lastTimestamp = "";
        foreach (var row in await conn.QueryAsync(sql, parameters, tx))
        {
            readings.Add(MapRowToReading(row, channelNames, sensorType));
            lastTimestamp = (string)row.timestamp;
        }
        int position = after.Position + readings.Count;
        if (position > maxReadings) throw new ReadingLimitExceededException(maxReadings);
        return new ReadingPage(readings, readings.Select(r => r.TimestampUtc).ToArray(), readings.Count == limit
            ? after with { Timestamp = lastTimestamp, Id = readings[^1].Id, Position = position } : null);
    }

    /// <summary>
    /// 会话里有没有带偏移或无时区标记的时间文本，只有早期版本会写入。
    /// 有接收记录的会话由 v0.6.42 或以后的版本创建并写入：会话只由创建它的程序写入，时间一律写成当前格式，不必检查。
    /// 其他会话要扫描整段索引才能确认没有。
    /// </summary>
    private static async Task<bool> HasOldFormatAsync(SqliteConnection conn, SqliteTransaction tx, string sessionId) =>
        await conn.ExecuteScalarAsync<long>("SELECT EXISTS(SELECT 1 FROM session_receipts WHERE session_id = @sessionId)", new { sessionId }, tx) == 0
        && await conn.ExecuteScalarAsync<long>(
            "SELECT EXISTS(SELECT 1 FROM readings WHERE session_id = @sessionId AND timestamp NOT GLOB @UtcTextFormat)",
            new { sessionId, UtcTextFormat }, tx) != 0;

    /// <summary>
    /// 区间内全部读数的编号，按 UTC 时刻和编号排列。早期格式的文本无法沿索引按 UTC 前进，每页重排一次又会让用时随条数的平方增长，
    /// 因此只在首页排一次，由续读位置带着走。随时可以取消；超过条数上限时立即停止。
    /// </summary>
    private static long[] OrderIdsByUtc(SqliteConnection conn, SqliteTransaction tx, string sessionId,
        DateTime startUtc, DateTime endUtc, long maxReadings, CancellationToken ct)
    {
        var (startText, endText) = TextRange(startUtc, endUtc);
        var order = new UtcOrder();
        using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT id, timestamp FROM readings WHERE session_id = $session ORDER BY timestamp, id"; // 只读覆盖索引
        command.Parameters.AddWithValue("$session", sessionId);
        using (var reader = command.ExecuteReader())
        {
            for (int row = 0; reader.Read(); row++)
            {
                if (row % 1024 == 0) ct.ThrowIfCancellationRequested();
                var (id, text) = (reader.GetInt64(0), reader.GetString(1));
                if (TryParseUtc(text) is not { } utc)
                {
                    // 与 TimeRangeCondition 一致：格式与当前相同的按文本判断是否在区间内，其他的无法判断。
                    if (IsUtcTextFormat(text) && (string.CompareOrdinal(text, startText) < 0 || string.CompareOrdinal(text, endText) > 0)) continue;
                    throw UnreadableTimestamp(sessionId, id, text);
                }
                if (utc < startUtc || utc > endUtc) continue;
                order.Add(utc.Ticks, id);
                if (order.Count > maxReadings) throw new ReadingLimitExceededException(maxReadings);
            }
        }
        return order.TakeIds(ct);
    }

    private static async Task<ReadingPage> ReadOrderedPageAsync(SqliteConnection conn, SqliteTransaction tx,
        ReadingPageCursor after, int limit, string[] channelNames, SensorType sensorType)
    {
        var ids = after.OrderedIds!.Skip(after.Position).Take(limit).ToArray();
        // “+”让 SQLite 按主键逐条取，不改走会话索引。
        var rows = (await conn.QueryAsync(
            "SELECT id, session_id, timestamp, data FROM readings WHERE id IN (SELECT value FROM json_each(@ids)) AND +session_id = @SessionId",
            new { ids = JsonSerializer.Serialize(ids), after.SessionId }, tx)).ToDictionary(row => (long)row.id);
        if (rows.Count != ids.Length) throw new InvalidOperationException("读取期间会话中的部分读数已被删除，读到的数据不完整，不能使用。");
        var readings = new List<MagnetometerReading>(ids.Length);
        foreach (var id in ids) readings.Add(MapRowToReading(rows[id], channelNames, sensorType));
        int position = after.Position + ids.Length;
        return new ReadingPage(readings, readings.Select(r => r.TimestampUtc).ToArray(),
            position == after.OrderedIds!.Count ? null : after with { Position = position });
    }

    private static InvalidOperationException SessionGone() => new("该会话已不存在，可能已在另一个窗口中删除。");

    /// <inheritdoc />
    public Task<SessionDeletionInfo> GetSessionDeletionInfoAsync(string sessionId) => Task.Run(async () =>
    {
        using var hold = DatabaseLocks.TryHoldSession(_dbInit.DatabasePath, sessionId);
        // 只是查看：没有锁记录的会话不能因为这次检查而留下记录。
        if (hold is { ExistedBefore: false }) hold.DeleteFileOnRelease = true;
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
        var (exists, endedAt) = await ReadDeletableSessionAsync(conn, null, sessionId);
        if (!exists) throw new ArgumentException($"会话不存在: {sessionId}");
        var activity = hold == null ? SessionActivity.InUse
            : endedAt != null ? SessionActivity.Ended
            : hold.ExistedBefore ? SessionActivity.Interrupted
            : SessionActivity.Unverified;
        return new SessionDeletionInfo(activity, await CountReadingsAsync(conn, sessionId));
    });

    /// <inheritdoc />
    public Task<SessionDeletionInfo> RecoverSessionAsync(string sessionId) => Task.Run(async () =>
    {
        using var hold = HoldIdleSession(sessionId);
        // 会话锁已持有，不会再有新读数；大会话要扫描整段索引，在取得写入轮次之前完成。
        var last = LatestInstant(sessionId);
        await _writeTurn.WaitAsync();
        try
        {
            using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
            using var tx = conn.BeginTransaction();
            var (exists, endedAt) = await ReadDeletableSessionAsync(conn, tx, sessionId);
            if (!exists) throw new ArgumentException($"会话不存在: {sessionId}");
            var count = await CountReadingsAsync(conn, sessionId, tx);
            if (endedAt == null)
            {
                var startedAt = (await StartedAtAsync(conn, sessionId, tx))!.Value;
                // 真实结束时刻已不可知，取最后一条读数；设备时间可能超前，不晚于采集时记下的接收时间，与现在的电脑时间无关。
                var ended = last ?? startedAt;
                if (await LastReceiptAsync(conn, tx, sessionId) is { } received)
                {
                    if (ended > received) ended = received;
                }
                else
                {
                    // 旧版本创建的会话没有记接收时间，只能用现在限制。现在比会话开始还早，说明电脑时间在开始之后被往回调过，不能用。
                    var now = _dataBus.Clock.SystemUtcNow;
                    if (ended > now && now >= startedAt) ended = now;
                }
                if (ended < startedAt) ended = startedAt;
                await conn.ExecuteAsync(
                    "UPDATE sessions SET ended_at = @endedAt, total_readings = @count WHERE id = @sessionId",
                    new { sessionId, count, endedAt = ended.ToString("O") }, tx);
            }
            tx.Commit();
            hold.DeleteFileOnRelease = true;
            return new SessionDeletionInfo(SessionActivity.Ended, count);
        }
        finally { _writeTurn.Release(); }
    });

    /// <inheritdoc />
    public async Task DeleteSessionAsync(string sessionId, long? expectedReadings = null, IProgress<SessionDeletionProgress>? progress = null)
    {
        await Task.Run(async () =>
        {
            using (var check = SqliteConnections.Open(_dbInit.ConnectionString))
            {
                await ReadDeletableSessionAsync(check, null, sessionId); // 旧格式数据不论是否在采集都不能删除
            }
            // 会话锁从检查一直持有到全部删完；它只在创建会话时取得，此后不会再有实例开始采集这个会话。
            using var hold = HoldIdleSession(sessionId);
            if (!await MarkDeletionPendingAsync(sessionId, expectedReadings))
            {
                hold.DeleteFileOnRelease = true; // 会话已不存在
                return;
            }
            try { await DeleteMarkedSessionAsync(sessionId, progress); }
            catch (Exception ex)
            {
                throw new IOException($"会话没有删完，已标为“{DeletionPendingText}”，剩余数据不完整、不能使用。请再次删除，会从中断处继续。原因：{DatabaseErrorText.Describe(ex)}", ex);
            }
            hold.DeleteFileOnRelease = true;
        });

        lock (_channelNamesLock)
        {
            _channelNamesCache.Remove(sessionId);
        }
    }

    private const string DeletionPendingText = "删除未完成";

    /// <summary>
    /// 在一个小事务里核对会话并登记“正在删除”，之后的每一批都可以中断：会话不会再被当成完整数据。
    /// 会话名称同时加上说明，让不认识标记的旧版本软件也能看出来。会话不存在时返回 false。
    /// </summary>
    private async Task<bool> MarkDeletionPendingAsync(string sessionId, long? expectedReadings)
    {
        // 大会话计数较慢，不在写锁内进行；事务内再确认计数之后没有新增读数（自增 id 只增不减）。
        long counted, lastId;
        using (var conn = SqliteConnections.Open(_dbInit.ConnectionString))
        {
            lastId = await conn.ExecuteScalarAsync<long>("SELECT COALESCE(MAX(id), 0) FROM readings");
            counted = expectedReadings == null ? 0 : await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM readings WHERE session_id = @sessionId AND +id <= @lastId", new { sessionId, lastId });
        }
        var found = false;
        await WriteInTurnAsync(async (conn, tx) =>
        {
            var (exists, endedAt) = await ReadDeletableSessionAsync(conn, tx, sessionId);
            found = exists;
            if (!exists) return;
            if (endedAt == null)
                throw new InvalidOperationException("该会话没有正常结束，请先恢复并核对条数，再删除。");
            if (expectedReadings is { } expected)
            {
                // 旧版本程序不持有会话锁：确认期间条数变化说明仍有实例在写入。
                var actual = counted + await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM readings WHERE id > @lastId AND +session_id = @sessionId", new { sessionId, lastId }, tx);
                if (actual != expected)
                    throw new InvalidOperationException(
                        $"会话数据已从 {expected} 条变为 {actual} 条，可能正在被另一个程序窗口采集，未删除。请核对后重试。");
            }
            if (await conn.ExecuteAsync("INSERT OR IGNORE INTO session_deletions (session_id, started_at) VALUES (@sessionId, @now)",
                    new { sessionId, now = DateTime.UtcNow.ToString("O") }, tx) == 1)
                await conn.ExecuteAsync("UPDATE sessions SET name = name || @suffix WHERE id = @sessionId",
                    new { sessionId, suffix = $"（{DeletionPendingText}）" }, tx);
        });
        return found;
    }

    /// <summary>
    /// 分批删除，批次之间让出写锁。每批行数按上一批的实际占锁时间调整：实时保存单次最多等 1 到 2 秒（旧版本为 2 秒），每批控制在 1 秒以内；
    /// 占锁较短时加大，避免慢速磁盘上每次提交的固定开销拖长总时间。
    /// 数据删完后才删除会话行，删除标记随之级联清除。
    /// </summary>
    private async Task DeleteMarkedSessionAsync(string sessionId, IProgress<SessionDeletionProgress>? progress)
    {
        const int minBatch = 100, maxBatch = 20_000;
        var reportInterval = TimeSpan.FromMilliseconds(200);
        foreach (var table in new[] { "corrected_readings", "readings" })
        {
            var corrected = table == "corrected_readings";
            long done = 0, total = progress == null ? 0 : await CountRowsAsync(table, sessionId);
            if (total > 0) progress!.Report(new(corrected, 0, total));
            var sinceReport = System.Diagnostics.Stopwatch.StartNew();
            var batch = 1_000; // 两张表的行大小不同，各自从小批开始
            int deleted, limit;
            do
            {
                deleted = 0;
                limit = batch;
                var held = await WriteInTurnAsync(async (conn, tx) => deleted = await conn.ExecuteAsync(
                    $"DELETE FROM {table} WHERE id IN (SELECT id FROM {table} WHERE session_id = @sessionId LIMIT @limit)",
                    new { sessionId, limit }, tx));
                done += deleted;
                if (total > 0 && deleted > 0 && (done >= total || sinceReport.Elapsed >= reportInterval))
                {
                    progress!.Report(new(corrected, done, total));
                    sinceReport.Restart();
                }
                if (held.TotalMilliseconds < 250) batch = Math.Min(limit * 2, maxBatch);
                else if (held.TotalMilliseconds > 750) batch = Math.Max((int)(limit * 500 / held.TotalMilliseconds), minBatch);
            } while (deleted == limit);
        }
        await WriteInTurnAsync((conn, tx) => conn.ExecuteAsync("DELETE FROM sessions WHERE id = @sessionId", new { sessionId }, tx));
    }

    private async Task<long> CountRowsAsync(string table, string sessionId)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
        return await conn.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table} WHERE session_id = @sessionId", new { sessionId });
    }

    private async Task ThrowIfDeletionPendingAsync(SqliteConnection conn, SqliteTransaction tx, string sessionId)
    {
        if (await conn.ExecuteScalarAsync<long>("SELECT EXISTS(SELECT 1 FROM session_deletions WHERE session_id = @sessionId)", new { sessionId }, tx) != 0)
            throw new InvalidOperationException(DatabaseLocks.IsSessionHeld(_dbInit.DatabasePath, sessionId)
                ? "该会话正在删除，剩余数据不完整，不能使用。"
                : $"该会话{DeletionPendingText}，剩余数据不完整，不能使用。请在数据页再次删除。");
    }

    private DatabaseLocks.Hold HoldIdleSession(string sessionId)
    {
        var hold = DatabaseLocks.TryHoldSession(_dbInit.DatabasePath, sessionId)
            ?? throw new InvalidOperationException("该会话正在被采集或删除，或无法确认是否在采集，不能删除。请先在采集它的程序窗口中断开连接。");
        if (!hold.ExistedBefore) hold.DeleteFileOnRelease = true;
        return hold;
    }

    private static async Task<(bool Exists, string? EndedAt)> ReadDeletableSessionAsync(SqliteConnection conn, SqliteTransaction? tx, string sessionId)
    {
        var row = await conn.QueryFirstOrDefaultAsync(
            "SELECT ended_at, legacy_data_table FROM sessions WHERE id = @sessionId", new { sessionId }, tx);
        if (row == null) return (false, null);
        if (row.legacy_data_table != null)
            throw new NotSupportedException("旧版数据尚未迁移，不能删除保留的原始会话。");
        var endedAt = row.ended_at as string;
        return (true, string.IsNullOrEmpty(endedAt) ? null : endedAt);
    }

    private static Task<long> CountReadingsAsync(SqliteConnection conn, string sessionId, SqliteTransaction? tx = null) =>
        conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM readings WHERE session_id = @sessionId", new { sessionId }, tx);

    /// <inheritdoc />
    public Task UpdateSessionAsync(string sessionId, string name, string? notes) => _dbInit.WriteTurns.WriteShortAsync(async (conn, tx) =>
    {
        await ThrowIfDeletionPendingAsync(conn, tx, sessionId); // 名称里的“删除未完成”不能被盖掉

        const string sql = """
            UPDATE sessions SET name = @Name, notes = @Notes WHERE id = @Id
            """;

        var updated = await conn.ExecuteAsync(sql, new { Id = sessionId, Name = name, Notes = notes }, tx);
        return updated > 0 ? updated : throw new InvalidOperationException("会话已不存在，可能已在另一个窗口中删除。");
    });

    #region 校正数据存储

    /// <inheritdoc />
    public async Task<IReadOnlyList<CorrectedReading>> GetCorrectedReadingsAsync(
        string sessionId, string? correctionProfileId = null)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
        // 同一快照内先解析可见版本再读取，避免读取途中版本切换或会话被删除。
        using var tx = conn.BeginTransaction(deferred: true);

        var sensorTypeName = await conn.ExecuteScalarAsync<string?>(
            "SELECT sensor_type FROM sessions WHERE id = @Id", new { Id = sessionId }, tx);
        if (sensorTypeName == null) throw SessionGone();
        await ThrowIfDeletionPendingAsync(conn, tx, sessionId);
        var channelNames = await GetChannelNamesAsync(conn, sessionId, tx);
        Enum.TryParse<SensorType>(sensorTypeName, out var sensorType);
        var generations = (await GetVisibleGenerationsAsync(conn, tx, sessionId, correctionProfileId))
            .ToDictionary(g => g.StorageId, g => g.VersionId);
        if (generations.Count == 0) return [];

        const string sql = """
            SELECT id, original_reading_id, session_id, timestamp, correction_profile_id,
                   data, corrected_at
            FROM corrected_readings WHERE session_id = @SessionId AND correction_profile_id IN @StorageIds
            """;

        var rows = await conn.QueryAsync(sql, new { SessionId = sessionId, StorageIds = generations.Keys }, tx);
        var result = new List<(DateTime Utc, CorrectedReading Reading)>();
        foreach (var row in rows)
        {
            CorrectedReading reading = MapRowToCorrectedReading(row, generations[(string)row.correction_profile_id], channelNames, sensorType);
            result.Add((ParseUtc((string)row.timestamp), reading));
        }
        // 与原始读数的顺序相同：UTC 时刻，再按原始读数的 ID。
        return result.OrderBy(r => r.Utc).ThenBy(r => r.Reading.OriginalReadingId).Select(r => r.Reading).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetCorrectionVersionIdsAsync(string sessionId)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
        using var tx = conn.BeginTransaction(deferred: true);
        await ThrowIfDeletionPendingAsync(conn, tx, sessionId);
        return (await GetVisibleGenerationsAsync(conn, tx, sessionId))
            .Select(g => g.VersionId).Order(StringComparer.Ordinal).ToArray();
    }

    /// <inheritdoc />
    public async Task<bool> HasCorrectedReadingsAsync(string sessionId) =>
        (await GetCorrectionVersionIdsAsync(sessionId)).Count > 0;

    #endregion

    #region 后台写入队列

    private async Task ConsumeWriteQueueAsync()
    {
        var reader = _writeChannel.Reader;
        while (true)
        {
            _writerIdle = true;
            if (!await reader.WaitToReadAsync().ConfigureAwait(false)) break;
            _writerIdle = false;
            while (reader.TryRead(out var batch))
            {
                try
                {
                    await WriteBatchAsync(batch).ConfigureAwait(false);
                    // 事务执行中也可能有新批次触发停收。已提交的这一批仍必须确认成功，不能重试。
                    lock (_writeLock)
                    {
                        _pendingReadings -= batch.Readings.Length;
                        _savedReadings += batch.Readings.Length;
                        _pendingBytes -= batch.Bytes;
                        _databaseBusy = false;
                        if (_pendingReadings == 0)
                        {
                            _drainWaited = _drainStarted is { } drain ? Stopwatch.GetElapsedTime(drain) : TimeSpan.Zero;
                            _drainStarted = null;
                        }
                    }
                    batch.Completion.TrySetResult();
                    _dbInit.WriteTurns.NotifyWritten();
                }
                catch (Exception ex)
                {
                    bool firstFailure;
                    lock (_writeLock)
                    {
                        firstFailure = _writeError == null;
                        _writeError ??= ex;
                        _databaseBusy = false;
                        _drainStarted = null;
                        _failedBatches.Add(batch);
                    }
                    // Stop producers synchronously before scheduling any UI notification.
                    // Accepted batches remain available for the explicit retry operation.
                    if (firstFailure) _dataBus.PublishAcquisitionFault(ex);
                    batch.Completion.TrySetException(ex);
                    System.Diagnostics.Trace.TraceError($"保存失败，保留 {batch.Readings.Length} 条待重试: {ex}");
                }
                PublishWriteStatus();
                Interlocked.Decrement(ref _queuedBatches);
            }
        }
        _writerIdle = true;
    }

    // SQLite 瞬时错误码：忙 / 被锁。其他程序或长事务占用数据库时出现，释放后即可成功。
    private const int SqliteBusy = 5;    // SQLITE_BUSY
    private const int SqliteLocked = 6;  // SQLITE_LOCKED

    internal static bool IsBusy(SqliteException ex) => ex.SqliteErrorCode is SqliteBusy or SqliteLocked;

    /// <summary>
    /// 写一个批次。只有 busy/locked 才在原处等待并重试：后面的批次留在队列里，顺序不变；失败的事务已整体回滚，重做不会重复。
    /// 到达上限时抛出原来的错误，由消费者停止采集并保留数据。
    /// </summary>
    private async Task WriteBatchAsync(PendingBatch batch)
    {
        long? busySince = null;
        while (true)
        {
            ThrowIfWritePaused();
            try
            {
                await WriteBatchOnceAsync(batch);
                if (busySince is { } since)
                    Trace.TraceInformation($"数据库恢复可写，实时保存共等待 {Stopwatch.GetElapsedTime(since).TotalSeconds:F1} 秒");
                return;
            }
            catch (SqliteException ex) when (IsBusy(ex))
            {
                bool firstTime = busySince == null;
                busySince ??= Stopwatch.GetTimestamp();
                lock (_writeLock)
                {
                    if (_writeError != null || BusyLimitReached(busySince.Value)) throw;
                    if (firstTime) (_databaseBusy, _busyError) = (true, ex);
                }
                if (firstTime)
                {
                    PublishWriteStatus();
                    Trace.TraceWarning($"数据库被占用，实时保存正在等待: {ex.Message}");
                }
            }
            await Task.Delay(50); // 轮次已让出，排队的短写入可以先试
        }
    }

    /// <summary>
    /// 调用方持有 _writeLock。采集中按 <see cref="StorageBusyLimits"/> 等待。有人在等全部保存完成（停止采集、退出、点重试）时不再有新读数，
    /// 只再等 <see cref="DrainBusyTimeout"/>，用户不用等满采集中的上限。
    /// </summary>
    private bool BusyLimitReached(long busySince)
    {
        if (_drainStarted is { } drain) return Stopwatch.GetElapsedTime(Math.Max(drain, busySince)) >= DrainBusyTimeout;
        return Stopwatch.GetElapsedTime(busySince) >= _busyLimits.Wait || _pendingBytes >= _busyLimits.PendingBytes;
    }

    private void ThrowIfWritePaused()
    {
        lock (_writeLock)
            if (_writeError != null)
                throw new IOException("存储已暂停，待写批次保留到重试。", _writeError);
    }

    private static readonly TimeSpan DrainBusyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>实时保存占着轮次等其他程序的时间（秒），与短写入相同；到时让出轮次再试。</summary>
    private const int BusyAttemptSeconds = 1;

    private async Task WriteBatchOnceAsync(PendingBatch batch)
    {
        // 与批量任务轮流写入；等待轮次不占用数据库忙重试次数。
        await _writeTurn.WaitAsync();
        try
        {
            ThrowIfWritePaused(); // 等待轮次时可能已达到内存上限
            await WriteBatchInTurnAsync(batch);
        }
        finally { _writeTurn.Release(); }
    }

    private async Task WriteBatchInTurnAsync(PendingBatch batch)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        var sessionToNames = new Dictionary<string, string[]>();
        foreach (var r in batch.Readings)
        {
            if (string.IsNullOrWhiteSpace(r.SessionId))
                throw new ArgumentException("读数缺少采集会话 ID。");
            if (!sessionToNames.ContainsKey(r.SessionId))
            {
                sessionToNames[r.SessionId] = await GetChannelNamesAsync(conn, r.SessionId);
            }
        }

        conn.DefaultTimeout = BusyAttemptSeconds;
        using var tx = conn.BeginTransaction();

        const string sql = """
            INSERT INTO readings (session_id, timestamp, data)
            VALUES (@SessionId, @Timestamp, @Data)
            """;

        foreach (var r in batch.Readings)
        {
            if (r.ChannelValues.Length != sessionToNames[r.SessionId].Length)
                throw new ArgumentException("读数通道数与会话不一致，数据已保留待处理。");
            var param = MapReadingToParam(r, sessionToNames[r.SessionId]);
            await conn.ExecuteAsync(sql, param, tx);
        }

        // 读数打时间之前就已发现的调整，都和读数一起提交。
        var jumps = await WriteClockJumpsAsync(conn, tx, ActiveSessions().Where(s => sessionToNames.ContainsKey(s.Id)));
        await WriteReceiptsAsync(conn, tx, batch.Receipts);
        tx.Commit();
        MarkSaved(jumps);
    }

    #endregion

    #region 映射方法

    private async Task<string[]> GetChannelNamesAsync(SqliteConnection conn, string sessionId, SqliteTransaction? tx = null)
    {
        lock (_channelNamesLock)
        {
            if (_channelNamesCache.TryGetValue(sessionId, out var cached))
                return cached;
        }

        var json = await conn.ExecuteScalarAsync<string?>(
            "SELECT channel_names FROM sessions WHERE id = @Id",
            new { Id = sessionId }, tx);

        if (json == null)
            throw new ArgumentException($"会话不存在或缺少通道定义: {sessionId}");
        string[] names;
        if (!string.IsNullOrEmpty(json))
        {
            names = JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        else
        {
            names = [];
        }

        lock (_channelNamesLock)
        {
            _channelNamesCache[sessionId] = names;
        }
        return names;
    }

    private static string BuildDataJson(double[] values, double[]? original, string[] channelNames, bool isCalibrated, bool isOrthoCorrected)
    {
        if (values.Any(v => !double.IsFinite(v)) || original?.Any(v => !double.IsFinite(v)) == true)
            throw new ArgumentException("不能保存包含 NaN 或无穷大的读数。");

        var payload = new Dictionary<string, object?>
        {
            ["values"] = values,
            ["original"] = original,
            ["isCalibrated"] = isCalibrated ? 1 : 0,
            ["isOrthoCorrected"] = isOrthoCorrected ? 1 : 0,
        };

        return JsonSerializer.Serialize(payload);
    }

    private static (double[] values, double[]? original, bool isCalibrated, bool isOrthoCorrected) ParseDataJson(string json, string[] channelNames)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        double[] ReadValues(JsonElement element) => element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().Select(v => v.GetDouble()).ToArray()
            : ExtractOrdered(element.Deserialize<Dictionary<string, double>>(), channelNames);
        var values = ReadValues(root.GetProperty("values"));
        var original = root.TryGetProperty("original", out var raw) && raw.ValueKind != JsonValueKind.Null
            ? ReadValues(raw) : null;
        return (values, original,
            root.TryGetProperty("isCalibrated", out var cal) && cal.GetInt32() == 1,
            root.TryGetProperty("isOrthoCorrected", out var ortho) && ortho.GetInt32() == 1);
    }

    private static double[] ExtractOrdered(Dictionary<string, double>? dict, string[] channelNames)
    {
        if (dict == null || dict.Count == 0) return [];

        if (channelNames.Length > 0)
        {
            var result = new List<double>(channelNames.Length);
            foreach (var name in channelNames)
            {
                result.Add(dict.TryGetValue(name, out var v) ? v : double.NaN);
            }
            if (channelNames.Any(dict.ContainsKey))
            {
                result.AddRange(dict.Where(pair => !channelNames.Contains(pair.Key)).Select(pair => pair.Value));
                return result.ToArray();
            }
        }

        // Fallback: 按 CH0/CH1/... 或字典本身顺序
        return dict.Values.ToArray();
    }

    private static object MapReadingToParam(MagnetometerReading r, string[] channelNames)
    {
        return new
        {
            r.SessionId,
            Timestamp = r.Timestamp.ToUniversalTime().ToString("O"),
            Data = BuildDataJson(r.ChannelValues, r.OriginalChannelValues, channelNames, r.IsCalibrated, r.IsOrthogonalityCorrected),
        };
    }

    private static MagnetometerReading MapRowToReading(dynamic row, string[] channelNames, SensorType sensorType)
    {
        var dataJson = (string)row.data;
        var (values, original, isCal, isOrtho) = ParseDataJson(dataJson, channelNames);
        DateTime utc = TryParseUtc((string)row.timestamp) ?? throw UnreadableTimestamp((string)row.session_id, (long)row.id, (string)row.timestamp);

        return new MagnetometerReading
        {
            Id = (long)row.id,
            SessionId = (string)row.session_id,
            Timestamp = utc.ToLocalTime(),
            TimestampUtc = utc,
            ChannelValues = values,
            SensorType = sensorType,
            OriginalChannelValues = original,
            IsCalibrated = isCal,
            IsOrthogonalityCorrected = isOrtho,
        };
    }

    private static SessionInfo MapRowToSession(dynamic row)
    {
        string[] channelNames = [];
        if (row.channel_names is string namesJson && !string.IsNullOrEmpty(namesJson))
        {
            channelNames = JsonSerializer.Deserialize<string[]>(namesJson) ?? [];
        }

        int channelCount = (int)(long)row.channel_count;
        string[] savedUnits = row.channel_units is string unitsJson && !string.IsNullOrWhiteSpace(unitsJson)
            ? JsonSerializer.Deserialize<string[]>(unitsJson) ?? [] : [];
        // Missing historical units are unknown, not implicitly nT or dimensionless.
        string[] channelUnits = Enumerable.Range(0, channelCount)
            .Select(i => i < savedUnits.Length ? savedUnits[i] ?? "未知单位" : "未知单位").ToArray();
        _ = Enum.TryParse<SensorType>((string)row.sensor_type, out var sensorType);
        _ = Enum.TryParse<ConnectionType>((string?)row.connection_type ?? "", out var connectionType);

        return new SessionInfo
        {
            Id = (string)row.id,
            Name = (string)row.name,
            StartedAt = ParseUtcAsLocal((string)row.started_at),
            EndedAt = row.ended_at is string endedAt && !string.IsNullOrEmpty(endedAt)
                ? ParseUtcAsLocal(endedAt)
                : null,
            StartedAtUtc = ParseUtc((string)row.started_at),
            EndedAtUtc = row.ended_at is string endedUtc && !string.IsNullOrEmpty(endedUtc)
                ? ParseUtc(endedUtc)
                : null,
            SensorType = sensorType,
            SampleRate = (double)row.sample_rate,
            ChannelCount = (int)(long)row.channel_count,
            ChannelNames = channelNames,
            ChannelUnits = channelUnits,
            LegacyDataTable = row.legacy_data_table as string,
            DeviceInfo = row.device_info as string,
            ConnectionType = connectionType,
            Notes = row.notes as string,
            TotalReadings = (long)row.total_readings,
            IsDeletionPending = (long)row.deletion_pending != 0,
        };
    }

    private static object MapCorrectedReadingToParam(CorrectedReading reading, string storageId, string[] channelNames)
    {
        return new
        {
            reading.OriginalReadingId,
            reading.SessionId,
            Timestamp = reading.Timestamp.ToUniversalTime().ToString("O"),
            CorrectionProfileId = storageId,
            Data = BuildDataJson(reading.CorrectedValues, null, channelNames, false, reading.IsOrthogonalityCorrected),
            CorrectedAt = reading.CorrectedAt.ToUniversalTime().ToString("O"),
        };
    }

    private static CorrectedReading MapRowToCorrectedReading(dynamic row, string versionId, string[] channelNames, SensorType sensorType)
    {
        var dataJson = (string)row.data;
        var (values, _, _, isOrtho) = ParseDataJson(dataJson, channelNames);

        double? totalField = null;
        if ((sensorType == SensorType.TriaxialFluxgate && values.Length == 3) ||
            (sensorType == SensorType.DualTriaxialFluxgate && values.Length == 6))
        {
            totalField = Math.Sqrt(values[0] * values[0] + values[1] * values[1] + values[2] * values[2]);
        }

        return new CorrectedReading
        {
            Id = (long)row.id,
            OriginalReadingId = (long)row.original_reading_id,
            SessionId = (string)row.session_id,
            Timestamp = ParseUtcAsLocal((string)row.timestamp),
            CorrectionProfileId = versionId,
            CorrectedValues = values,
            CorrectedTotalField = totalField,
            IsOrthogonalityCorrected = isOrtho,
            CorrectedAt = ParseUtcAsLocal((string)row.corrected_at)
        };
    }

    /// <summary>
    /// 将 DB 里存储的 UTC ISO-8601 时间字符串解析为本地时间（Kind=Local）。
    /// DB 仍统一保持 UTC 存储；仅显示/读取时转本地，避免时区歧义。
    /// </summary>
    private static DateTime ParseUtcAsLocal(string iso) => ParseUtc(iso).ToLocalTime();

    /// <summary>
    /// 精确到存储精度（1 tick）的闭区间条件。当前格式为固定宽度的 UTC 文本，直接按文本比较即为时间先后；
    /// 早期版本写入的带偏移或无时区标记的时间戳换算成 UTC 再比较。julianday 只到毫秒，不能用于边界。
    /// </summary>
    private static string TimeRangeCondition(SqliteConnection conn, DynamicParameters parameters, DateTime? startTime, DateTime? endTime)
    {
        var start = startTime?.ToUniversalTime() ?? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        var end = endTime?.ToUniversalTime() ?? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var (startText, endText) = TextRange(start, end);
        parameters.Add("StartTime", startText);
        parameters.Add("EndTime", endText);
        parameters.Add("StartTicks", start.Ticks);
        parameters.Add("EndTicks", end.Ticks);
        // 作为参数传入：写在 SQL 里时 Dapper 会把 ?T? 当成位置参数。
        parameters.Add("UtcFormat", UtcTextFormat);
        conn.CreateFunction("utc_ticks", (string? text) => TryParseUtc(text)?.Ticks, isDeterministic: true);
        return " AND CASE WHEN timestamp GLOB @UtcFormat THEN timestamp BETWEEN @StartTime AND @EndTime"
            // 无法识别的算在区间内：读到这一条时明确失败，不能静默略过。
            + " ELSE COALESCE(utc_ticks(timestamp), @StartTicks) BETWEEN @StartTicks AND @EndTicks END";
    }

    /// <summary>当前格式文本的区间边界。不限的一端连日期无效的文本（如 0000 年）也包括在内，读到时明确失败。</summary>
    private static (string Start, string End) TextRange(DateTime startUtc, DateTime endUtc) =>
        (startUtc.Ticks == DateTime.MinValue.Ticks ? "" : startUtc.ToString("O"), endUtc.Ticks == DateTime.MaxValue.Ticks ? "\uFFFF" : endUtc.ToString("O"));

    /// <summary>与 <see cref="UtcTextFormat"/> 相同的判断。</summary>
    private static bool IsUtcTextFormat(string text) => text is [_, _, _, _, '-', _, _, '-', _, _, 'T', _, _, ':', _, _, ':', _, _, '.', _, _, _, _, _, _, _, 'Z'];

    private static FormatException UnreadableTimestamp(string sessionId, long readingId, string text) =>
        new($"会话 {sessionId} 的第 {readingId} 号读数的时间“{text}”无法识别，不能确定先后，没有读取。");

    /// <summary>当前写入的时间格式（GLOB）：固定宽度的 UTC 文本，文本顺序就是时间先后。</summary>
    private const string UtcTextFormat = "????-??-??T??:??:??.???????Z";

    private static DateTime? TryParseUtc(string? iso)
    {
        try { return iso == null ? null : ParseUtc(iso); }
        catch (FormatException) { return null; }
    }

    /// <summary>存储的时间戳按 UTC 解析（无时区标记时视为 UTC），不经过本地时间。</summary>
    private static DateTime ParseUtc(string iso)
    {
        var dt = DateTime.Parse(iso, null, DateTimeStyles.RoundtripKind);
        return dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime();
    }

    #endregion

    #region IDisposable

    public void Dispose()
    {
        if (_disposed) return;
        // 未保存数据仍可在修复后重试，不因关闭失败而释放保留队列。
        WaitForPendingWritesAsync(30000).GetAwaiter().GetResult();
        lock (_writeLock)
        {
            _disposed = true;
            _writeChannel.Writer.Complete();
        }
        _consumerTask.GetAwaiter().GetResult();
        StopSavingClockJumps();
        // 未结束的会话保留锁文件，下次可识别为“未正常结束”。
        lock (_activeSessions)
        {
            foreach (var active in _activeSessions.Values) active.Dispose();
            _activeSessions.Clear();
        }
    }

    #endregion
}
