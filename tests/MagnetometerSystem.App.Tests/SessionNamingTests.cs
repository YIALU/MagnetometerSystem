using MagnetometerSystem.Core.Acquisition;
using System.IO;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>会话默认名带协议名和开始时间；导出文件名沿用会话名。</summary>
public class SessionNamingTests
{
    [Fact]
    public Task NewSessionIsNamedAfterProtocolAndStartTime() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"naming_{Guid.NewGuid():N}.db");
        var db = new DatabaseInitializer(path);
        await db.InitializeAsync();
        var bus = new DataBus();
        var storage = new SqliteStorageService(db, bus);
        try
        {
            var repo = new SqliteCalibrationRepository(db);
            var sessions = new SessionListViewModel(storage, new CsvExporter(storage), new AcquisitionEngine(bus, storage), new OrthogonalityCorrector(), repo);
            var before = DateTime.Now.AddSeconds(-1);
            // 与连接页相同：ProtocolType 取自当前协议名。
            await bus.PublishAcquisitionStartingAsync(new SensorConfig
            {
                Type = SensorType.Generic, SampleRate = 10, ChannelCountOverride = 3,
                ChannelNamesOverride = ["X", "Y", "Z"], ChannelUnitsOverride = ["nT", "nT", "nT"],
                ProtocolType = "磁梯度数采卡-pt (仅磁场6通道)",
            }, new ConnectionConfig());
            await bus.PublishAcquisitionStoppingAsync();
            bus.PublishAcquisitionStopped();

            var session = Assert.Single(await storage.GetSessionsAsync());
            Assert.StartsWith("磁梯度数采卡-pt (仅磁场6通道) ", session.Name);
            var time = DateTime.ParseExact(session.Name[^19..], "yyyy-MM-dd HH:mm:ss", null);
            Assert.InRange(time, before, DateTime.Now.AddSeconds(1));
        }
        finally
        {
            storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(path + suffix)) File.Delete(path + suffix);
        }
    });

    [Fact]
    public Task EditingNotesWhileTheNewNameIsStillBeingSaved_KeepsBoth() => WpfTestHost.RunAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"naming_{Guid.NewGuid():N}.db");
        var db = new DatabaseInitializer(path);
        await db.InitializeAsync();
        var storage = new SqliteStorageService(db, new DataBus());
        try
        {
            await storage.StartSessionAsync("原名称", new SensorConfig
            {
                Type = SensorType.Generic, ChannelCountOverride = 1, ChannelNamesOverride = ["A"], ChannelUnitsOverride = ["nT"]
            }, new ConnectionConfig());
            var slow = new SlowFirstUpdate(storage); var dialogs = new FakeDialogService { TextAnswer = "新名称" };
            var sessions = new SessionListViewModel(slow, new CsvExporter(slow), new AcquisitionEngine(new DataBus(), slow), new OrthogonalityCorrector(),
                new SqliteCalibrationRepository(db), dialogs);
            await sessions.EnsureLoadedAsync();

            var renaming = sessions.RenameSessionCommand.ExecuteAsync(sessions.Sessions.Single());
            await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await sessions.RefreshSessionsCommand.ExecuteAsync(null); // 等待期间列表换成了新读取的对象，仍是原名称
            dialogs.TextAnswer = "新备注";
            var editing = sessions.EditNotesCommand.ExecuteAsync(sessions.Sessions.Single());
            var exiting = sessions.WaitForEditsAsync(); // 此时退出软件，要等两项都写完
            Assert.False(exiting.IsCompleted);
            slow.Release.SetResult();
            await exiting;
            var stored = Assert.Single(await storage.GetSessionsAsync());
            Assert.Equal(("新名称", "新备注"), (stored.Name, stored.Notes));
            await Task.WhenAll(renaming, editing);
            Assert.Empty(dialogs.Notifications);
            var shown = Assert.Single(sessions.Sessions);
            Assert.Equal(("新名称", "新备注"), (shown.Name, shown.Notes));
        }
        finally
        {
            storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(path + suffix)) File.Delete(path + suffix);
        }
    });

    private sealed class SlowFirstUpdate(IDataStorageService inner) : StorageDecorator(inner)
    {
        private int _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task UpdateSessionAsync(string sessionId, string name, string? notes)
        {
            if (Interlocked.Increment(ref _calls) == 1) { Entered.SetResult(); await Release.Task; }
            await base.UpdateSessionAsync(sessionId, name, notes);
        }
    }

    [Theory]
    [InlineData(null, "采集 2026-10-08 09:30:15")]
    [InlineData("  ", "采集 2026-10-08 09:30:15")]
    [InlineData(" 三轴 ASCII (逗号分隔) ", "三轴 ASCII (逗号分隔) 2026-10-08 09:30:15")]
    public void DefaultSessionName_UsesProtocolOrFallback(string? protocol, string expected) =>
        Assert.Equal(expected, AcquisitionEngine.DefaultSessionName(protocol, new DateTime(2026, 10, 8, 9, 30, 15)));

    [Theory]
    [InlineData("三轴 ASCII (逗号分隔) 2026-10-08 09:30:15", null, "三轴_ASCII_(逗号分隔)_2026-10-08_09-30-15.csv")]
    [InlineData("三轴 ASCII (逗号分隔) 2026-10-08 09:30:15", "室外 第2次", "三轴_ASCII_(逗号分隔)_2026-10-08_09-30-15_室外_第2次.csv")]
    [InlineData("测试/甲", null, "测试甲_2026-10-08_09-30-15.csv")]   // 改过名：补上开始时间
    [InlineData("", null, "2026-10-08_09-30-15.csv")]
    public void DefaultExportFileName_FollowsSessionNameAndKeepsTime(string name, string? notes, string expected) =>
        Assert.Equal(expected, SessionListViewModel.DefaultExportFileName(new SessionInfo
        {
            Name = name, Notes = notes, StartedAt = new DateTime(2026, 10, 8, 9, 30, 15),
        }));
}
