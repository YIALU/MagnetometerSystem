using MagnetometerSystem.Core.Acquisition;
using System.IO;
using System.Text;
using Dapper;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>断开后尾批还没存完就打开历史回放：旧采集的停止事件不能中断回放曲线，回放期间不能新增原始行。</summary>
public class PlaybackDuringTailSaveTests
{
    [Fact]
    public Task SlowTailWrite_DoesNotLetTheOldStopEventCutOffPlayback() => WpfTestHost.RunAsync(async () =>
    {
        await using var f = await Fixture.CreateAsync();
        await f.Connection.ConnectCommand.ExecuteAsync(null);
        string live = f.Sessions.ActiveSessionId!;
        // 外部连接占住写锁：尾批真实地停在 SQLite 写入重试中。
        var blocker = new SqliteConnection(f.Database.ConnectionString);
        await blocker.OpenAsync();
        var writeLock = blocker.BeginTransaction();
        f.Transport.Feed("1,2,3\n");
        var stopping = f.Connection.StopAcquisitionAsync();
        await WaitAsync(() => f.Bus.CurrentConnection == null);
        Assert.False(stopping.IsCompleted);

        await f.AssertPlaybackIsNotCutOffAsync(async () =>
        {
            writeLock.Rollback();
            await blocker.DisposeAsync();
            await stopping.WaitAsync(TimeSpan.FromSeconds(15));
        });

        Assert.Equal(1, Assert.Single(await f.Storage.GetReadingsAsync(live)).ChannelValues[0]);
    });

