using System.Diagnostics;
using Dapper;
using MagnetometerSystem.Core.Services;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 采集途中电脑时钟被调整的记录。发现时立即写一次；还没写入的，随读数和会话结束在同一个事务里提交，
/// 所以调整之后的读数已经存盘时，记录也在。写不进去时只记日志，不影响读数保存，也不中断采集。
/// </summary>
public partial class SqliteStorageService
{
    private sealed class ActiveSession(string id, DatabaseLocks.Hold hold, ClockSession clock) : IDisposable
    {
        public string Id { get; } = id;
        public DatabaseLocks.Hold Hold { get; } = hold;
        public ClockSession Clock { get; } = clock;
        /// <summary>会话行已写入，可以写引用它的记录。</summary>
        public volatile bool IsCreated;
        /// <summary>前多少次调整已经写入；只在写入轮次内读写。</summary>
        public int SavedJumps;
        /// <summary>上次写入失败时共有多少次调整，同样的失败不重复记日志；只在写入轮次内读写。</summary>
        public int FailedJumps;

        public void Dispose()
        {
            Clock.Dispose(); // 之后的新会话从当时的系统时间开始
            Hold.Dispose();
        }
    }

    private Task _clockJumpSave = Task.CompletedTask;

    /// <summary>可能在接收线程上：写入放到后台。</summary>
    private void OnClockJumped(ClockJump jump)
    {
        Trace.TraceWarning($"采集途中电脑时间调整了 {jump.Change.TotalSeconds:0.###} 秒，读数时间保持连续");
        SaveClockJumps();
    }

    private void SaveClockJumps()
    {
        lock (_activeSessions) _clockJumpSave = Task.WhenAll(_clockJumpSave, Task.Run(SaveClockJumpsAsync));
    }

    private async Task SaveClockJumpsAsync()
    {
        try
        {
            await _writeTurn.WaitAsync();
            try
            {
                using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
                conn.DefaultTimeout = BusyAttemptSeconds;
                using var tx = conn.BeginTransaction();
                var written = await WriteClockJumpsAsync(conn, tx, ActiveSessions());
                tx.Commit();
                MarkSaved(written);
            }
            finally { _writeTurn.Release(); }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"时钟调整记录没有立即写入，随下一批读数再写: {ex.Message}");
        }
    }

    private ActiveSession[] ActiveSessions()
    {
        lock (_activeSessions) return _activeSessions.Values.Where(s => s.IsCreated).ToArray();
    }

    /// <summary>在调用方的事务里写入还没写入的调整；失败时只撤销这一部分，事务里的其他内容照常提交。</summary>
    private static async Task<(ActiveSession Session, int Count)[]> WriteClockJumpsAsync(
        SqliteConnection conn, SqliteTransaction tx, IEnumerable<ActiveSession> sessions)
    {
        var pending = sessions.Select(s => (Session: s, s.Clock.Jumps)).Where(p => p.Jumps.Count > p.Session.SavedJumps).ToArray();
        if (pending.Length == 0) return [];
        tx.Save("clock_jumps");
        try
        {
            foreach (var (session, jumps) in pending)
                for (int seq = session.SavedJumps; seq < jumps.Count; seq++)
                    await conn.ExecuteAsync("""
                        INSERT INTO session_clock_events (session_id, seq, occurred_at, change_seconds) VALUES (@Id, @seq, @at, @change)
                        ON CONFLICT (session_id, seq) DO NOTHING
                        """, new { session.Id, seq, at = jumps[seq].AtUtc.ToString("O"), change = jumps[seq].Change.TotalSeconds }, tx);
            return pending.Select(p => (p.Session, p.Jumps.Count)).ToArray();
        }
        catch (Exception ex)
        {
            tx.Rollback("clock_jumps"); // 整个事务已失效时这里会抛出，按读数保存失败处理
            foreach (var (session, jumps) in pending)
            {
                if (session.FailedJumps == jumps.Count) continue;
                session.FailedJumps = jumps.Count;
                Trace.TraceWarning($"会话 {session.Id} 的时钟调整记录没有写入，随下一批读数再写；读数保存不受影响: {ex.Message}");
            }
            return [];
        }
    }

    /// <summary>提交之后调用，仍在写入轮次内。</summary>
    private static void MarkSaved((ActiveSession Session, int Count)[] written)
    {
        foreach (var (session, count) in written) session.SavedJumps = count;
    }

    /// <summary>释放时：不再接收新的调整，等已经安排的写入完成。</summary>
    private void StopSavingClockJumps()
    {
        _dataBus.Clock.Jumped -= OnClockJumped;
        Task saving;
        lock (_activeSessions) saving = _clockJumpSave;
        saving.Wait(TimeSpan.FromSeconds(3));
    }
}
