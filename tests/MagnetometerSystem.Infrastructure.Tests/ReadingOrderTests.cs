using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>普通查询、分页与 CSV 都按 UTC 时刻（精确到 1 tick）和 ID 排序，旧库里带时区偏移的时间文本也一样；读取不改写数据。</summary>
public sealed class ReadingOrderTests : IAsyncLifetime
{
    private static readonly DateTime T = new(2025, 11, 2, 6, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "reading-order-" + Guid.NewGuid().ToString("N"));
    private DatabaseInitializer _database = null!;
    private SqliteStorageService _storage = null!;
    private string _session = "";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _database = new DatabaseInitializer(Path.Combine(_directory, "readings.db"));
        await _database.InitializeAsync();
        _storage = new SqliteStorageService(_database, new DataBus());
        _session = await StartAsync();
    }

    public Task DisposeAsync()
    {
        _storage.Dispose();
        TestPools.Clear(_database.DatabasePath);
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    private Task<string> StartAsync() => _storage.StartSessionAsync("顺序", new SensorConfig
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
    }, new ConnectionConfig());

    private int Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(_database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery();
    }

    private void Insert(int value, string timestamp) => Execute("INSERT INTO readings (session_id, timestamp, data) VALUES ($s, $t, $d)",
        ("$s", _session), ("$t", timestamp), ("$d", $$"""{"values":[{{value}}],"original":null,"isCalibrated":0,"isOrthoCorrected":0}"""));

    private static string WithOffset(DateTime utc, double hours) =>
        new DateTimeOffset(utc).ToOffset(TimeSpan.FromHours(hours)).ToString("O");

    private async Task<int[]> PlainAsync(DateTime? from = null, DateTime? to = null) =>
        (await _storage.GetReadingsAsync(_session, from, to)).Select(r => (int)r.ChannelValues[0]).ToArray();

    private async Task<(int[] Values, DateTime[] Times)> PagedAsync(int limit, DateTime? from = null, DateTime? to = null)
    {
        var values = new List<int>();
        var times = new List<DateTime>();
        ReadingPageCursor? cursor = null;
        do
        {
            var page = await _storage.GetReadingsPageAsync(_session, from ?? DateTime.MinValue.ToUniversalTime(), to ?? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc), cursor, limit);
            Assert.InRange(page.Readings.Count, 0, limit);
            values.AddRange(page.Readings.Select(r => (int)r.ChannelValues[0]));
            times.AddRange(page.UtcTimestamps);
            cursor = page.Next;
        } while (cursor != null);
        return (values.ToArray(), times.ToArray());
    }

    private async Task<int[]> CsvAsync()
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".csv");
        await new CsvExporter(_storage).ExportAsync(_session, path, new ExportOptions());
        return (await File.ReadAllLinesAsync(path)).Skip(1).Select(line => int.Parse(line.Split(',')[1])).ToArray();
    }

    private async Task AssertOrderAsync(params int[] expected)
    {
        Assert.Equal(expected, await PlainAsync());
        Assert.Equal(expected, await CsvAsync());
        foreach (var limit in new[] { 1, 2, 3, expected.Length, expected.Length + 1 })
        {
            var (values, times) = await PagedAsync(limit);
            Assert.Equal(expected, values);
            Assert.Equal(times.Order(), times);
        }
    }

    [Fact]
    public async Task RowsWithinOneMillisecond_HaveTheSameOrderEverywhere()
    {
        await _storage.SaveReadingsAsync(new[] { 1, 0, 9000, 1 }.Select((ticks, i) => new MagnetometerReading
            { SessionId = _session, Timestamp = T.AddTicks(ticks), SensorType = SensorType.Generic, ChannelValues = [i] }));
        await AssertOrderAsync(1, 0, 3, 2); // 同一 tick 按 ID
    }

    [Fact]
    public async Task OffsetsBeforeAndAfterDaylightSavingEnds_AreOrderedByUtc()
    {
        Insert(10, "2025-11-02T01:59:59.0000000-04:00");
        Insert(11, "2025-11-02T01:00:00.0000000-05:00");
        Insert(12, "2025-11-02T01:00:01.0000000-05:00");
        await AssertOrderAsync(10, 11, 12);
        Assert.Equal([T.AddSeconds(-1), T, T.AddSeconds(1)], (await PagedAsync(2)).Times);
    }

    [Fact]
    public async Task EveryStoredFormatIsMixedByUtcThenId()
    {
        Insert(0, "2025-11-02T08:00:00.0000001+02:00");
        Insert(1, "2025-11-02T06:00:00.0000000Z");
        Insert(2, "2025-11-02T06:00:00.0000000");       // 没有时区标记按 UTC
        Insert(3, "2025-11-02T14:00:00.0000000+08:00"); // 与 1、2 同一时刻
        Insert(4, "2025-11-01T23:59:59.9999999-06:00");
        Insert(5, "2025-11-02T06:00:00.0000002Z");
        await AssertOrderAsync(4, 1, 2, 3, 0, 5);
    }

    [Fact]
    public async Task ManyShuffledOffsets_PageWithoutGapsOrRepeats_AndTheStoredTextIsUntouched()
    {
        var random = new Random(7);
        var rows = Enumerable.Range(0, 400).Select(i => (Value: i, Utc: T.AddTicks(random.Next(0, 60) * 3_000L * random.Next(1, 4)))).ToArray();
        var texts = rows.Select(r => random.Next(4) == 0 ? r.Utc.ToString("O") : WithOffset(r.Utc, random.Next(-24, 28) / 2.0)).ToArray();
        for (int i = 0; i < rows.Length; i++) Insert(rows[i].Value, texts[i]);

        var expected = rows.OrderBy(r => r.Utc).ThenBy(r => r.Value).ToArray();
        Assert.Equal(expected.Select(r => r.Value), await PlainAsync());
        foreach (var limit in new[] { 1, 7, 399, 400, 1000 })
        {
            var (values, times) = await PagedAsync(limit);
            Assert.Equal(expected.Select(r => r.Value), values);
            Assert.Equal(expected.Select(r => r.Utc), times);
        }
        var (from, to) = (T.AddTicks(30_000), T.AddTicks(200_000));
        var inRange = expected.Where(r => r.Utc >= from && r.Utc <= to).Select(r => r.Value).ToArray();
        Assert.NotEmpty(inRange);
        Assert.Equal(inRange, await PlainAsync(from, to));
        Assert.Equal(inRange, (await PagedAsync(7, from, to)).Values);

        using var connection = new SqliteConnection(_database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT timestamp FROM readings ORDER BY id";
        using var reader = command.ExecuteReader();
        var stored = new List<string>();
        while (reader.Read()) stored.Add(reader.GetString(0));
        Assert.Equal(texts, stored);
    }

    [Fact]
    public async Task CorrectedReadings_FollowTheOrderOfTheirOriginals()
    {
        Insert(10, "2025-11-02T01:59:59.0000000-04:00");
        Insert(11, "2025-11-02T01:00:00.0000000-05:00");
        var originals = await _storage.GetReadingsAsync(_session);
        await _storage.SaveCorrectedReadingsAsync(originals.Select(r => CorrectedReading.FromOriginal(r, [r.ChannelValues[0]], "v")));
        // 早期版本把读数的时间文本原样写进改正结果。
        Execute("UPDATE corrected_readings SET timestamp = (SELECT timestamp FROM readings WHERE id = original_reading_id)");
        Assert.Equal([10d, 11d], (await _storage.GetCorrectedReadingsAsync(_session, "v")).Select(r => r.CorrectedValues[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 旧库：带偏移的文本
    public async Task PagingOnAfterAnotherInstanceDeletedTheSession_Fails(bool offsets)
    {
        for (int i = 0; i < 3; i++) Insert(i, offsets ? WithOffset(T.AddSeconds(i), -4) : T.AddSeconds(i).ToString("O"));
        await _storage.EndSessionAsync(_session);
        var first = await _storage.GetReadingsPageAsync(_session, T, T.AddDays(1), null, 2);
        Assert.NotNull(first.Next);

        using (var other = new SqliteStorageService(_database, new DataBus())) await other.DeleteSessionAsync(_session);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _storage.GetReadingsPageAsync(_session, T, T.AddDays(1), first.Next, 2));
        Assert.Contains("删除", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _storage.GetReadingsPageAsync(_session, T, T.AddDays(1), null, 2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _storage.GetReadingsAsync(_session));
    }

    [Fact]
    public async Task RecoveredOldSession_EndsAtTheLatestInstantNotTheLargestText()
    {
        Insert(10, "2025-11-02T01:59:59.0000000-04:00");
        Insert(11, "2025-11-02T01:00:01.0000000-05:00");
        Execute("UPDATE sessions SET started_at = '2025-11-02T01:59:58.0000000-04:00'"); // 没有接收时间：由旧版本创建
        _storage.Dispose();
        _storage = new SqliteStorageService(_database, new DataBus());
        await _storage.RecoverSessionAsync(_session);
        Assert.Equal(T.AddSeconds(1), Assert.Single(await _storage.GetSessionsAsync()).EndedAtUtc);
    }

    [Fact]
    public async Task SessionsAndProfiles_AreListedNewestFirstByUtc()
    {
        var later = await StartAsync();
        Execute("UPDATE sessions SET started_at = '2025-11-02T01:59:59.0000000-04:00' WHERE id = $id", ("$id", _session));
        Execute("UPDATE sessions SET started_at = '2025-11-02T01:00:00.0000000-05:00' WHERE id = $id", ("$id", later));
        Assert.Equal([later, _session], (await _storage.GetSessionsAsync()).Select(s => s.Id));

        var repository = new SqliteCalibrationRepository(_database);
        foreach (var id in new[] { "early", "late" })
        {
            await repository.SaveOrthogonalityProfileAsync(new OrthogonalityParams { Id = id, Name = id, Unit = "nT" });
            await repository.SaveCalibrationProfileAsync(new CalibrationParams { Id = id, Name = id });
        }
        foreach (var table in new[] { "orthogonality_profiles", "calibration_profiles" })
        {
            Execute($"UPDATE {table} SET created_at = '2025-11-02T01:59:59.0000000-04:00' WHERE id = 'early'");
            Execute($"UPDATE {table} SET created_at = '2025-11-02T01:00:00.0000000-05:00' WHERE id = 'late'");
        }
        Assert.Equal(["late", "early"], (await repository.GetOrthogonalityProfilesAsync()).Select(p => p.Id));
        Assert.Equal(["late", "early"], (await repository.GetCalibrationProfilesAsync()).Select(p => p.Id));
    }
}