    [Fact]
    public Task FailedTailWriteAndRetry_DoesNotLetTheOldStopEventCutOffPlayback() => WpfTestHost.RunAsync(async () =>
    {
        await using var f = await Fixture.CreateAsync();
        await f.Connection.ConnectCommand.ExecuteAsync(null);
        string live = f.Sessions.ActiveSessionId!;
        await f.ExecuteAsync("CREATE TRIGGER fail_tail BEFORE INSERT ON readings BEGIN SELECT RAISE(FAIL, 'disk failure'); END;");
        f.Transport.Feed("1,2,3\n");
        await WaitAsync(() => f.Bus.CurrentConnection == null && f.Sessions.StorageError != null);
        await Assert.ThrowsAsync<IOException>(() => f.Connection.StopAcquisitionAsync());

        await f.AssertPlaybackIsNotCutOffAsync(async () =>
        {
            await f.ExecuteAsync("DROP TRIGGER fail_tail;");
            await f.Sessions.RetryStorageCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(10));
        });

        Assert.Equal(1, Assert.Single(await f.Storage.GetReadingsAsync(live)).ChannelValues[0]);
    });

    [Fact]
    public Task NormalDisconnect_AllowsPlaybackImmediately() => WpfTestHost.RunAsync(async () =>
    {
        await using var f = await Fixture.CreateAsync();
        await f.Connection.ConnectCommand.ExecuteAsync(null);
        f.Chart.DownsampleTargetCount = 1; // 显示设置无效也不能减少原始保存
        f.Transport.Feed("1,2,3\n4,5,6\n7,8,9\n");
        string live = f.Sessions.ActiveSessionId!;
        await f.Connection.StopAcquisitionAsync();
        await WpfTestHost.PumpAsync();
        Assert.Equal([1d, 4, 7], (await f.Storage.GetReadingsAsync(live)).Select(r => r.ChannelValues[0]));

        await f.AssertPlaybackRunsWithoutNewRowsAsync();
    });

    /// <summary>回放中点“连接”，但会话创建失败：没有开始的采集不能停掉仍在进行的回放。</summary>
    [Fact]
    public Task FailedLivePreparation_DoesNotStopTheRunningPlayback() => WpfTestHost.RunAsync(async () =>
    {
        await using var f = await Fixture.CreateAsync(failStart: true);
        await f.StartPlaybackAsync();
        Assert.True(f.History.IsPlaying);

        await f.Connection.ConnectCommand.ExecuteAsync(null);
        await WpfTestHost.PumpAsync();

        Assert.False(f.Connection.IsConnected);
        Assert.True(!f.History.IsPlaying || f.ChartReceivesDisplayData(), "回放仍在进行，但曲线不再接收数据。");
        f.History.StopCommand.Execute(null);
        Assert.True(f.History.PlayCommand.CanExecute(null));
    });

    private static async Task WaitAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), "等待超时");
            await Task.Delay(10);
        }
    }

    private sealed class FailingStart(IDataStorageService inner) : StorageDecorator(inner)
    {
        public override Task<string> StartSessionAsync(string name, SensorConfig sensorConfig, ConnectionConfig connectionConfig) =>
            throw new IOException("不能创建会话");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private string _path = "";
        private string _historyId = "";
        public DataBus Bus { get; } = new();
        public DatabaseInitializer Database { get; private set; } = null!;
        public SqliteStorageService Storage { get; private set; } = null!;
        public SessionListViewModel Sessions { get; private set; } = null!;
        public ConnectionViewModel Connection { get; private set; } = null!;
        public HistoryPlaybackViewModel History { get; private set; } = null!;
        public RealtimeChartViewModel Chart { get; private set; } = null!;
        public FakeConnection Transport { get; } = new();

        public static async Task<Fixture> CreateAsync(bool failStart = false)
        {
            var f = new Fixture { _path = Path.Combine(Path.GetTempPath(), $"tail-playback-{Guid.NewGuid():N}.db") };
            f.Database = new DatabaseInitializer(f._path);
            await f.Database.InitializeAsync();
            f.Storage = new SqliteStorageService(f.Database, f.Bus);
            f._historyId = await f.Storage.StartSessionAsync("history", new SensorConfig
            {
                Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["H"], ChannelUnitsOverride = ["nT"],
            }, new ConnectionConfig());
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            await f.Storage.SaveReadingsAsync(Enumerable.Range(0, 3).Select(i => new MagnetometerReading
            { SessionId = f._historyId, Timestamp = start.AddSeconds(i), ChannelValues = [100 + i] }).ToArray());
            await f.Storage.EndSessionAsync(f._historyId);

            // 与正式程序相同的订阅顺序：会话保存先于回放和图表。
            var corrector = new OrthogonalityCorrector();
            var profiles = new SqliteCalibrationRepository(f.Database);
            IDataStorageService liveStorage = failStart ? new FailingStart(f.Storage) : f.Storage;
            var engine = new AcquisitionEngine(f.Bus, liveStorage);
            f.Sessions = new SessionListViewModel(liveStorage, new CsvExporter(f.Storage), engine, corrector, profiles);
            f.Connection = new ConnectionViewModel(new Factory(f.Transport), engine, profiles);
            f.Chart = new RealtimeChartViewModel(f.Bus);
            f.History = new HistoryPlaybackViewModel(f.Storage, f.Bus, corrector, profiles) { PlaybackSpeed = 0.001 };
            await f.History.LoadSessionByIdAsync(f._historyId);
            return f;
        }

        public Task StartPlaybackAsync() => History.PlayCommand.ExecuteAsync(null);

        public async Task ExecuteAsync(string sql)
        {
            using var conn = new SqliteConnection(Database.ConnectionString);
            await conn.ExecuteAsync(sql);
        }

        private async Task<long> RowsAsync()
        {
            using var conn = new SqliteConnection(Database.ConnectionString);
            return await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM readings");
        }

        public bool ChartReceivesDisplayData()
        {
            Chart.RefreshPlot();
            var before = Chart.DataPointCount;
            Bus.PublishProcessedReading(new MagnetometerReading { Timestamp = DateTime.UtcNow, ChannelValues = [1] });
            Chart.RefreshPlot();
            return Chart.DataPointCount == before + 1;
        }

        /// <summary>尾批未完成时尝试回放，再放行尾批。回放若已开始就必须继续出图，且期间没有新的原始行。</summary>
        public async Task AssertPlaybackIsNotCutOffAsync(Func<Task> finishTail)
        {
            var rows = await RowsAsync();
            await StartPlaybackAsync();
            bool startedDuringTail = History.IsPlaying;
            bool offeredDuringTail = History.PlayCommand.CanExecute(null);
            string message = History.StatusMessage;
            History.SeekTo(0.5);
            startedDuringTail |= Bus.IsPlaybackMode;

            await finishTail();
            await WpfTestHost.PumpAsync();

            Assert.True(!startedDuringTail || ChartReceivesDisplayData(), "旧采集的停止事件中断了新回放：回放状态仍在，曲线不再接收数据。");
            Assert.True(!startedDuringTail || await RowsAsync() == rows, "回放期间新增了原始行。");
            Assert.False(startedDuringTail);
            Assert.False(offeredDuringTail);
            Assert.Contains("保存", message);
            Assert.Null(Sessions.ActiveSessionId);
            await AssertPlaybackRunsWithoutNewRowsAsync();
        }

        /// <summary>收尾完成后可以回放，曲线正常接收，数据库不变。</summary>
        public async Task AssertPlaybackRunsWithoutNewRowsAsync()
        {
            var rows = await RowsAsync();
            Assert.True(History.PlayCommand.CanExecute(null));
            await StartPlaybackAsync();
            await WpfTestHost.PumpAsync();
            Assert.True(History.IsPlaying);
            Assert.True(ChartReceivesDisplayData());
            History.StopCommand.Execute(null);
            await Task.Delay(300); // 超过保存定时器的间隔
            Assert.Equal(rows, await RowsAsync());
            Assert.Equal(3, (await Storage.GetReadingsAsync(_historyId)).Count);
        }

        public async ValueTask DisposeAsync()
        {
            await ExecuteAsync("DROP TRIGGER IF EXISTS fail_tail;");
            await Sessions.RetryStorageCommand.ExecuteAsync(null);
            await Connection.StopAcquisitionAsync();
            History.Dispose();
            Chart.Dispose();
            Storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
        }
    }

    private sealed class Factory(FakeConnection transport) : IConnectionFactory
    {
        public IDeviceConnection Create(ConnectionConfig config) => transport;
    }

    private sealed class FakeConnection : IDeviceConnection
    {
        public event EventHandler<byte[]>? DataReceived;
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged;
        public bool IsConnected { get; private set; }
        public ConnectionConfig Config { get; } = new();
        public Task ConnectAsync(CancellationToken ct = default) { IsConnected = true; ConnectionStateChanged?.Invoke(this, true); return Task.CompletedTask; }
        public Task DisconnectAsync() { IsConnected = false; ConnectionStateChanged?.Invoke(this, false); return Task.CompletedTask; }
        public Task SendAsync(byte[] data, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Feed(string text) => DataReceived?.Invoke(this, Encoding.ASCII.GetBytes(text));
    }
}
