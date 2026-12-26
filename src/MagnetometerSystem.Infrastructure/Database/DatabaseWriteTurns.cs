using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 本进程写同一个数据库的轮次。SQLite 不给等待写锁的连接排队，Microsoft.Data.Sqlite 只是每 150 ms 再试一次：
/// 实时保存和批量任务不断写入时，不参加轮次的写入可能一直碰不上空档，等满时限后报 database is locked。
/// </summary>
internal sealed class DatabaseWriteTurns(Func<string> connectionString)
{
    /// <summary>短写入遇到其他程序占用写锁时的总时限；到时后不再重试。</summary>
    private static readonly TimeSpan BusyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>短写入占着轮次等其他程序的时间（秒）。到时让出轮次再试，不让实时保存跟着等。</summary>
    private const int AttemptTimeoutSeconds = 1;

    /// <summary>写入轮次。等待按先后顺序放行，实时保存最多等前面的一个批量小批次和一次短写入。</summary>
    public SemaphoreSlim Turn { get; } = new(1, 1);

    /// <summary>短写入逐个进行：保持调用顺序，连续修改时最后一次最后写入；同时最多一个去排轮次。</summary>
    private readonly SemaphoreSlim _shortWrites = new(1, 1);

    /// <summary>
    /// 在一个短事务里写设置、名称等少量内容。立即返回调用线程，在后台等待和写入（这个库的异步方法实际同步执行）。
    /// 只有 busy/locked 才重试；失败的事务已整体回滚，重做不会重复。
    /// </summary>
    public async Task<T> WriteShortAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> write)
    {
        var elapsed = Stopwatch.StartNew(); // 排队的时间也算在总时限内
        // 在调用线程上排队，不能放进 Task.Run，否则先后顺序不定。
        await _shortWrites.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = await RetryInTurnsAsync(write, elapsed, BusyTimeout).ConfigureAwait(false);
            NotifyWritten();
            return result;
        }
        catch (SqliteException ex) when (SqliteStorageService.IsBusy(ex))
        {
            Volatile.Write(ref _gaveUp, 1);
            throw;
        }
        finally { _shortWrites.Release(); }
    }

    private int _gaveUp;

    /// <summary>有短写入因占用而放弃之后，数据库第一次写入成功时触发一次。在写入所在的线程上触发，订阅方不能阻塞。</summary>
    public event Action? WritableAgain;

    /// <summary>短写入或实时保存已提交。订阅方的异常只记录，不能让已提交的写入被当成失败。</summary>
    public void NotifyWritten()
    {
        if (Interlocked.Exchange(ref _gaveUp, 0) == 0 || WritableAgain is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex) { Trace.TraceError($"数据库恢复可写订阅者异常: {ex}"); }
        }
    }

    /// <summary>
    /// 结束会话：与短写入一样重试，但不排在设置、改名等短写入后面，停止和退出不用等它们逐个超时。
    /// <paramref name="alreadyWaited"/> 是停止时为保存尾批已经等过的时间，从时限中扣除，但至少留 <see cref="MinimumTimeout"/>。
    /// </summary>
    public Task<T> WriteSessionEndAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> write, TimeSpan alreadyWaited)
    {
        var remaining = BusyTimeout - alreadyWaited;
        return RetryInTurnsAsync(write, Stopwatch.StartNew(), remaining < MinimumTimeout ? MinimumTimeout : remaining);
    }

    private static readonly TimeSpan MinimumTimeout = TimeSpan.FromSeconds(2);

    private Task<T> RetryInTurnsAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> write, Stopwatch elapsed, TimeSpan timeout) =>
        Task.Run(async () =>
        {
            while (true)
            {
                await Turn.WaitAsync().ConfigureAwait(false);
                try
                {
                    using var conn = SqliteConnections.Open(connectionString());
                    conn.DefaultTimeout = AttemptTimeoutSeconds;
                    using var tx = conn.BeginTransaction();
                    var result = await write(conn, tx).ConfigureAwait(false);
                    tx.Commit();
                    return result;
                }
                catch (SqliteException ex)
                    when (SqliteStorageService.IsBusy(ex) && elapsed.Elapsed < timeout)
                {
                    Trace.TraceWarning($"短写入等待数据库写锁: {ex.Message}");
                }
                finally { Turn.Release(); }
                await Task.Delay(50).ConfigureAwait(false);
            }
        });
}
