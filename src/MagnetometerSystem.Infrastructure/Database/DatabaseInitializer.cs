using System.Reflection;
using Dapper;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 数据库初始化器：创建 DB 文件、执行 Schema.sql（幂等）、启用 WAL 模式
/// </summary>
public class DatabaseInitializer
{
    private string _dbPath;

    /// <summary>数据库文件的完整路径（设置页只读显示）。</summary>
    public string DatabasePath => _dbPath;

    /// <summary>
    /// 供各存储服务使用的连接串。初始化（含迁移）完成前不允许创建文件：此时若有人提前打开
    /// （例如迁移中途关闭窗口触发保存设置），只会报错，不会在新位置生成空库挡住迁移。
    /// </summary>
    public string ConnectionString => BuildConnectionString(_initialized ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite);

    /// <summary>使用同一个初始化器的各存储服务共用的写入轮次。</summary>
    internal DatabaseWriteTurns WriteTurns { get; }

    /// <summary>设置等短写入因数据库被占用而放弃之后，再次写入成功时触发，可以补存。在后台线程触发，订阅方不能阻塞。</summary>
    public event Action? WritableAgain { add => WriteTurns.WritableAgain += value; remove => WriteTurns.WritableAgain -= value; }

    private volatile bool _initialized;

    /// <summary>初始化（含迁移）是否已成功完成。未完成时退出流程不保存设置。</summary>
    public bool IsInitialized => _initialized;

    private string BuildConnectionString(SqliteOpenMode mode) => new SqliteConnectionStringBuilder
    {
        DataSource = _dbPath,
        Mode = mode,
        ForeignKeys = true,
        DefaultTimeout = 2
    }.ToString();

    public string? LegacyDataWarning { get; private set; }

    /// <summary>
    /// 本次启动从旧位置迁移数据库或回退到旧位置的说明；无事发生时为 null。由启动流程写日志。
    /// </summary>
    public string? LocationNotice { get; private set; }

    /// <summary>
    /// 正式程序使用：数据库放在程序目录 data\，不可写时回退到 %LOCALAPPDATA%\MagnetometerSystem；
    /// 首次启动把旧位置的数据库迁移过来。
    /// </summary>
    public DatabaseInitializer()
        : this(
            Path.Combine(DatabaseLocation.ProgramDataDirectory, DatabaseLocation.FileName),
            Path.Combine(DatabaseLocation.LegacyDirectory, DatabaseLocation.FileName))
    {
        // 是否因程序目录不可写而回退旧位置，在初始化时与迁移一起在迁移锁内决定
        _fallbackWhenNotWritable = true;
    }

    private readonly bool _fallbackWhenNotWritable;

    public DatabaseInitializer(string dbPath) : this(dbPath, null)
    {
    }

    /// <param name="dbPath">要使用的数据库。</param>
    /// <param name="legacyDbPath">旧版本的数据库位置；新位置没有数据库时从这里迁移。</param>
    public DatabaseInitializer(string dbPath, string? legacyDbPath)
    {
        _dbPath = dbPath;
        _legacyDbPath = legacyDbPath;
        WriteTurns = new DatabaseWriteTurns(() => ConnectionString);
    }

    private readonly string? _legacyDbPath;
    internal string? LegacyDirectory => _legacyDbPath == null ? null : Path.GetDirectoryName(Path.GetFullPath(_legacyDbPath));

    /// <summary>
    /// 启动时已有其他程序实例在运行（由 App 根据单实例 mutex 判断）。此时若尚未迁移，
    /// 本次沿用旧数据库，避免复制后对方仍往旧库写入；全部关闭后再启动时迁移。
    /// </summary>
    public bool AnotherInstanceRunning { get; init; }

