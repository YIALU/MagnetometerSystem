using System.IO;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>回放按 UTC 排序和计时；钟面时间只用于显示。时区由测试指定，与运行机器的时区无关。</summary>
public class PlaybackDaylightSavingTests
{
    /// <summary>按指定时区给出显示用的钟面时间，模拟程序运行在该时区的电脑上。</summary>
    private sealed class ZonedStorage(IDataStorageService inner, TimeZoneInfo zone, DateTime[] storedUtc) : StorageDecorator(inner)
    {
        public override async Task<IReadOnlyList<MagnetometerReading>> GetReadingsAsync(string sessionId, DateTime? startTime = null, DateTime? endTime = null)
        {
            var readings = await base.GetReadingsAsync(sessionId, startTime, endTime);
            for (int i = 0; i < readings.Count; i++) readings[i].Timestamp = TimeZoneInfo.ConvertTimeFromUtc(storedUtc[i], zone);
            return readings;
        }
    }

    [Theory]
    [InlineData("America/New_York", "2026-11-01T05:59:59Z", "01:59:59.000", "01:00:00.000")] // 回拨
    [InlineData("America/New_York", "2026-03-08T06:59:59Z", "01:59:59.000", "03:00:00.000")] // 夏令时开始
    [InlineData("Asia/Shanghai", "2026-11-01T05:59:59Z", "13:59:59.000", "14:00:00.000")]     // 无夏令时
    public Task TwoReadingsOneSecondApartReplayInOrder(string zoneId, string firstUtc, string firstClock, string secondClock) =>
        WpfTestHost.RunAsync(async () =>
        {
            var first = DateTime.Parse(firstUtc, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
            DateTime[] utc = [first, first.AddSeconds(1)];
            var path = Path.Combine(Path.GetTempPath(), $"playback_dst_{Guid.NewGuid():N}.db");
            var database = new DatabaseInitializer(path);
            await database.InitializeAsync();
            var bus = new DataBus();
            var storage = new SqliteStorageService(database, bus);
            try
            {
                var id = await storage.StartSessionAsync("dst", new SensorConfig
                {
                    Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["Bx"], ChannelUnitsOverride = ["nT"],
                }, new ConnectionConfig());
                await storage.SaveReadingsAsync(utc.Select((t, i) => new MagnetometerReading { SessionId = id, Timestamp = t, ChannelValues = [i + 1] }).ToArray());
                await storage.EndSessionAsync(id);
                using var vm = new HistoryPlaybackViewModel(new ZonedStorage(storage, TimeZoneInfo.FindSystemTimeZoneById(zoneId), utc),
                    bus, new OrthogonalityCorrector(), new SqliteCalibrationRepository(database));
                var displayed = new List<double>();
                bus.ProcessedReadingReceived += r => displayed.Add(r.ChannelValues[0]);

                await vm.LoadSessionByIdAsync(id);

                Assert.Equal("00:01.000", vm.TotalDuration);
                Assert.Equal(firstClock, vm.CurrentTime);
                vm.SeekTo(0);
                Assert.Equal("00:00.000", vm.ElapsedTime);
                vm.SeekTo(1);
                Assert.Equal("00:01.000", vm.ElapsedTime);
                Assert.Equal(secondClock, vm.CurrentTime);
                Assert.Equal([1d, 2d], displayed);

                // 实际播放：第二个点在 1 秒后发布，而不是立即或等一小时。
                displayed.Clear();
                vm.StopCommand.Execute(null);
                vm.PlaybackSpeed = 10;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bus.AcquisitionStopped += () => done.TrySetResult();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await vm.PlayCommand.ExecuteAsync(null);
                await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(clock.ElapsedMilliseconds >= 90, $"{clock.ElapsedMilliseconds} ms");
                Assert.Equal([1d, 2d], displayed);
            }
            finally
            {
                storage.Dispose();
                SqliteConnection.ClearAllPools();
                foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
            }
        });
}
