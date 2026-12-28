namespace MagnetometerSystem.Infrastructure.Configuration;

/// <summary>
/// 应用配置持久化服务接口。
/// </summary>
public interface IAppConfigService
{
    /// <summary>
    /// 获取指定键的配置值。键不存在时返回 default(T)。
    /// </summary>
    Task<T?> GetAsync<T>(string key);

    /// <summary>
    /// 设置指定键的配置值。键存在则更新，不存在则插入。
    /// </summary>
    Task SetAsync<T>(string key, T value);

    /// <summary>
    /// 读取指定键保存的原文（JSON）。键不存在时返回 null。
    /// </summary>
    Task<string?> GetRawAsync(string key);

    /// <summary>
    /// 仅当库中的原文仍与 <paramref name="expected"/> 相同（null 表示键不存在）时写入 <paramref name="json"/>。
    /// 比较和写入是一条语句，另一个程序窗口不能插在中间；内容已被改动时不写入并返回 false。
    /// </summary>
    Task<bool> TrySetRawAsync(string key, string? expected, string json);

    /// <summary>
    /// 加载完整的应用设置。各字段从对应键读取，缺失时使用默认值。
    /// </summary>
    Task<AppSettings> LoadSettingsAsync();

    /// <summary>
    /// 保存完整的应用设置。各字段写入对应键。
    /// </summary>
    Task SaveSettingsAsync(AppSettings settings);
}

/// <summary>
/// 应用全局设置数据模型。
/// </summary>
public class AppSettings
{
    public string? DefaultPortName { get; set; }
    public int DefaultBaudRate { get; set; } = 115200;
    public string? DefaultIpAddress { get; set; }
    public int DefaultPort { get; set; } = 5000;
    public string DataStoragePath { get; set; } = "";
    public bool SaveRawMessages { get; set; } = true;
    public string RawDirectory { get; set; } = "";
    public bool AutoSaveEnabled { get; set; } = true;
    public int ChartRefreshRate { get; set; } = 30;
    public string ThemeName { get; set; } = "Default";
    public Dictionary<string, bool> WorkbenchPanels { get; set; } = new();
}
