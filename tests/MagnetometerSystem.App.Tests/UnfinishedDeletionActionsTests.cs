using MagnetometerSystem.Core.Acquisition;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.App.Views.Dialogs;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>
/// 会话在“正常 / 正在被另一窗口删除 / 删除未完成”时，数据页、分析页、校正页各入口是否可用。
/// 本窗口正在删除的情形见 <see cref="SessionDeletionWorkflowTests"/>。
/// </summary>
public class UnfinishedDeletionActionsTests
{
    public enum State { Normal, DeletingElsewhere, Unfinished }

    public static TheoryData<string> Entries => new()
        { "重命名", "编辑备注", "导出", "数据页导出", "导出改正结果", "生成校正数据", "数据页回放", "会话回放" };

    public static TheoryData<string, State> StaleCases
    {
        get
        {
            var data = new TheoryData<string, State>();
            foreach (var row in Entries)
                foreach (var state in new[] { State.DeletingElsewhere, State.Unfinished })
                    data.Add((string)row[0], state);
            return data;
        }
    }

    [Theory]
    [InlineData(State.Normal)]
    [InlineData(State.DeletingElsewhere)]
    [InlineData(State.Unfinished)]
    public Task EveryEntryPointFollowsTheSessionState(State state) => RunAsync(async f =>
    {
        f.Set(state);
        await f.SelectAsync();
        var session = f.Sessions.SelectedSession!;
        await f.Playback.RefreshSessionsCommand.ExecuteAsync(null);
        var analysis = new AnalysisViewModel(f.Storage);
        await analysis.RefreshSessionsCommand.ExecuteAsync(null);

        var available = new Dictionary<string, bool>
        {
            ["重命名"] = f.Sessions.RenameSessionCommand.CanExecute(session),
            ["编辑备注"] = f.Sessions.EditNotesCommand.CanExecute(session),
            ["导出"] = f.Sessions.ExportSessionCommand.CanExecute(session),
            ["数据页导出"] = f.Page.ExportSessionCommand.CanExecute(null),
            ["生成校正数据"] = f.Sessions.ApplyBatchCorrectionCommand.CanExecute(session),
            ["刷新改正版本"] = f.Sessions.RefreshCorrectionVersionsCommand.CanExecute(null),
            ["数据页回放"] = f.Page.OpenSelectedPlaybackCommand.CanExecute(null),
            ["会话回放"] = f.Sessions.PlaybackSessionCommand.CanExecute(session),
            ["回放页的会话列表"] = f.Playback.AvailableSessions.Any(s => s.Id == f.Id),
            ["分析页的会话列表"] = analysis.Sessions.Any(s => s.Id == f.Id),
        };
        var wrong = available.Where(a => a.Value != (state == State.Normal)).Select(a => a.Key);
        Assert.Empty(wrong);
        Assert.True(f.Sessions.DeleteSessionCommand.CanExecute(session));
        Assert.Equal(state switch
        {
            State.Normal => "",
            State.DeletingElsewhere => "该会话正在删除，不能回放、导出或修改。",
            _ => "上次没有删完，剩余数据不完整，不能回放、导出或修改。请再次点“删除”。",
        }, f.Page.PlaybackBlockedReason);
    });

    [Theory]
    [MemberData(nameof(Entries))]
    public Task NormalSession_EntryStillOpens(string entry) => RunAsync(async f =>
    {
        await f.SelectAsync();
        await f.InvokeAsync(entry);
        Assert.NotEmpty(f.Opened());
    });

    /// <summary>列表是删除开始之前读取的：命令要自己检查，不能打开任何对话框，并把列表换成最新状态。</summary>
    [Theory]
    [MemberData(nameof(StaleCases))]
    public Task StaleList_CommandChecksBeforeOpeningAnything(string entry, State state) => RunAsync(async f =>
    {
        await f.SelectAsync();
        f.Set(state);
        Assert.False(f.Sessions.SelectedSession!.IsDeletionPending);

        await f.InvokeAsync(entry);

        Assert.Empty(f.Opened());
        Assert.Empty(f.Dialogs.Notifications);
        Assert.True(f.Sessions.SelectedSession!.IsDeletionPending);
        Assert.False(f.Page.ExportSessionCommand.CanExecute(null));
        Assert.NotEqual("", f.Page.PlaybackBlockedReason);
    });

