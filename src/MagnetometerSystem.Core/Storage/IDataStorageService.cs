using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.Core.Storage;

/// <summary>
/// 数据存储服务接口
/// </summary>
public interface IDataStorageService
{
    DateTime? GetSessionStartUtc(string sessionId) => null;
    StorageWriteStatus WriteStatus { get; }
    event Action<StorageWriteStatus>? WriteStatusChanged;

    /// <summary>开始新的采集会话</summary>
    Task<string> StartSessionAsync(string name, SensorConfig sensorConfig, ConnectionConfig connectionConfig);

    /// <summary>
    /// 结束采集会话。<paramref name="stoppedAtUtc"/> 是采集停止接收的时间，省略时取当前时间；
    /// 记录的结束时间不早于最后一条读数，也不晚于现在。
    /// </summary>
    Task EndSessionAsync(string sessionId, DateTime? stoppedAtUtc = null);

    /// <summary>批量入队；返回任务在事务成功提交后完成，失败时抛出并保留待写数据。</summary>
    Task SaveReadingsAsync(IEnumerable<MagnetometerReading> readings);

    /// <summary>
    /// 等待后台写入队列把当前已入队的读数全部落库（用于结束会话前确保计数准确）。
    /// 超过 <paramref name="timeoutMs"/> 没有任何读数写入，或写入失败时抛出，不能将未保存数据视为已完成。
    /// 数据库被其他程序占用时，调用后存储不再按采集中的上限等待，约 5 到 6 秒后报告失败并保留数据。
    /// </summary>
    Task WaitForPendingWritesAsync(int timeoutMs = 5000);

    /// <summary>修复存储问题后重试内存中保留的失败批次。</summary>
    Task RetryPendingWritesAsync();

    /// <summary>获取所有会话列表</summary>
    Task<IReadOnlyList<SessionInfo>> GetSessionsAsync();

    /// <summary>获取指定会话的读数，按 UTC 时刻和 ID 排列；会话不存在、正在删除或删除未完成时抛出。</summary>
    Task<IReadOnlyList<MagnetometerReading>> GetReadingsAsync(
        string sessionId, DateTime? startTime = null, DateTime? endTime = null);

    /// <summary>
    /// 有界分页读取 [startTime, endTime] 内的读数：每次至多 <paramref name="limit"/> 条，从 <paramref name="after"/> 之后继续。
    /// 与 <see cref="GetReadingsAsync"/> 顺序相同，每条只出现一次；没有更多数据时 <see cref="ReadingPage.Next"/> 为 null。
    /// 各页之间不占用数据库；续读时会话已被删除则抛出，已读到的各页不完整，不能使用。用于长会话读取时控制内存。
    /// 只用于已结束的会话：各页不是同一时刻的快照，会话还在保存时，读过的位置之前新增的读数不会读到。
    /// </summary>
    /// <param name="after">上一页的 <see cref="ReadingPage.Next"/>；只能用于同一会话、同一区间，否则抛出 <see cref="ArgumentException"/>。</param>
    /// <param name="maxReadings">各页合计最多读多少条，超过时抛出 <see cref="ReadingLimitExceededException"/>，首页的准备过程中也会检查。</param>
    /// <param name="ct">首页可能要先扫描整个会话，准备过程中也会响应取消。</param>
    Task<ReadingPage> GetReadingsPageAsync(
        string sessionId, DateTime startTime, DateTime endTime, ReadingPageCursor? after, int limit,
        long maxReadings = long.MaxValue, CancellationToken ct = default);

    /// <summary>删除前的核对：是否有实例正在采集，以及数据库中的实际读数条数（不用只在结束时更新的总数）。</summary>
    Task<SessionDeletionInfo> GetSessionDeletionInfoAsync(string sessionId);

    /// <summary>恢复没有正常结束的会话：核对实存条数并补上结束信息，不改动读数。正在采集或无法确认时抛出。</summary>
    Task<SessionDeletionInfo> RecoverSessionAsync(string sessionId);

