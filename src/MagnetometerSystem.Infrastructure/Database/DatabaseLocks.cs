using System.Diagnostics;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 数据库旁 <c>&lt;数据库文件名&gt;.locks</c> 目录中的独占锁文件，供多个程序实例互相识别。
/// 锁由操作系统持有：进程正常或异常退出都会自动释放，不依赖时间戳，不会因休眠或改系统时间误判。
/// 判断依据是“能否独占打开”，不是文件是否存在；打不开时一律按“正在使用”处理。
/// </summary>
internal static class DatabaseLocks
{
    /// <summary>持有中的锁。释放后默认保留文件，异常退出的会话据此与旧版本留下的会话区分。</summary>
    internal sealed class Hold(FileStream stream, bool existedBefore) : IDisposable
    {
        /// <summary>取得锁之前文件就在：该会话由支持锁的版本创建，且持有者已经退出。</summary>
        public bool ExistedBefore { get; } = existedBefore;
        public bool DeleteFileOnRelease { get; set; }

        public void Dispose()
        {
            var path = stream.Name;
            stream.Dispose();
            if (!DeleteFileOnRelease) return;
            try { File.Delete(path); }
            catch (Exception ex) { Trace.TraceWarning($"删除锁文件失败 {path}（不影响使用）: {ex.Message}"); }
        }
    }

    private static string DirectoryFor(string dbPath) => Path.GetFullPath(dbPath) + ".locks";
    internal static string SessionPath(string dbPath, string sessionId) =>
        Path.Combine(DirectoryFor(dbPath), $"session-{Uri.EscapeDataString(sessionId)}.lock");
    private static string CorrectionPath(string dbPath) => Path.Combine(DirectoryFor(dbPath), "correction.lock");
    private static string UpgradePath(string dbPath) => Path.Combine(DirectoryFor(dbPath), "upgrade.lock");

    /// <summary>为新会话登记占用；必须在会话写入数据库之前调用，这样其他实例看得到会话时锁一定已被持有。</summary>
    public static Hold HoldNewSession(string dbPath, string sessionId)
    {
        Hold hold;
        try { hold = Acquire(SessionPath(dbPath, sessionId)); }
        catch (Exception ex)
        {
            throw new IOException($"无法登记采集会话的占用，未开始采集。请检查数据库目录是否可写：{ex.Message}", ex);
        }
        // 先登记自己再看升级锁；升级方先持升级锁再看会话锁。两边至少有一方能看到对方。
        if (!IsUpgrading(dbPath)) return hold;
        hold.DeleteFileOnRelease = true;
        hold.Dispose();
        throw new InvalidOperationException("另一个程序窗口正在升级数据库索引，请等它完成后再连接。");
    }

    /// <summary>取得会话的独占权；正在采集、或因任何原因无法确认时返回 null。</summary>
    public static Hold? TryHoldSession(string dbPath, string sessionId) => TryAcquire(SessionPath(dbPath, sessionId));

    /// <summary>只查看会话是否正被占用（包括本实例），不创建锁文件，也不影响占用者。</summary>
    public static bool IsSessionHeld(string dbPath, string sessionId)
    {
        try
        {
            using var probe = new FileStream(SessionPath(dbPath, sessionId), FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>同一数据库同时只允许一个实例写改正结果；被占用时返回 null。</summary>
    public static Hold? TryHoldCorrection(string dbPath) => TryAcquire(CorrectionPath(dbPath));

    /// <summary>取得升级独占权；有会话正在采集（或无法确认）时返回 null。持有期间其他实例不能开始新采集。</summary>
    public static Hold? TryHoldUpgrade(string dbPath)
    {
        var upgrade = TryAcquire(UpgradePath(dbPath));
        if (upgrade == null) return null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(DirectoryFor(dbPath), "session-*.lock"))
            {
                using var session = TryAcquire(path);
                if (session != null) continue;
                upgrade.Dispose();
                return null;
            }
            return upgrade;
        }
        catch
        {
            upgrade.Dispose();
            throw;
        }
    }

    private static bool IsUpgrading(string dbPath)
    {
        try
        {
            using var probe = new FileStream(UpgradePath(dbPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception ex)
        {
            Trace.TraceWarning($"检测数据库升级锁失败，按正在升级处理: {ex.Message}");
            return true;
        }
    }

    private static Hold? TryAcquire(string path)
    {
        try { return Acquire(path); }
        catch (Exception ex)
        {
            Trace.TraceInformation($"未取得锁 {path}，按正在使用处理: {ex.Message}");
            return null;
        }
    }

    private static Hold Acquire(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var existed = File.Exists(path);
        return new Hold(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), existed);
    }
}
