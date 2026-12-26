using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 本程序打开 SQLite 连接的唯一入口，同一时间只有一个线程在执行 <see cref="SqliteConnection.Open"/>。
/// Microsoft.Data.Sqlite 10.0.5 的连接从池里取出到登记使用者之间没有锁：另一个线程恰好在这时打开连接，
/// 会把它当成泄漏的回收（SqliteConnectionPool.ReclaimLeakedConnections），两个线程就共用一个底层连接，
/// 事务互相混入，关闭后池里还会留下已释放的连接。
/// </summary>
internal static class SqliteConnections
{
    private static readonly object OpenGate = new();

    /// <summary>返回已打开的连接，由调用方释放。锁内只做打开，不查询，也不等待别的锁。</summary>
    public static SqliteConnection Open(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            // 这个库的 OpenAsync 本来就是同步执行的，改用 Open 不会多占用调用线程。
            lock (OpenGate) connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
