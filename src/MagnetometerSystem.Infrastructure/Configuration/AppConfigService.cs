using System.Text.Json;
using Dapper;
using MagnetometerSystem.Infrastructure.Database;

namespace MagnetometerSystem.Infrastructure.Configuration;

/// <summary>
/// 基于 SQLite 的应用配置持久化服务实现。
/// 使用 settings 表（由 V1 迁移脚本创建）存储键值对配置。
/// </summary>
public class AppConfigService : IAppConfigService
{
    private readonly DatabaseInitializer _dbInit;

    public AppConfigService(DatabaseInitializer dbInit)
    {
        _dbInit = dbInit;
    }

    public async Task<T?> GetAsync<T>(string key)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        var json = await conn.QueryFirstOrDefaultAsync<string>(
            "SELECT value FROM settings WHERE key = @Key",
            new { Key = key });

        if (json is null)
            return default;

        return JsonSerializer.Deserialize<T>(json);
    }

    public Task SetAsync<T>(string key, T value) => SetAllAsync((key, JsonSerializer.Serialize(value)));

    /// <summary>一个事务写完，要么全部保存，要么都不变。</summary>
    private Task SetAllAsync(params (string Key, string Json)[] values)
    {
        const string sql = """
            INSERT INTO settings (key, value, updated_at) VALUES (@Key, @Value, @UpdatedAt)
            ON CONFLICT(key) DO UPDATE SET value = @Value, updated_at = @UpdatedAt
            """;

        var updatedAt = DateTime.UtcNow.ToString("O");
        var rows = values.Select(v => new { v.Key, Value = v.Json, UpdatedAt = updatedAt }).ToArray();
        return _dbInit.WriteTurns.WriteShortAsync((conn, tx) => conn.ExecuteAsync(sql, rows, tx));
    }

    public async Task<string?> GetRawAsync(string key)
    {
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);
        return await conn.QueryFirstOrDefaultAsync<string>("SELECT value FROM settings WHERE key = @Key", new { Key = key });
    }

    public async Task<bool> TrySetRawAsync(string key, string? expected, string json)
    {
        const string sql = """
            INSERT INTO settings (key, value, updated_at) VALUES (@Key, @Value, @UpdatedAt)
            ON CONFLICT(key) DO UPDATE SET value = @Value, updated_at = @UpdatedAt WHERE settings.value = @Expected
            """;

        var row = new { Key = key, Value = json, UpdatedAt = DateTime.UtcNow.ToString("O"), Expected = expected };
        return await _dbInit.WriteTurns.WriteShortAsync((conn, tx) => conn.ExecuteAsync(sql, row, tx)) > 0;
    }

    public async Task<AppSettings> LoadSettingsAsync()
    {
        var settings = new AppSettings();

        // 一次性查询所有配置键，避免 8 次独立连接
        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        var rows = await conn.QueryAsync<(string Key, string Value)>(
            "SELECT key, value FROM settings WHERE key IN @Keys",
            new { Keys = new[]
            {
                "connection.defaultPortName",
                "connection.defaultBaudRate",
                "connection.defaultIpAddress",
                "connection.defaultPort",
                "storage.dataPath",
                "storage.saveRawMessages",
                "storage.rawDirectory",
                "storage.autoSave",
                "chart.refreshRate",
                "ui.theme",
                "ui.workbenchPanels",
            }});

        var map = rows.ToDictionary(r => r.Key, r => r.Value);

        T? Get<T>(string k)
        {
            if (!map.TryGetValue(k, out var json) || json is null) return default;
            try { return JsonSerializer.Deserialize<T>(json); }
            catch { return default; }
        }

        settings.DefaultPortName = Get<string>("connection.defaultPortName");

        var baudRate = Get<int?>("connection.defaultBaudRate");
        if (baudRate is > 0) settings.DefaultBaudRate = baudRate.Value;

        settings.DefaultIpAddress = Get<string>("connection.defaultIpAddress");

        var port = Get<int?>("connection.defaultPort");
        if (port is > 0) settings.DefaultPort = port.Value;

        settings.DataStoragePath = Get<string>("storage.dataPath") ?? "";

        settings.SaveRawMessages = Get<bool?>("storage.saveRawMessages") ?? true;
        settings.RawDirectory = Get<string>("storage.rawDirectory") ?? "";

        var autoSave = Get<bool?>("storage.autoSave");
        if (autoSave.HasValue) settings.AutoSaveEnabled = autoSave.Value;

        var refreshRate = Get<int?>("chart.refreshRate");
        if (refreshRate is > 0) settings.ChartRefreshRate = refreshRate.Value;

        settings.ThemeName = Get<string>("ui.theme") ?? "Default";
        settings.WorkbenchPanels = Get<Dictionary<string, bool>>("ui.workbenchPanels") ?? new();

        return settings;
    }

    public Task SaveSettingsAsync(AppSettings settings) => SetAllAsync(
        ("connection.defaultPortName", JsonSerializer.Serialize(settings.DefaultPortName)),
        ("connection.defaultBaudRate", JsonSerializer.Serialize(settings.DefaultBaudRate)),
        ("connection.defaultIpAddress", JsonSerializer.Serialize(settings.DefaultIpAddress)),
        ("connection.defaultPort", JsonSerializer.Serialize(settings.DefaultPort)),
        ("storage.dataPath", JsonSerializer.Serialize(settings.DataStoragePath)),
        ("storage.saveRawMessages", JsonSerializer.Serialize(settings.SaveRawMessages)),
        ("storage.rawDirectory", JsonSerializer.Serialize(settings.RawDirectory)),
        ("storage.autoSave", JsonSerializer.Serialize(settings.AutoSaveEnabled)),
        ("chart.refreshRate", JsonSerializer.Serialize(settings.ChartRefreshRate)),
        ("ui.theme", JsonSerializer.Serialize(settings.ThemeName)),
        ("ui.workbenchPanels", JsonSerializer.Serialize(settings.WorkbenchPanels)));
}
