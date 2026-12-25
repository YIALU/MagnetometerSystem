using System.Diagnostics;
using Dapper;
using Microsoft.Data.Sqlite;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 改正结果的分批保存。每次保存写成独立的一“代”，全部写完后用一个小事务切换为可见版本，再分批清掉上一代。
/// correction_generations 只登记特殊状态：building（正在写，不可见）、retired（已被取代，待清理）、
/// ready（可见，但 corrected_readings 中的标识与版本标识不同）。没有登记的行就是可见版本，旧库数据无需改写。
/// </summary>
public partial class SqliteStorageService
{
    private const int CorrectionBatchSize = 500;

    /// <summary>批量任务遇到其他进程占用写锁时的最长等待；期间实时保存照常排队。</summary>
    private static readonly TimeSpan CorrectionBusyTimeout = TimeSpan.FromSeconds(60);

    /// <summary>本进程的写入轮次。等待按先后顺序放行，实时保存最多等批量任务的一个小批次。</summary>
    private readonly SemaphoreSlim _writeTurn = new(1, 1);
    private readonly SemaphoreSlim _correctionGate = new(1, 1);

    private sealed record CorrectionGeneration(string SessionId, string VersionId, string StorageId);

    /// <inheritdoc />
    public async Task SaveCorrectedReadingsAsync(IEnumerable<CorrectedReading> readings)
    {
        ArgumentNullException.ThrowIfNull(readings);
        var snapshot = readings.Select(r => new CorrectedReading
        {
            Id = r.Id, OriginalReadingId = r.OriginalReadingId, SessionId = r.SessionId,
            Timestamp = r.Timestamp, CorrectionProfileId = r.CorrectionProfileId,
            CorrectedValues = (double[])r.CorrectedValues.Clone(),
            CorrectedTotalField = r.CorrectedTotalField,
            IsOrthogonalityCorrected = r.IsOrthogonalityCorrected, CorrectedAt = r.CorrectedAt
        }).ToList();
        if (snapshot.Count == 0) return;

        // Microsoft.Data.Sqlite 的异步方法实际同步执行，必须离开调用线程（界面命令直接调用本方法）。
        await Task.Run(() => WithCorrectionLockAsync(async () =>
        {
            await DiscardHiddenGenerationsAsync().ConfigureAwait(false); // 上次中断留下的半成品
            var generations = new List<CorrectionGeneration>();
            try
            {
                foreach (var group in snapshot.GroupBy(r => (r.SessionId, r.CorrectionProfileId)))
                {
                    var rows = new Dictionary<long, CorrectedReading>();
                    foreach (var reading in group) rows[reading.OriginalReadingId] = reading;
                    generations.Add(await WriteGenerationAsync(group.Key.SessionId, group.Key.CorrectionProfileId, rows).ConfigureAwait(false));
                }
                await PublishGenerationsAsync(generations).ConfigureAwait(false);
            }
            catch
            {
                await TryDiscardHiddenGenerationsAsync().ConfigureAwait(false);
                throw;
            }
            await TryDiscardHiddenGenerationsAsync().ConfigureAwait(false); // 被取代的上一代
        })).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DeleteCorrectedReadingsAsync(string sessionId, string? correctionProfileId = null) =>
        Task.Run(() => WithCorrectionLockAsync(async () =>
        {
            await WriteInTurnAsync(async (conn, tx) =>
            {
                foreach (var (storageId, versionId) in await GetVisibleGenerationsAsync(conn, tx, sessionId, correctionProfileId))
                    await RetireAsync(conn, tx, sessionId, versionId, storageId);
            }).ConfigureAwait(false);
            await DiscardHiddenGenerationsAsync().ConfigureAwait(false);
        }));

    private async Task WithCorrectionLockAsync(Func<Task> action)
    {
        await _correctionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var hold = DatabaseLocks.TryHoldCorrection(_dbInit.DatabasePath)
                ?? throw new InvalidOperationException("另一个程序窗口正在保存改正结果，请等它完成后再试。");
            await action().ConfigureAwait(false);
        }
        finally { _correctionGate.Release(); }
    }