    /// <summary>
    /// 删除会话及其数据。任何实例正在采集、无法确认或会话未结束时抛出且不删除；
    /// <paramref name="expectedReadings"/> 为用户确认时看到的条数，与删除时的实际条数不同则不删除。
    /// 大会话分批删除，期间其他会话照常保存。中途失败或退出时会话标为 <see cref="SessionInfo.IsDeletionPending"/>，
    /// 剩余数据不能再读取；再次调用从中断处继续。<paramref name="progress"/> 在每个阶段开始、结束和其间定时报告，可能来自后台线程。
    /// </summary>
    Task DeleteSessionAsync(string sessionId, long? expectedReadings = null, IProgress<SessionDeletionProgress>? progress = null);

    /// <summary>更新会话名称和备注；会话正在删除或删除未完成时抛出且不修改。</summary>
    Task UpdateSessionAsync(string sessionId, string name, string? notes);

    // === 校正数据（独立存储，不覆盖原始数据） ===

    /// <summary>批量保存校正后的读数</summary>
    Task SaveCorrectedReadingsAsync(IEnumerable<CorrectedReading> readings);

    /// <summary>获取指定会话的校正读数，可按校正配置 ID 筛选</summary>
    Task<IReadOnlyList<CorrectedReading>> GetCorrectedReadingsAsync(
        string sessionId, string? correctionProfileId = null);

    /// <summary>列出会话已保存的改正版本，不加载每条改正数值。</summary>
    Task<IReadOnlyList<string>> GetCorrectionVersionIdsAsync(string sessionId);

    /// <summary>删除指定会话的校正读数，可按校正配置 ID 筛选</summary>
    Task DeleteCorrectedReadingsAsync(string sessionId, string? correctionProfileId = null);

    /// <summary>检查指定会话是否存在校正数据</summary>
    Task<bool> HasCorrectedReadingsAsync(string sessionId);
}

/// <summary>
/// 采集会话信息
/// </summary>
public class SessionInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }

    private DateTime? _startedAtUtc, _endedAtUtc;

    /// <summary>开始时刻（UTC）。存储层直接取自记录，未设置时由本地时间换算；计算时长用它，StartedAt 只用于显示。</summary>
    public DateTime StartedAtUtc { get => _startedAtUtc ?? StartedAt.ToUniversalTime(); set => _startedAtUtc = value; }

    /// <summary>结束时刻（UTC），未结束为 null；规则同 <see cref="StartedAtUtc"/>。</summary>
    public DateTime? EndedAtUtc { get => _endedAtUtc ?? EndedAt?.ToUniversalTime(); set => _endedAtUtc = value; }

    /// <summary>会话时长，按 UTC 时刻计算（跨夏令时切换不多也不少一小时）；未结束为 null。</summary>
    public TimeSpan? Duration => EndedAtUtc is { } end ? end - StartedAtUtc : null;

    /// <summary>采集途中电脑时钟被调整的记录，按先后排列；读数时间已保持连续。没有调整过，或由不记录的旧版本采集时为空。</summary>
    public IReadOnlyList<ClockJump> ClockJumps { get; set; } = [];

    public SensorType SensorType { get; set; }
    /// <summary>连接时记录的标称采样率，不代表设备实际输出频率；回放使用读数时间戳。</summary>
    public double SampleRate { get; set; }
    public int ChannelCount { get; set; }
    public string[] ChannelNames { get; set; } = [];
    public string[] ChannelUnits { get; set; } = [];
    public string? LegacyDataTable { get; set; }
    public string? DeviceInfo { get; set; }
    public ConnectionType ConnectionType { get; set; }
    public string? Notes { get; set; }
    public long TotalReadings { get; set; }

    /// <summary>
    /// 列表中显示的条数。<see cref="TotalReadings"/> 只在结束时更新，没有结束信息时不能显示成“0 条”。
    /// </summary>
    public string ReadingsText => IsDeleting ? "正在删除"
        : IsDeletionPending ? "删除未完成"
        : EndedAt != null ? $"{TotalReadings:N0} 条"
        : IsCollecting ? "采集中" : "未正常结束";

    /// <summary>读取列表时有程序实例正在采集这个会话（旧版本程序不登记，识别不到）。</summary>
    public bool IsCollecting { get; set; }

    /// <summary>上次删除中途停止：剩余数据不完整，只能继续删除。</summary>
    public bool IsDeletionPending { get; set; }

    /// <summary>读取列表时正在被本窗口或另一个窗口删除；此时 <see cref="IsDeletionPending"/> 也为 true。</summary>
    public bool IsDeleting { get; set; }
}

