using System.Diagnostics;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>
/// 无法识别的时间文本（只可能来自外部改动或损坏）：普通查询、分页和导出都明确失败并指出是哪一条，不能少几条还当成功；
/// 恢复会话只跳过它并记日志。续读位置和导出的读数只能用于自己的会话。
/// </summary>
public sealed class UnreadableTimestampTests : IAsyncLifetime
{
    private static readonly DateTime T = new(2025, 3, 1, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Min = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), Max = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
    private readonly string _directory = Directory.CreateTempSubdirectory("unreadable-time-").FullName;
    private DatabaseInitializer _database = null!;
    private SqliteStorageService _storage = null!;
    private string _session = "";

    public async Task InitializeAsync()
    {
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

    private Task<string> StartAsync() => _storage.StartSessionAsync("时间", new SensorConfig
    {
        Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
    }, new ConnectionConfig());

    private long Insert(int value, string timestamp, string? session = null)
    {
        using var connection = new SqliteConnection(_database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO readings (session_id, timestamp, data) VALUES ($s, $t, $d); SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$s", session ?? _session);
        command.Parameters.AddWithValue("$t", timestamp);
        command.Parameters.AddWithValue("$d", $$"""{"values":[{{value}}],"original":null,"isCalibrated":0,"isOrthoCorrected":0}""");
        return (long)command.ExecuteScalar()!;
    }

    private async Task<int[]> PagedAsync(DateTime from, DateTime to)
    {
        var values = new List<int>();
        ReadingPageCursor? cursor = null;
        do
        {
            var page = await _storage.GetReadingsPageAsync(_session, from, to, cursor, 2);
            values.AddRange(page.Readings.Select(r => (int)r.ChannelValues[0]));
            cursor = page.Next;
        } while (cursor != null);
        return values.ToArray();
    }

    [Theory]
    [InlineData("2025-02-30T06:00:00.0000000Z", false)]
    [InlineData("2025-02-30T06:00:00.0000000Z", true)]
    [InlineData("2025-02-30T06:00:00.0000000+00:00", true)]
    [InlineData("0000-01-01T00:00:00.0000000Z", false)] // 比最早的有效时间还小
    [InlineData("0000-01-01T00:00:00.0000000Z", true)]
    [InlineData("不是时间", true)]
    public async Task EveryReadFailsAndNamesTheReading(string text, bool withOldFormat)
    {
        Insert(1, withOldFormat ? "2025-02-28T05:00:00.0000000+00:00" : "2025-02-28T05:00:00.0000000Z");
        var bad = Insert(999, text);
        Insert(2, T.ToString("O"));
        Insert(3, T.AddSeconds(1).ToString("O"));
        var csv = Path.Combine(_directory, "bad.csv");

        foreach (var read in new Func<Task>[]
        {
            () => _storage.GetReadingsAsync(_session),
            () => _storage.GetReadingsAsync(_session, Min, Max),
            () => PagedAsync(Min, Max),
            () => new CsvExporter(_storage).ExportAsync(_session, csv, new ExportOptions()),
        })
        {
            var error = await Assert.ThrowsAsync<FormatException>(read);
            Assert.Contains(_session, error.Message);
            Assert.Contains($"第 {bad} 号", error.Message);
            Assert.Contains(text, error.Message);
        }
        Assert.False(File.Exists(csv));
    }

    /// <summary>格式与当前相同、只是日期无效的文本能按文本判断在不在所选区间内；完全认不出的不能，任何区间都失败。</summary>
    [Theory]
    [InlineData("2025-02-30T06:00:00.0000000Z", false)]
    [InlineData("不是时间", true)]
    public async Task ARangeThatDoesNotIncludeTheReading(string text, bool fails)
    {
        Insert(1, "2025-02-28T05:00:00.0000000+00:00");
        Insert(999, text);
        Insert(2, T.ToString("O"));
        Insert(3, T.AddSeconds(1).ToString("O"));
        if (fails)
        {
            await Assert.ThrowsAsync<FormatException>(() => _storage.GetReadingsAsync(_session, T, Max));
            await Assert.ThrowsAsync<FormatException>(() => PagedAsync(T, Max));
        }
        else
        {
            Assert.Equal([2, 3], (await _storage.GetReadingsAsync(_session, T, Max)).Select(r => (int)r.ChannelValues[0]));
            Assert.Equal([2, 3], await PagedAsync(T, Max));
        }
    }

    private sealed class Log : TraceListener
    {
        private readonly List<string> _lines = [];
        public string[] Lines { get { lock (_lines) return _lines.ToArray(); } }
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { lock (_lines) _lines.Add(message ?? ""); }
    }

    [Theory]
    [InlineData("2025-03-32T06:00:00.0000000Z")]      // 文本最大
    [InlineData("2025-03-32T06:00:00.0000000-05:00")]
    [InlineData("不是时间")]
    public async Task RecoverySkipsTheReadingAndLogsIt(string text)
    {
        Insert(1, "2025-03-01T01:00:00.0000000-05:00");
        Insert(2, T.AddSeconds(5).ToString("O"));
        var bad = Insert(999, text);
        using (var connection = new SqliteConnection(_database.ConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE sessions SET started_at = '2025-03-01T06:00:00.0000000Z'";
            command.ExecuteNonQuery();
        }
        _storage.Dispose();
        _storage = new SqliteStorageService(_database, new DataBus());
        using var log = new Log();
        Trace.Listeners.Add(log);
        try { Assert.Equal(3, (await _storage.RecoverSessionAsync(_session)).ActualReadings); }
        finally { Trace.Listeners.Remove(log); }

        Assert.Equal(T.AddSeconds(5), Assert.Single(await _storage.GetSessionsAsync()).EndedAtUtc);
        Assert.Contains(log.Lines, line => line.Contains(_session) && line.Contains($"第 {bad} 号"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 旧库：带偏移的文本
    public async Task ACursorOnlyContinuesItsOwnSessionAndRange(bool offsets)
    {
        for (int i = 0; i < 4; i++) Insert(i, offsets ? new DateTimeOffset(T.AddSeconds(i)).ToOffset(TimeSpan.FromHours(-5)).ToString("O") : T.AddSeconds(i).ToString("O"));
        var other = await StartAsync();
        var first = await _storage.GetReadingsPageAsync(_session, T, T.AddDays(1), null, 2);

        await Assert.ThrowsAsync<ArgumentException>(() => _storage.GetReadingsPageAsync(other, T, T.AddDays(1), first.Next, 2));
        await Assert.ThrowsAsync<ArgumentException>(() => _storage.GetReadingsPageAsync(_session, T, T.AddDays(2), first.Next, 2));
        await Assert.ThrowsAsync<ArgumentException>(() => _storage.GetReadingsPageAsync(_session, T.AddSeconds(3), T.AddDays(1), first.Next, 2));
        Assert.Equal([2, 3], (await _storage.GetReadingsPageAsync(_session, T, T.AddDays(1), first.Next, 2)).Readings.Select(r => (int)r.ChannelValues[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReadingLimitCoversAllPagesAndCancellationIsHonoured(bool offsets)
    {
        for (int i = 0; i < 4; i++) Insert(i, offsets ? new DateTimeOffset(T.AddSeconds(i)).ToOffset(TimeSpan.FromHours(-5)).ToString("O") : T.AddSeconds(i).ToString("O"));
        async Task<int> CountAsync(long max)
        {
            int count = 0;
            ReadingPageCursor? cursor = null;
            do
            {
                var page = await _storage.GetReadingsPageAsync(_session, Min, Max, cursor, 2, max);
                count += page.Readings.Count;
                cursor = page.Next;
            } while (cursor != null);
            return count;
        }
        Assert.Equal(4, await CountAsync(4));
        await Assert.ThrowsAsync<ReadingLimitExceededException>(() => CountAsync(3));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _storage.GetReadingsPageAsync(_session, Min, Max, null, 2, ct: cancelled.Token));
        Assert.Equal(4, await CountAsync(long.MaxValue)); // 连接照常可用
    }

    /// <summary>有接收记录的会话不检查时间格式：写入的时间不论原来是哪种 Kind，都存成当前格式。</summary>
    [Fact]
    public async Task ASessionWithAReceiptOnlyHoldsTheCurrentFormat()
    {
        await _storage.SaveReadingsAsync(new[] { DateTimeKind.Utc, DateTimeKind.Local, DateTimeKind.Unspecified }.Select(kind => new MagnetometerReading
        {
            SessionId = _session, Timestamp = DateTime.SpecifyKind(T, kind), SensorType = SensorType.Generic, ChannelValues = [1]
        }));
        using var connection = new SqliteConnection(_database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM session_receipts WHERE session_id = $s) || ',' || COUNT(*) FROM readings
            WHERE session_id = $s AND timestamp GLOB '????-??-??T??:??:??.???????Z'
            """;
        command.Parameters.AddWithValue("$s", _session);
        Assert.Equal("1,3", command.ExecuteScalar());
    }

    [Fact]
    public async Task ExportRefusesReadingsOfAnotherSession()
    {
        Insert(1, T.ToString("O"));
        var other = await StartAsync();
        Insert(2, T.ToString("O"), other);
        var readings = (await _storage.GetReadingsAsync(_session)).Concat(await _storage.GetReadingsAsync(other)).ToArray();
        var csv = Path.Combine(_directory, "mixed.csv");

        await Assert.ThrowsAsync<ArgumentException>(() => new CsvExporter(_storage).ExportAsync(_session, csv, new ExportOptions { Readings = readings }));
        Assert.False(File.Exists(csv));
    }
}