    private async Task<CorrectionGeneration> WriteGenerationAsync(
        string sessionId, string versionId, Dictionary<long, CorrectedReading> rows)
    {
        string[] channelNames = [];
        string? current = null;
        var generation = new CorrectionGeneration(sessionId, versionId, versionId);
        await WriteInTurnAsync(async (conn, tx) =>
        {
            channelNames = await GetChannelNamesAsync(conn, sessionId, tx);
            current = await ResolveStorageIdAsync(conn, tx, sessionId, versionId);
            // 首次生成直接用版本标识，旧版本软件也能读取；标识已有数据时另起一代，旧数据保持完整可用。
            var occupied = await conn.ExecuteScalarAsync<long>(
                "SELECT EXISTS(SELECT 1 FROM corrected_readings WHERE session_id=@sessionId AND correction_profile_id=@versionId)",
                new { sessionId, versionId }, tx) != 0;
            generation = new(sessionId, versionId, occupied ? $"{versionId}|gen-{Guid.NewGuid():N}" : versionId);
            await SetGenerationStateAsync(conn, tx, generation, "building");
        }).ConfigureAwait(false);

        foreach (var chunk in rows.Values.Chunk(CorrectionBatchSize))
            await WriteInTurnAsync((conn, tx) => InsertCorrectedAsync(conn, tx, chunk, generation.StorageId, channelNames)).ConfigureAwait(false);

        // 只保存了部分读数时，同一版本的其余结果沿用上一代。
        long[] carried = [];
        if (current != null)
        {
            using var conn = new SqliteConnection(_dbInit.ConnectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            carried = (await conn.QueryAsync<long>(
                "SELECT DISTINCT original_reading_id FROM corrected_readings WHERE session_id=@sessionId AND correction_profile_id=@current",
                new { sessionId, current }).ConfigureAwait(false)).Where(id => !rows.ContainsKey(id)).ToArray();
        }
        foreach (var chunk in carried.Chunk(CorrectionBatchSize))
            await WriteInTurnAsync((conn, tx) => conn.ExecuteAsync("""
                INSERT INTO corrected_readings (original_reading_id, session_id, timestamp, correction_profile_id, data, corrected_at)
                SELECT original_reading_id, session_id, timestamp, @StorageId, data, corrected_at FROM corrected_readings
                WHERE session_id=@SessionId AND correction_profile_id=@current AND original_reading_id IN @chunk
                """, new { generation.StorageId, generation.SessionId, current, chunk }, tx)).ConfigureAwait(false);
        return generation;
    }

    private static async Task InsertCorrectedAsync(SqliteConnection conn, SqliteTransaction tx,
        CorrectedReading[] chunk, string storageId, string[] channelNames)
    {
        const string sql = """
            INSERT INTO corrected_readings
                (original_reading_id, session_id, timestamp, correction_profile_id,
                 data, corrected_at)
            VALUES
                (@OriginalReadingId, @SessionId, @Timestamp, @CorrectionProfileId,
                 @Data, @CorrectedAt)
            """;
        foreach (var reading in chunk)
        {
            var original = await conn.ExecuteScalarAsync<string?>(
                "SELECT data FROM readings WHERE id = @Id AND session_id = @SessionId",
                new { Id = reading.OriginalReadingId, reading.SessionId }, tx);
            if (original == null)
                throw new ArgumentException("改正结果必须引用同一会话中已保存的原始读数。");
            var originalValues = ParseDataJson(original, channelNames).values;
            if (reading.CorrectedValues.Length != originalValues.Length)
                throw new ArgumentException("改正结果必须保留原始数据的全部通道。");
            await conn.ExecuteAsync(sql, MapCorrectedReadingToParam(reading, storageId, channelNames), tx);
        }
    }

    /// <summary>一个小事务内完成新旧切换：读取方要么看到完整的上一代，要么看到完整的新一代。</summary>
    private Task PublishGenerationsAsync(IReadOnlyList<CorrectionGeneration> generations) => WriteInTurnAsync(async (conn, tx) =>
    {
        foreach (var generation in generations)
        {
            var (sessionId, versionId, storageId) = generation;
            if (await ResolveStorageIdAsync(conn, tx, sessionId, versionId) is { } previous && previous != storageId)
                await RetireAsync(conn, tx, sessionId, versionId, previous);
            var published = await conn.ExecuteAsync(storageId == versionId
                    ? "DELETE FROM correction_generations WHERE session_id=@sessionId AND storage_id=@storageId AND state='building'"
                    : "UPDATE correction_generations SET state='ready' WHERE session_id=@sessionId AND storage_id=@storageId AND state='building'",
                new { sessionId, storageId }, tx);
            if (published != 1)
                throw new InvalidOperationException("会话已被删除，改正结果未保存。");
        }
    });

    private static Task RetireAsync(SqliteConnection conn, SqliteTransaction tx, string sessionId, string versionId, string storageId) =>
        SetGenerationStateAsync(conn, tx, new(sessionId, versionId, storageId), "retired");

    private static Task SetGenerationStateAsync(SqliteConnection conn, SqliteTransaction tx, CorrectionGeneration generation, string state) =>
        conn.ExecuteAsync("""
            INSERT INTO correction_generations (session_id, storage_id, version_id, state)
            VALUES (@SessionId, @StorageId, @VersionId, @state)
            ON CONFLICT(session_id, storage_id) DO UPDATE SET state=excluded.state
            """, new { generation.SessionId, generation.StorageId, generation.VersionId, state }, tx);

    /// <summary>版本当前可见的那一代在 corrected_readings 中使用的标识；没有可见结果时为 null。</summary>
    private static async Task<string?> ResolveStorageIdAsync(SqliteConnection conn, SqliteTransaction tx, string sessionId, string versionId)
    {
        var ready = await conn.QueryFirstOrDefaultAsync<string?>(
            "SELECT storage_id FROM correction_generations WHERE session_id=@sessionId AND version_id=@versionId AND state='ready'",
            new { sessionId, versionId }, tx);
        if (ready != null) return ready;
        var visible = await conn.ExecuteScalarAsync<long>("""
            SELECT EXISTS(SELECT 1 FROM corrected_readings WHERE session_id=@sessionId AND correction_profile_id=@versionId)
               AND NOT EXISTS(SELECT 1 FROM correction_generations WHERE session_id=@sessionId AND storage_id=@versionId)
            """, new { sessionId, versionId }, tx) != 0;
        return visible ? versionId : null;
    }

    private static async Task<IReadOnlyList<(string StorageId, string VersionId)>> GetVisibleGenerationsAsync(
        SqliteConnection conn, SqliteTransaction tx, string sessionId, string? versionId = null)
    {
        if (versionId != null)
            return await ResolveStorageIdAsync(conn, tx, sessionId, versionId) is { } storageId ? [(storageId, versionId)] : [];
        var stored = await conn.QueryAsync<string>(
            "SELECT DISTINCT correction_profile_id FROM corrected_readings WHERE session_id=@sessionId", new { sessionId }, tx);
        var registered = (await conn.QueryAsync<(string StorageId, string VersionId, string State)>(
            "SELECT storage_id, version_id, state FROM correction_generations WHERE session_id=@sessionId", new { sessionId }, tx))
            .ToDictionary(g => g.StorageId);
        var superseded = registered.Values.Where(g => g.State == "ready").Select(g => g.VersionId).ToHashSet();
        return stored
            .Where(id => registered.TryGetValue(id, out var g) ? g.State == "ready" : !superseded.Contains(id))
            .Select(id => (id, registered.TryGetValue(id, out var g) ? g.VersionId : id))
            .ToArray();
    }

    private async Task TryDiscardHiddenGenerationsAsync()
    {
        try { await DiscardHiddenGenerationsAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            // 这些行已不可见，不影响任何版本；下次保存改正结果时再清理。
            Trace.TraceWarning($"清理未完成或已被取代的改正结果失败，下次保存时重试: {ex.Message}");
        }
    }

    private async Task DiscardHiddenGenerationsAsync()
    {
        (string SessionId, string StorageId)[] hidden;
        using (var conn = new SqliteConnection(_dbInit.ConnectionString))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            hidden = (await conn.QueryAsync<(string, string)>(
                "SELECT session_id, storage_id FROM correction_generations WHERE state <> 'ready'").ConfigureAwait(false)).ToArray();
        }
        foreach (var (sessionId, storageId) in hidden)
        {
            int deleted;
            do
            {
                deleted = 0;
                await WriteInTurnAsync(async (conn, tx) =>
                {
                    deleted = await conn.ExecuteAsync("""
                        DELETE FROM corrected_readings WHERE id IN (
                            SELECT id FROM corrected_readings
                            WHERE session_id=@sessionId AND correction_profile_id=@storageId LIMIT @CorrectionBatchSize)
                        """, new { sessionId, storageId, CorrectionBatchSize }, tx);
                    if (deleted < CorrectionBatchSize)
                        await conn.ExecuteAsync(
                            "DELETE FROM correction_generations WHERE session_id=@sessionId AND storage_id=@storageId",
                            new { sessionId, storageId }, tx);
                }).ConfigureAwait(false);
            } while (deleted == CorrectionBatchSize);
        }
    }