    public async Task InitializeAsync()
    {
        await MigrateFromLegacyLocationAsync();

        var directory = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = SqliteConnections.Open(BuildConnectionString(SqliteOpenMode.ReadWriteCreate));
        await connection.ExecuteAsync("PRAGMA journal_mode=WAL;");
        await connection.ExecuteAsync("PRAGMA foreign_keys=ON;");

        LegacyDataWarning = await PreserveLegacyTablesIfNeededAsync(connection);

        await connection.ExecuteAsync(LoadSchemaSql());
        await EnsureSessionColumnAsync(connection, "channel_units", "TEXT");
        await EnsureSessionColumnAsync(connection, "legacy_data_table", "TEXT");
        var hasProfileUnit = await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM pragma_table_info('orthogonality_profiles') WHERE name = 'unit'");
        if (hasProfileUnit == 0)
            await connection.ExecuteAsync("ALTER TABLE orthogonality_profiles ADD COLUMN unit TEXT NOT NULL DEFAULT '';");

        var hasJointProfile = await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM pragma_table_info('orthogonality_profiles') WHERE name = 'joint_json'");
        if (hasJointProfile == 0)
            await connection.ExecuteAsync("ALTER TABLE orthogonality_profiles ADD COLUMN joint_json TEXT;");

        var hasFittedProbe = await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM pragma_table_info('orthogonality_profiles') WHERE name = 'fitted_probe'");
        if (hasFittedProbe == 0)
            await connection.ExecuteAsync("ALTER TABLE orthogonality_profiles ADD COLUMN fitted_probe TEXT;");

        await EnsureCorrectionIndexAsync(connection);

        _initialized = true;
    }

    private const string CorrectionIndexName = "idx_corrected_version_reading";

    /// <summary>旧库补建索引前调用，用于在界面上说明正在做什么；在调用 <see cref="InitializeAsync"/> 的线程上触发。</summary>
    public Action<string>? UpgradeStarting { get; set; }

    /// <summary>索引推迟或建立失败的说明；无事发生时为 null。由启动流程写日志。</summary>
    public string? UpgradeNotice { get; private set; }

