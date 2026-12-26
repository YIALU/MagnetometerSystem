using System.Diagnostics;
using Dapper;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 采集途中电脑时钟被调整的记录。发现时立即写入，异常退出后恢复会话时也能用到；
/// 与读数保存分开写，失败只记日志并留待补写，不影响读数保存，也不中断采集。
/// </summary>
public partial class SqliteStorageService
{
    private sealed class ActiveSession(DatabaseLocks.Hold hold, ClockSession clock)
    {
        public DatabaseLocks.Hold Hold { get; } = hold;
        public ClockSession Clock { get; } = clock;
        /// <summary>会话行已写入，可以写引用它的记录。</summary>
        public bool IsCreated { get; set; }
        /// <summary>还没有写入的跳变，按先后排列。</summary>
        public List<ClockJump> UnsavedJumps { get; } = [];
    }

    private static readonly TimeSpan ClockJumpRetryInterval = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _clockJumpSave = new(1, 1);
    private long _lastClockJumpSave;

    /// <summary>可能在接收线程上：只登记，写入放到后台。</summary>
    private void OnClockJumped(ClockJump jump)
    {
        lock (_activeSessions)
        {
            if (_activeSessions.Count == 0) return;
            foreach (var session in _activeSessions.Values) session.UnsavedJumps.Add(jump);
        }
        Trace.TraceWarning($"采集途中电脑时间调整了 {jump.Change.TotalSeconds:0.###} 秒，读数时间保持连续");
        _ = SaveClockJumpsAsync();
    }

    private bool HasUnsavedClockJumps()
    {
        lock (_activeSessions) return _activeSessions.Values.Any(s => s.IsCreated && s.UnsavedJumps.Count > 0);
    }

    /// <summary>读数刚写入成功时，补写之前没写成的记录；隔一段时间才试一次。</summary>
    private bool ShouldRetryClockJumps() =>
        HasUnsavedClockJumps() && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastClockJumpSave)) >= ClockJumpRetryInterval;

    /// <summary>写入所有还没写入的跳变，不抛出异常。</summary>
    private Task SaveClockJumpsAsync()
    {
        Volatile.Write(ref _lastClockJumpSave, Stopwatch.GetTimestamp());
        return Task.Run(async () =>
        {
            await _clockJumpSave.WaitAsync();
            try
            {
                (ActiveSession Session, string Id, ClockJump[] Jumps)[] pending;
                lock (_activeSessions)
                    pending = _activeSessions.Where(s => s.Value.IsCreated && s.Value.UnsavedJumps.Count > 0)
                        .Select(s => (s.Value, s.Key, s.Value.UnsavedJumps.ToArray())).ToArray();
                if (pending.Length == 0) return;

                await _writeTurn.WaitAsync();
                try
                {
                    using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
                    conn.DefaultTimeout = BusyAttemptSeconds;
                    using var tx = conn.BeginTransaction();
                    foreach (var (_, id, jumps) in pending)
                        foreach (var jump in jumps)
                            await conn.ExecuteAsync(
                                "INSERT INTO session_clock_events (session_id, occurred_at, change_seconds) VALUES (@id, @at, @change)",
                                new { id, at = jump.AtUtc.ToString("O"), change = jump.Change.TotalSeconds }, tx);
                    tx.Commit();
                }
                finally { _writeTurn.Release(); }

                lock (_activeSessions)
                    foreach (var (session, _, jumps) in pending) session.UnsavedJumps.RemoveRange(0, jumps.Length);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"时钟调整记录没有写入，稍后重试；读数保存不受影响: {ex.Message}");
            }
            finally { _clockJumpSave.Release(); }
        });
    }

    /// <summary>释放时：不再接收新的跳变，等正在写入的一次完成。</summary>
    private void StopSavingClockJumps()
    {
        _dataBus.Clock.Jumped -= OnClockJumped;
        if (_clockJumpSave.Wait(TimeSpan.FromSeconds(3))) _clockJumpSave.Release();
    }
}