    /// <summary>
    /// 在一个短事务里执行批量任务的一小批，然后让出与本批耗时相当的时间：本进程的实时保存靠写入轮次插队，
    /// 其他实例的实时保存只能轮询数据库写锁，需要真实的空档。失败时整批回滚，重试不会重复。
    /// 返回本批占用数据库写锁的时间。
    /// </summary>
    private async Task<TimeSpan> WriteInTurnAsync(Func<SqliteConnection, SqliteTransaction, Task> write)
    {
        var total = Stopwatch.StartNew();
        while (true)
        {
            await _writeTurn.WaitAsync().ConfigureAwait(false);
            var batch = Stopwatch.StartNew();
            TimeSpan? held = null;
            try
            {
                using var conn = new SqliteConnection(_dbInit.ConnectionString);
                await conn.OpenAsync().ConfigureAwait(false);
                using var tx = conn.BeginTransaction();
                var locked = Stopwatch.StartNew();
                await write(conn, tx).ConfigureAwait(false);
                tx.Commit();
                held = locked.Elapsed;
            }
            catch (SqliteException ex)
                when (ex.SqliteErrorCode is SqliteBusy or SqliteLocked && total.Elapsed < CorrectionBusyTimeout)
            {
                Trace.TraceWarning($"批量任务等待数据库写锁: {ex.Message}");
            }
            finally { _writeTurn.Release(); }
            await Task.Delay((int)Math.Clamp(batch.ElapsedMilliseconds, 5, 1000)).ConfigureAwait(false);
            if (held is { } elapsed) return elapsed;
        }
    }
}