    /// <summary>
    /// 改正结果的三列索引。空表直接建立；旧库已有数据时可能较慢，只在没有其他实例运行、没有会话在采集时补建，
    /// 并离开调用线程。索引只影响速度，推迟或失败都不影响使用，下次启动再建；中途退出由 SQLite 回滚。
    /// </summary>
    private async Task EnsureCorrectionIndexAsync(SqliteConnection connection)
    {
        const string sql = $"CREATE INDEX IF NOT EXISTS {CorrectionIndexName} ON corrected_readings(session_id, correction_profile_id, original_reading_id);";
        if (await connection.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name=@CorrectionIndexName", new { CorrectionIndexName }) > 0) return;
        try
        {
            if (await connection.ExecuteScalarAsync<long>("SELECT EXISTS(SELECT 1 FROM corrected_readings)") == 0)
            {
                await connection.ExecuteAsync(sql);
                return;
            }
            using var hold = AnotherInstanceRunning ? null : DatabaseLocks.TryHoldUpgrade(_dbPath);
            if (hold == null)
            {
                UpgradeNotice = "另有程序实例在运行，改正结果索引推迟到下次单独启动时建立";
                return;
            }
            UpgradeStarting?.Invoke("正在升级数据库索引，历史改正结果较多时可能需要几分钟…");
            await Task.Run(() => connection.ExecuteAsync(sql));
            UpgradeNotice = "已为历史改正结果建立索引";
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            UpgradeNotice = $"建立改正结果索引失败，不影响使用，下次启动重试: {ex.Message}";
        }
    }

    /// <summary>
    /// 旧数据库迁移到新位置。复制失败时本次继续用旧数据库（数据可用，下次启动再试），
    /// 不在新位置建空库 —— 否则下次启动会认为已有数据库而不再迁移。
    /// </summary>
    private async Task MigrateFromLegacyLocationAsync()
    {
        if (_legacyDbPath is null) return;
        var legacy = _legacyDbPath;
        var target = _dbPath;
        var anotherInstance = AnotherInstanceRunning;
        var fallback = _fallbackWhenNotWritable;
        try
        {
            var result = await Task.Run(() => DatabaseLocation.MigrateOrDefer(legacy, target, anotherInstance, fallback));
            _dbPath = result.DatabasePath;
            LocationNotice = result.Outcome switch
            {
                DatabaseLocation.MigrationOutcome.Migrated =>
                    $"已把旧数据库 {legacy} 复制到 {target}，旧文件保留未删除",
                DatabaseLocation.MigrationOutcome.DeferredLegacyInUse =>
                    $"另有程序实例正在使用旧数据库，本次继续使用 {legacy}；关闭所有实例后再启动会迁移到 {target}",
                DatabaseLocation.MigrationOutcome.FallbackNotWritable =>
                    $"程序目录 {Path.GetDirectoryName(target)} 不可写，数据库使用 {result.DatabasePath}",
                _ => null
            };
        }
        catch (Exception ex)
        {
            _dbPath = legacy;
            LocationNotice = $"迁移旧数据库到 {target} 失败，本次继续使用 {legacy}: {ex.Message}";
            // 登记失败会抛出，初始化随之失败，不会在未登记占用的情况下写旧库
            DatabaseLocation.HoldLegacyInUse(legacy);
        }
    }

    private static async Task EnsureSessionColumnAsync(SqliteConnection conn, string name, string type)
    {
        var exists = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name = @Name", new { Name = name });
        if (exists == 0) await conn.ExecuteAsync($"ALTER TABLE sessions ADD COLUMN {name} {type};");
    }

    private static async Task<string?> PreserveLegacyTablesIfNeededAsync(SqliteConnection conn)
    {
        var readingsExists = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='readings'") > 0;
        if (!readingsExists) return null;

        var hasDataColumn = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM pragma_table_info('readings') WHERE name='data'") > 0;
        if (hasDataColumn) return null;

        await EnsureSessionColumnAsync(conn, "legacy_data_table", "TEXT");
        var suffix = Guid.NewGuid().ToString("N");
        var legacyTable = $"readings_legacy_{suffix}";
        var correctedExists = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='corrected_readings'") > 0;
        using var tx = conn.BeginTransaction();
        await conn.ExecuteAsync($"ALTER TABLE readings RENAME TO {legacyTable};", transaction: tx);
        if (correctedExists)
            await conn.ExecuteAsync($"ALTER TABLE corrected_readings RENAME TO corrected_readings_legacy_{suffix};", transaction: tx);
        await conn.ExecuteAsync(
            "UPDATE sessions SET legacy_data_table = @Table, notes = COALESCE(notes, '') || @Note",
            new { Table = legacyTable, Note = $"\n旧版原始数据完整保留于 {legacyTable}，需迁移后回放。" }, tx);
        tx.Commit();
        var warning = $"检测到旧版数据，已完整保留在 {legacyTable}。旧会话暂不能回放或导出，未删除原始数据。";
        System.Diagnostics.Trace.TraceWarning(warning);
        return warning;
    }

    private static string LoadSchemaSql()
    {
        const string fileName = "Schema.sql";
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = $"MagnetometerSystem.Infrastructure.Database.{fileName}";

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream != null)
        {
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        var assemblyDir = Path.GetDirectoryName(assembly.Location) ?? ".";
        var filePath = Path.Combine(assemblyDir, "Database", fileName);
        if (File.Exists(filePath))
        {
            return File.ReadAllText(filePath);
        }

        var altPath = Path.Combine(AppContext.BaseDirectory, "Database", fileName);
        if (File.Exists(altPath))
        {
            return File.ReadAllText(altPath);
        }

        throw new FileNotFoundException(
            $"Schema script '{fileName}' not found as embedded resource '{resourceName}' or on disk.", fileName);
    }
}
