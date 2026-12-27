using MagnetometerSystem.Core.Acquisition;
using System.IO;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Tests;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>采集期间调电脑时钟：会话列表记下的停收时间，以及由读数触发的保存节流。</summary>
public class SessionClockChangeTests
{
    [Theory]
    [InlineData(ClockJumps.None, ClockJumps.None, 1200)]
    [InlineData(ClockJumps.SmallSync, ClockJumps.None, 1199)] // 对时一秒以内：停收时的电脑时间，与以前相同
    [InlineData(ClockJumps.Back, ClockJumps.None, 1200)]
    [InlineData(ClockJumps.Forward, ClockJumps.None, 1200)]
    [InlineData(ClockJumps.None, ClockJumps.Back, 1200)]      // 停收之后、保存完成之前调时钟
    [InlineData(ClockJumps.None, ClockJumps.Forward, 1200)]
    public Task SessionLastsAsLongAsItWasRecording(int whileRecording, int whileSaving, int expectedSeconds) => RunAsync(async (bus, sessions, storage, clock) =>
    {
        var started = clock.UtcNow;
        await StartAsync(bus);
        Publish(bus);
        clock.Advance(TimeSpan.FromMinutes(10));
        clock.Jump(TimeSpan.FromSeconds(whileRecording));
        clock.Advance(TimeSpan.FromMinutes(10));
        storage.BeforeEnd = () => { clock.Jump(TimeSpan.FromSeconds(whileSaving)); clock.Advance(TimeSpan.FromMinutes(5)); };
        await bus.PublishAcquisitionStoppingAsync();

        var session = Assert.Single(await storage.GetSessionsAsync());
        Assert.Equal(started, session.StartedAtUtc);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), session.Duration);
        Assert.Equal(1, session.TotalReadings);
    });

    [Theory]
    [InlineData(ClockJumps.None)]
    [InlineData(ClockJumps.SmallSync)]
    [InlineData(ClockJumps.Back)]
    [InlineData(ClockJumps.Forward)]
    public Task ReadingsKeepTriggeringSavesAfterTheClockIsChanged(int jumpSeconds) => RunAsync(async (bus, sessions, storage, clock) =>
    {
        await StartAsync(bus);
        Publish(bus);
        clock.Jump(TimeSpan.FromSeconds(jumpSeconds));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var before = storage.SavedByReading;
        Publish(bus); // 满 0.2 秒：由这条读数直接提交，不等定时器
        Assert.Equal(before + 1, storage.SavedByReading);
        await bus.PublishAcquisitionStoppingAsync();
        Assert.Equal(2, Assert.Single(await storage.GetSessionsAsync()).TotalReadings);
    });

    private static Task StartAsync(DataBus bus) => bus.PublishAcquisitionStartingAsync(new SensorConfig
    { Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"] });

    private static void Publish(DataBus bus) =>
        bus.PublishReading(new MagnetometerReading { Timestamp = bus.Clock.Now, SensorType = SensorType.Generic, ChannelValues = [1] });

    private static Task RunAsync(Func<DataBus, SessionListViewModel, ObservedStorage, ManualClock, Task> test) => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"session-clock-{Guid.NewGuid():N}.db");
        var database = new DatabaseInitializer(path); await database.InitializeAsync();
        var clock = new ManualClock(); var bus = new DataBus { Clock = new AcquisitionClock(clock) };
        using var inner = new SqliteStorageService(database, bus, StorageBusyLimits.Default);
        var storage = new ObservedStorage(inner);
        try
        {
            var sessions = new SessionListViewModel(storage, new CsvExporter(storage), new AcquisitionEngine(bus, storage, clock), new OrthogonalityCorrector(), new SqliteCalibrationRepository(database));
            await test(bus, sessions, storage, clock);
        }
        finally
        {
            inner.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    });

    private sealed class ObservedStorage(SqliteStorageService inner) : StorageDecorator(inner)
    {
        private readonly int _testThread = Environment.CurrentManagedThreadId;
        public Action? BeforeEnd { get; set; }
        /// <summary>由发布读数的线程直接提交的次数，不含后台定时器的提交。</summary>
        public int SavedByReading { get; private set; }

        public override Task SaveReadingsAsync(IEnumerable<MagnetometerReading> readings)
        {
            if (Environment.CurrentManagedThreadId == _testThread) SavedByReading++;
            return base.SaveReadingsAsync(readings);
        }

        public override Task EndSessionAsync(string sessionId, DateTime? stoppedAtUtc = null)
        {
            BeforeEnd?.Invoke();
            return base.EndSessionAsync(sessionId, stoppedAtUtc);
        }
    }
}