/// <summary>会话是否可能正在被采集，用于删除前判断。</summary>
public enum SessionActivity
{
    /// <summary>已正常结束或已恢复。</summary>
    Ended,
    /// <summary>有实例正在采集，或无法确认；不能删除。</summary>
    InUse,
    /// <summary>没有结束信息，采集它的程序已经退出。</summary>
    Interrupted,
    /// <summary>没有结束信息，也没有占用记录（由旧版本创建，或数据库是复制来的）；软件无法排除旧版本程序正在采集。</summary>
    Unverified
}

public sealed record SessionDeletionInfo(SessionActivity Activity, long ActualReadings);

/// <summary>删除进度。先删改正结果，再删读数，两个阶段分别计数；继续删除时总数是剩余的条数。</summary>
public sealed record SessionDeletionProgress(bool CorrectedResults, long Deleted, long Total);

/// <summary>实时保存的状态。</summary>
/// <param name="IsDatabaseBusy">数据库被其他程序占用，实时保存正在等待；采集继续，读数留在内存。</param>
public sealed record StorageWriteStatus(long SavedReadings, long PendingReadings, string? LastError, bool IsDatabaseBusy = false)
{
    /// <summary>与 LastError 对应的原始写入异常。等待尾批的异常可能只说明仍有待写数据。</summary>
    public Exception? WriteFailure { get; init; }
}

/// <summary>分页读取的续读位置，只能用于同一会话、同一区间（UTC）的下一页。</summary>
public sealed record ReadingPageCursor(string SessionId, DateTime StartUtc, DateTime EndUtc)
{
    /// <summary>已读多少条。</summary>
    public int Position { get; init; }

    /// <summary>上一页最后一条的存储时间戳与 ID，沿索引从它之后继续。</summary>
    public string Timestamp { get; init; } = "";
    public long Id { get; init; }

    /// <summary>
    /// 会话含早期版本写入的带时区偏移的时间文本时，区间内全部读数的 ID，已按 UTC 时刻和 ID 排好；
    /// 续读从 <see cref="Position"/> 开始。其他会话为 null，直接沿索引续读。
    /// </summary>
    public IReadOnlyList<long>? OrderedIds { get; init; }
}

/// <summary>所选区间的读数超过调用方给出的上限，没有继续读取。</summary>
public sealed class ReadingLimitExceededException(long limit) : Exception($"所选区间超过 {limit:N0} 条读数。");

/// <summary>
/// 一页读数及续读位置；<see cref="Next"/> 为 null 表示已读完。
/// <see cref="UtcTimestamps"/> 与 <see cref="Readings"/> 一一对应，是存储中的 UTC 时刻（未经本地时间往返），
/// 计算经过时间时应使用它：读数的 <c>Timestamp</c> 是本地时间，跨夏令时切换时会出现虚假的跳变或回退。
/// </summary>
public sealed record ReadingPage(IReadOnlyList<MagnetometerReading> Readings, IReadOnlyList<DateTime> UtcTimestamps, ReadingPageCursor? Next);