    [Theory]
    [InlineData("重命名")]
    [InlineData("编辑备注")]
    public Task DeletionStartedWhileTyping_DoesNotOverwriteTheMark(string entry) => RunAsync(async f =>
    {
        await f.SelectAsync();
        f.Dialogs.TextAnswer = "新内容";
        f.Dialogs.BeforeAnswer = () => f.Set(State.Unfinished);

        await f.InvokeAsync(entry);

        var stored = Assert.Single(await f.Storage.GetSessionsAsync());
        Assert.Equal("历史（删除未完成）", stored.Name);
        Assert.Null(stored.Notes);
        Assert.True(f.Sessions.SelectedSession!.IsDeletionPending);
        Assert.Empty(f.Dialogs.Notifications); // 列表和详情已说明原因，不再弹窗
    });

    [Theory]
    [InlineData("重命名")]
    [InlineData("编辑备注")]
    public Task SaveFailure_IsReportedAndNothingChanges(string entry) => RunAsync(async f =>
    {
        await f.SelectAsync();
        f.Execute("CREATE TRIGGER fail_update BEFORE UPDATE ON sessions BEGIN SELECT RAISE(ABORT, '磁盘已满'); END");
        f.Dialogs.TextAnswer = "新内容";

        await f.InvokeAsync(entry);

        var message = Assert.Single(f.Dialogs.Notifications).Message;
        Assert.Contains("没有保存", message);
        Assert.Contains("磁盘已满", message);
        Assert.Equal("历史", f.Sessions.SelectedSession!.Name);
        Assert.Null(f.Sessions.SelectedSession.Notes);

        // 故障排除后可以再次保存，成功时不提示。
        f.Execute("DROP TRIGGER fail_update");
        await f.InvokeAsync(entry);
        Assert.Single(f.Dialogs.Notifications);
        var stored = Assert.Single(await f.Storage.GetSessionsAsync());
        Assert.Equal("新内容", entry == "重命名" ? stored.Name : stored.Notes);
    });

    [Theory]
    [InlineData("重命名")]
    [InlineData("编辑备注")]
    public Task SessionDeletedWhileTyping_IsReportedAsNotSaved(string entry) => RunAsync(async f =>
    {
        await f.SelectAsync();
        f.Dialogs.TextAnswer = "新内容";
        f.Dialogs.BeforeAnswer = () => f.Execute("DELETE FROM sessions");

        await f.InvokeAsync(entry);

        Assert.Contains("没有保存", Assert.Single(f.Dialogs.Notifications).Message);
        Assert.Empty(f.Sessions.Sessions);
    });

    [Fact]
    public Task DeletionStartedWhileConfirmingCorrection_DoesNotOpenTheFileDialog() => RunAsync(async f =>
    {
        await f.SelectAsync();
        f.Dialogs.BeforeAnswer = () => f.Set(State.Unfinished);
        await f.InvokeAsync("生成校正数据");
        Assert.Single(f.Dialogs.Confirmations);
        Assert.Empty(f.Dialogs.SaveFileRequests);
    });

