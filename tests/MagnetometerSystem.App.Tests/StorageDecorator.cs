using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Storage;

namespace MagnetometerSystem.App.Tests;

/// <summary>真实存储外包一层，默认全部转发；测试只重写要观察或改变的成员。</summary>
internal class StorageDecorator(IDataStorageService inner) : IDataStorageService
{
    public virtual StorageWriteStatus WriteStatus => inner.WriteStatus;
    public event Action<StorageWriteStatus>? WriteStatusChanged { add => inner.WriteStatusChanged += value; remove => inner.WriteStatusChanged -= value; }
    public virtual Task<string> StartSessionAsync(string name, SensorConfig sensorConfig, ConnectionConfig connectionConfig) => inner.StartSessionAsync(name, sensorConfig, connectionConfig);
    public virtual Task EndSessionAsync(string sessionId, DateTime? stoppedAtUtc = null) => inner.EndSessionAsync(sessionId, stoppedAtUtc);
    public virtual Task SaveReadingsAsync(IEnumerable<MagnetometerReading> readings) => inner.SaveReadingsAsync(readings);
    public virtual Task WaitForPendingWritesAsync(int timeoutMs = 5000) => inner.WaitForPendingWritesAsync(timeoutMs);
    public virtual Task RetryPendingWritesAsync() => inner.RetryPendingWritesAsync();
    public virtual Task<IReadOnlyList<SessionInfo>> GetSessionsAsync() => inner.GetSessionsAsync();
    public virtual Task<IReadOnlyList<MagnetometerReading>> GetReadingsAsync(string sessionId, DateTime? startTime = null, DateTime? endTime = null) => inner.GetReadingsAsync(sessionId, startTime, endTime);
    public virtual Task<ReadingPage> GetReadingsPageAsync(string sessionId, DateTime startTime, DateTime endTime, ReadingPageCursor? after, int limit, long maxReadings = long.MaxValue, CancellationToken ct = default) => inner.GetReadingsPageAsync(sessionId, startTime, endTime, after, limit, maxReadings, ct);
    public virtual Task<SessionDeletionInfo> GetSessionDeletionInfoAsync(string sessionId) => inner.GetSessionDeletionInfoAsync(sessionId);
    public virtual Task<SessionDeletionInfo> RecoverSessionAsync(string sessionId) => inner.RecoverSessionAsync(sessionId);
    public virtual Task DeleteSessionAsync(string sessionId, long? expectedReadings = null, IProgress<SessionDeletionProgress>? progress = null) => inner.DeleteSessionAsync(sessionId, expectedReadings, progress);
    public virtual Task UpdateSessionAsync(string sessionId, string name, string? notes) => inner.UpdateSessionAsync(sessionId, name, notes);
    public virtual Task SaveCorrectedReadingsAsync(IEnumerable<CorrectedReading> readings) => inner.SaveCorrectedReadingsAsync(readings);
    public virtual Task<IReadOnlyList<CorrectedReading>> GetCorrectedReadingsAsync(string sessionId, string? correctionProfileId = null) => inner.GetCorrectedReadingsAsync(sessionId, correctionProfileId);
    public virtual Task<IReadOnlyList<string>> GetCorrectionVersionIdsAsync(string sessionId) => inner.GetCorrectionVersionIdsAsync(sessionId);
    public virtual Task DeleteCorrectedReadingsAsync(string sessionId, string? correctionProfileId = null) => inner.DeleteCorrectedReadingsAsync(sessionId, correctionProfileId);
    public virtual Task<bool> HasCorrectedReadingsAsync(string sessionId) => inner.HasCorrectedReadingsAsync(sessionId);
}
