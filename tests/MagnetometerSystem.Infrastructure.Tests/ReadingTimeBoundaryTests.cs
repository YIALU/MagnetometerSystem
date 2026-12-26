using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>时间边界精确到存储精度（1 tick = 100 ns）；普通查询、分页与 CSV 导出必须选中同一批记录。</summary>
public sealed class ReadingTimeBoundaryTests : IAsyncLifetime
{
    private static readonly DateTime T = new(2026, 10, 7, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "time-boundary-" + Guid.NewGuid().ToString("N"));
    private DatabaseInitializer _database = null!;
    private SqliteStorageService _storage = null!;
    private string _sessionId = "";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _database = new DatabaseInitializer(Path.Combine(_directory, "readings.db"));
        await _database.InitializeAsync();
        _storage = new SqliteStorageService(_database, new DataBus());
        _sessionId = await _storage.StartSessionAsync("边界", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
        }, new ConnectionConfig());
    }

    public Task DisposeAsync()
    {
        _storage.Dispose();
        TestPools.Clear(_database.DatabasePath);
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ClosedIntervalAtOneInstant_ExcludesLaterSubMillisecondRows()
    {
        await SaveAsync(T, T.AddTicks(4000), T.AddTicks(8000));
        Assert.Equal([0], await SelectAsync(T, T));
    }

    [Theory]
    [InlineData(1)]      // 1 tick
    [InlineData(4_000)]  // 0.4 ms
    [InlineData(10_000)] // 1 ms
    public async Task RowsJustOutsideEitherBoundary_AreExcluded(long ticks)
    {
        await SaveAsync(T.AddTicks(-ticks), T, T.AddTicks(ticks), T.AddTicks(2 * ticks));
        Assert.Equal([1], await SelectAsync(T, T));
        Assert.Equal([1, 2], await SelectAsync(T, T.AddTicks(ticks)));
        Assert.Equal([0, 1], await SelectAsync(T.AddTicks(-ticks), T));
        Assert.Equal([2, 3], await SelectAsync(T.AddTicks(ticks), T.AddTicks(2 * ticks)));
    }

    [Fact]
    public async Task RowsWrittenByEarlierVersionsWithOffsets_UseTheSameExactBoundaries()
    {
        // 早期版本按 ToString("O") 原样写入：可能带时区偏移，也可能没有时区标记（按 UTC 解释）。不改写这些数据，只在比较时换算。
        await InsertTextAsync(0, "2026-10-07T16:00:00.0000000+08:00");
        await InsertTextAsync(1, "2026-10-07T16:00:00.0004000+08:00");
        await InsertTextAsync(2, "2026-10-07T08:00:00.0000000");
        await InsertTextAsync(3, "2026-10-07T07:59:59.9999999");
        await InsertTextAsync(4, "2026-10-07T03:00:00.0000001-05:00");
        Assert.Equal([0, 2], await SelectAsync(T, T));
        Assert.Equal([0, 1, 2, 4], await SelectAsync(T, T.AddTicks(4000)));
    }

    [Fact]
    public async Task OneSidedRange_IsExactOnTheGivenSideAndOpenOnTheOther()
    {
        await SaveAsync(T.AddTicks(-1), T, T.AddTicks(1));
        Assert.Equal([1, 2], (await _storage.GetReadingsAsync(_sessionId, startTime: T)).Select(r => (int)r.ChannelValues[0]).Order());
        Assert.Equal([0, 1], (await _storage.GetReadingsAsync(_sessionId, endTime: T)).Select(r => (int)r.ChannelValues[0]).Order());
        Assert.Equal(3, (await _storage.GetReadingsAsync(_sessionId)).Count);
    }

    private Task SaveAsync(params DateTime[] times) => _storage.SaveReadingsAsync(times.Select((t, i) =>
        new MagnetometerReading { SessionId = _sessionId, Timestamp = t, SensorType = SensorType.Generic, ChannelValues = [i] }));

    private async Task InsertTextAsync(int value, string timestamp)
    {
        using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO readings (session_id, timestamp, data) VALUES ($s, $t, $d)";
        command.Parameters.AddWithValue("$s", _sessionId);
        command.Parameters.AddWithValue("$t", timestamp);
        command.Parameters.AddWithValue("$d", $$"""{"values":[{{value}}],"original":null,"isCalibrated":0,"isOrthoCorrected":0}""");
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>三条读取路径选中的记录（按数值排序）；三者不一致时直接失败。</summary>
    private async Task<int[]> SelectAsync(DateTime from, DateTime to)
    {
        var plain = (await _storage.GetReadingsAsync(_sessionId, from, to)).Select(r => (int)r.ChannelValues[0]).Order().ToArray();

        var paged = new List<int>();
        ReadingPageCursor? cursor = null;
        do
        {
            var page = await _storage.GetReadingsPageAsync(_sessionId, from, to, cursor, 1);
            paged.AddRange(page.Readings.Select(r => (int)r.ChannelValues[0]));
            cursor = page.Next;
        } while (cursor != null);

        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".csv");
        await new CsvExporter(_storage).ExportAsync(_sessionId, path, new ExportOptions { StartTime = from, EndTime = to });
        var exported = (await File.ReadAllLinesAsync(path)).Skip(1).Select(line => int.Parse(line.Split(',')[1])).Order().ToArray();

        Assert.Equal(plain, paged.Order().ToArray());
        Assert.Equal(plain, exported);
        return plain;
    }
}