    [Theory]
    [InlineData(State.Normal)]
    [InlineData(State.DeletingElsewhere)]
    [InlineData(State.Unfinished)]
    public Task SessionPicker_ListsOnlyUsableSessions(State state) => RunAsync(async f =>
    {
        f.Set(state);
        var picker = new SessionPickerDialog(f.Storage)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            picker.Show();
            await WpfTestHost.PumpAsync();
            Assert.Equal(state == State.Normal ? 1 : 0, picker.SessionsGrid.Items.Count);
            Assert.Equal(state == State.Normal ? "共 1 个会话" : "共 0 个会话，另有 1 个正在删除或没有删完，未列出", picker.StatusText.Text);
        }
        finally { picker.Close(); }
    });

    [Theory]
    [InlineData(State.Normal)]
    [InlineData(State.DeletingElsewhere)]
    [InlineData(State.Unfinished)]
    public Task CalibrationPage_KeepsItsSourceWhenTheSessionIsNotUsable(State state) => RunAsync(async f =>
    {
        f.Set(state);
        f.Dialogs.Session = Assert.Single(await f.Storage.GetSessionsAsync());
        var vm = new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(),
            new SqliteCalibrationRepository(f.Database), new DataBus(), f.Storage, f.Dialogs);
        try
        {
            var source = vm.DataSource;
            await vm.LoadFromSessionCommand.ExecuteAsync(null);
            if (state == State.Normal)
            {
                Assert.Equal(CalibrationDataSource.Session, vm.DataSource);
                Assert.Equal(3, vm.CollectedSampleCount);
                return;
            }
            Assert.Equal(source, vm.DataSource);
            Assert.Equal(0, vm.CollectedSampleCount);
            Assert.Contains(state == State.Unfinished ? "再次点“删除”" : "正在删除", vm.CollectionStatus);
        }
        finally { vm.Cleanup(); }
    });

    [Fact]
    public Task DataPage_DisablesButtonsAndExplains_AndFollowsTheSelection() => RunAsync(async f =>
    {
        var normal = await f.AddSessionAsync("正常");
        f.Set(State.Unfinished);
        var view = new DataPageView { DataContext = f.Page };
        var window = new Window { Content = view, Width = 1280, Height = 1100, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            f.Sessions.ExportSource = ExportDataSource.Corrected; // 显示改正版本的“刷新”
            await f.SelectAsync(normal);
            await ExpectAsync(usable: true);
            await f.SelectAsync(f.Id);
            await ExpectAsync(usable: false);
            f.Sessions.SelectedSession = f.Sessions.Sessions.Single(s => s.Id == normal);
            await ExpectAsync(usable: true);
            f.Sessions.SelectedSession = f.Sessions.Sessions.Single(s => s.Id == f.Id);
            await ExpectAsync(usable: false);

            f.Dialogs.ConfirmAnswer = true; // “删除”仍能继续删完
            await f.Sessions.DeleteSessionCommand.ExecuteAsync(f.Sessions.SelectedSession);
            Assert.Equal(normal, Assert.Single(await f.Storage.GetSessionsAsync()).Id);
        }
        finally { window.Close(); }

        async Task ExpectAsync(bool usable)
        {
            await WpfTestHost.PumpAsync(); window.UpdateLayout(); await WpfTestHost.PumpAsync();
            var buttons = Descendants<Button>(view).ToArray();
            foreach (var name in new[] { "重命名", "编辑备注", "回放", "导出 CSV…", "生成校正数据" })
                Assert.True(usable == Assert.Single(buttons, b => Equals(b.Content, name)).IsEnabled, name);
            Assert.Equal(usable, Assert.Single(buttons, b => b.Command == f.Sessions.RefreshCorrectionVersionsCommand).IsEnabled);
            Assert.True(Assert.Single(buttons, b => Equals(b.Content, "删除")).IsEnabled);
            Assert.Equal(usable ? 0 : 1, Descendants<TextBlock>(view).Count(t => t.IsVisible && t.Text.StartsWith("上次没有删完")));
        }
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static Task RunAsync(Func<Fixture, Task> test) => WpfTestHost.RunAsync(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("unfinished-delete-").FullName;
        var fixture = new Fixture(Path.Combine(directory, "readings.db"));
        try
        {
            await fixture.Database.InitializeAsync();
            fixture.Id = await fixture.AddSessionAsync("历史");
            await test(fixture);
        }
        finally
        {
            fixture.Dispose();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    });

    private sealed class Fixture : IDisposable
    {
        private readonly string _path;
        private FileStream? _otherWindowLock;

        public DatabaseInitializer Database { get; }
        public SqliteStorageService Storage { get; }
        public FakeDialogService Dialogs { get; } = new();
        public SessionListViewModel Sessions { get; }
        public HistoryPlaybackViewModel Playback { get; }
        public DataPageViewModel Page { get; }
        public string Id { get; set; } = "";

        public Fixture(string path)
        {
            _path = path;
            var bus = new DataBus();
            Database = new DatabaseInitializer(path);
            Storage = new SqliteStorageService(Database, bus);
            var repository = new SqliteCalibrationRepository(Database);
            Sessions = new SessionListViewModel(Storage, new CsvExporter(Storage), new AcquisitionEngine(bus, Storage), new OrthogonalityCorrector(), repository, Dialogs);
            Playback = new HistoryPlaybackViewModel(Storage, bus, new OrthogonalityCorrector(), repository);
            Page = new DataPageViewModel(Sessions, Playback, bus);
            Sessions.PlaybackRequested += id => _ = Page.OpenPlaybackAsync(id); // 与 MainViewModel 的接法相同
        }

        public async Task<string> AddSessionAsync(string name)
        {
            var id = await Storage.StartSessionAsync(name, new SensorConfig
            {
                Type = SensorType.Generic, SampleRate = 100, ChannelCountOverride = 3,
                ChannelNamesOverride = ["X", "Y", "Z"], ChannelUnitsOverride = ["nT", "nT", "nT"]
            }, new ConnectionConfig());
            var start = DateTime.UtcNow;
            await Storage.SaveReadingsAsync(Enumerable.Range(0, 3).Select(i => new MagnetometerReading
            { SessionId = id, Timestamp = start.AddMilliseconds(i), SensorType = SensorType.Generic, ChannelValues = [i, i + 1, i + 2] }));
            await Storage.EndSessionAsync(id);
            return id;
        }

        /// <summary>写入与真实删除相同的登记；“正在删除”时再像另一个窗口那样独占会话锁文件。</summary>
        public void Set(State state)
        {
            if (state == State.Normal) return;
            using var connection = new SqliteConnection($"Data Source={_path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO session_deletions (session_id, started_at) VALUES ($id, '2026-12-25T00:00:00.0000000Z');
                UPDATE sessions SET name = name || '（删除未完成）' WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$id", Id);
            command.ExecuteNonQuery();
            if (state != State.DeletingElsewhere) return;
            Directory.CreateDirectory(_path + ".locks");
            _otherWindowLock = new FileStream(Path.Combine(_path + ".locks", $"session-{Id}.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        public void Execute(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={_path};Foreign Keys=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public async Task SelectAsync(string? id = null)
        {
            await Sessions.RefreshSessionsCommand.ExecuteAsync(null);
            Sessions.SelectedSession = Sessions.Sessions.Single(s => s.Id == (id ?? Id));
        }

        /// <summary>直接执行命令，不经过按钮的可用状态。</summary>
        public async Task InvokeAsync(string entry)
        {
            var session = Sessions.SelectedSession!;
            switch (entry)
            {
                case "重命名": await Sessions.RenameSessionCommand.ExecuteAsync(session); break;
                case "编辑备注": await Sessions.EditNotesCommand.ExecuteAsync(session); break;
                case "导出": await Sessions.ExportSessionCommand.ExecuteAsync(session); break;
                case "数据页导出": await Page.ExportSessionCommand.ExecuteAsync(null); break;
                case "导出改正结果":
                    Sessions.ExportSource = ExportDataSource.Corrected;
                    await Page.ExportSessionCommand.ExecuteAsync(null);
                    break;
                case "生成校正数据":
                    Sessions.SelectedCorrectionProfile = new OrthogonalityParams { Name = "参数", Unit = "nT" };
                    Sessions.FirstCorrectionChannels = "0,1,2";
                    Dialogs.ConfirmAnswer = true;
                    await Sessions.ApplyBatchCorrectionCommand.ExecuteAsync(session);
                    break;
                case "数据页回放": await Page.OpenSelectedPlaybackCommand.ExecuteAsync(null); break;
                case "会话回放":
                    Sessions.PlaybackSessionCommand.Execute(session);
                    await WpfTestHost.PumpAsync();
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(entry), entry, null);
            }
        }

        /// <summary>命令打开过的窗口和页面。</summary>
        public string[] Opened() =>
        [
            .. Dialogs.TextRequests.Select(r => r.Title), .. Dialogs.Confirmations.Select(c => c.Title),
            .. Dialogs.SaveFileRequests.Select(r => r.Title), .. Page.IsPlaybackOpen ? new[] { "回放" } : [],
        ];

        public void Dispose()
        {
            Playback.Dispose();
            _otherWindowLock?.Dispose();
            Storage.Dispose();
        }
    }
}
