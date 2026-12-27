using MagnetometerSystem.Core.Acquisition;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

public class HistoryPlaybackViewModelTests
{
    [Fact]
    public Task HistoryPage_BindsEmbeddedChart_AndKeepsTemperatureOnItsOwnAxis() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using var vm = fixture.CreateViewModel();
            using var chart = new RealtimeChartViewModel(fixture.Bus);
            var sessions = new SessionListViewModel(fixture.Storage, new CsvExporter(fixture.Storage), new AcquisitionEngine(fixture.Bus, fixture.Storage),
                new OrthogonalityCorrector(), new SqliteCalibrationRepository(fixture.Database));
            var page = new DataPageViewModel(sessions, vm, fixture.Bus);
            // 回放在“数据”页内打开，与正式界面相同。
            var view = new DataPageView { DataContext = page };
            var window = new Window
            {
                Content = view, DataContext = new { RealtimeChartVM = chart }, Width = 1280, Height = 900,
                Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
            };
            var errors = new StringWriter();
            using var listener = new TextWriterTraceListener(errors);
            PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
            try
            {
                window.Show();
                await WpfTestHost.PumpAsync();
                await page.OpenPlaybackAsync(fixture.SessionId);
                Assert.True(page.IsPlaybackOpen);
                vm.SeekTo(0);
                await WpfTestHost.PumpAsync();
                chart.RefreshPlot();

                var chartView = FindVisualChild<RealtimeChartView>(view);
                Assert.NotNull(chartView);
                Assert.True(chart.HasChartRenderer);
                var plot = chartView.Renderer.SinglePlot.Plot;
                var lines = plot.GetPlottables().OfType<ScottPlot.Plottables.Scatter>().ToArray();
                Assert.Equal(4, lines.Length);
                var temperature = Assert.Single(lines.Where(line => line.LegendText.StartsWith("Temperature")));
                Assert.NotSame(plot.Axes.Left, temperature.Axes.YAxis);
                Assert.Equal("°C", temperature.Axes.YAxis.Label.Text);
                Assert.DoesNotContain("System.Windows.Data Error", errors.ToString());
            }
            finally
            {
                window.Close();
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
            }
        });

    /// <summary>不显式刷新，只靠曲线自己的定时器：每次定位和播放结束后，画面都停在对应的读数上。</summary>
    [Fact]
    public Task SeekingAndPlayingUpdateTheChartThroughItsOwnTimer() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using var vm = fixture.CreateViewModel();
            using var chart = new RealtimeChartViewModel(fixture.Bus);
            var view = new RealtimeChartView { DataContext = chart };
            var window = new Window
            {
                Content = view, Width = 900, Height = 600,
                Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
            };
            double[] Shown() => view.Renderer.SinglePlot.Plot.GetPlottables().OfType<ScottPlot.Plottables.Scatter>()
                .FirstOrDefault(line => line.LegendText.StartsWith("Bx"))?.Data.GetScatterPoints().Select(p => p.Y).ToArray() ?? [];
            async Task Expect(params double[] values)
            {
                for (var clock = Stopwatch.StartNew(); !Shown().SequenceEqual(values); await Task.Delay(10))
                    Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"应显示 {string.Join(",", values)}，实际 {string.Join(",", Shown())}");
            }
            try
            {
                window.Show();
                await WpfTestHost.PumpAsync();
                await vm.LoadSessionByIdAsync(fixture.SessionId);
                foreach (var (progress, value) in new[] { (1.0, 3.0), (0.0, 1.0), (0.5, 2.0), (0.0, 1.0) })
                {
                    vm.SeekTo(progress);
                    await Expect(value);
                    await Task.Delay(100);
                }
                await vm.PlayCommand.ExecuteAsync(null);
                await Expect(1, 2, 3);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task LoadAndSeek_PreserveProtocolChannelsAndUnits_WithoutPublishingRawOrWritingDatabase() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using var vm = fixture.CreateViewModel();
            await vm.LoadSessionByIdAsync(fixture.SessionId);
            SensorConfig? chartConfig = null;
            var displayed = new List<MagnetometerReading>();
            var rawCount = 0;
            fixture.Bus.AcquisitionStarted += config => chartConfig = config;
            fixture.Bus.ProcessedReadingReceived += displayed.Add;
            fixture.Bus.ReadingReceived += _ => rawCount++;
            // Changing the next selection must not reinterpret the already loaded data.
            vm.SelectedSession = new SessionInfo { Name = "not loaded", ChannelCount = 1, SampleRate = 1 };

            vm.SeekTo(1);

            Assert.NotNull(chartConfig);
            Assert.Equal(SensorType.Generic, chartConfig.Type);
            Assert.Equal(new[] { "Temperature", "Bx", "By", "Bz" }, chartConfig.ChannelNames);
            Assert.Equal(new[] { "°C", "nT", "nT", "nT" }, chartConfig.ChannelUnits);
            Assert.Equal(new double[] { 22, 3, 4, 5 }, Assert.Single(displayed).ChannelValues);
            Assert.Equal(0, rawCount);
            Assert.Equal(3, (await fixture.Storage.GetReadingsAsync(fixture.SessionId)).Count);
            Assert.Equal(3, Assert.Single(await fixture.Storage.GetSessionsAsync()).TotalReadings);
            Assert.Equal(PlaybackState.Paused, vm.State);
        });

    [Fact]
    public Task Correction_UsesExplicitIndices_LeavesTemperatureAndStoredOriginalsUnchanged() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using var vm = fixture.CreateViewModel();
            await vm.LoadSessionByIdAsync(fixture.SessionId);
            vm.IsOrthogonalityCorrectionEnabled = true;
            vm.FirstChannelIndices = "1,2,3";
            vm.SelectedOrthogonalityProfile = new OrthogonalityParams
            {
                Unit = "nT",
                CompensationMatrix = [2, 0, 0, 0, 2, 0, 0, 0, 2],
            };
            var displayed = new List<MagnetometerReading>();
            fixture.Bus.ProcessedReadingReceived += displayed.Add;

            vm.SeekTo(0);

            var reading = Assert.Single(displayed);
            Assert.Equal(new double[] { 20, 2, 4, 6 }, reading.ChannelValues);
            Assert.Equal(new double[] { 20, 1, 2, 3 }, reading.OriginalChannelValues);
            Assert.True(reading.IsOrthogonalityCorrected);
            var stored = await fixture.Storage.GetReadingsAsync(fixture.SessionId);
            Assert.Equal(new double[] { 20, 1, 2, 3 }, stored[0].ChannelValues);
            Assert.False(stored[0].IsOrthogonalityCorrected);
            Assert.False(await fixture.Storage.HasCorrectedReadingsAsync(fixture.SessionId));

            vm.FirstChannelIndices = "1,1,3";
            vm.SeekTo(0.5);
            Assert.Single(displayed);
            Assert.Contains("校正配置无效", vm.StatusMessage);

            vm.FirstChannelIndices = "0,1,2";
            vm.SeekTo(0.5);
            Assert.Single(displayed);
            Assert.Contains("相同的磁场单位", vm.StatusMessage);
        });

    [Fact]
    public Task Correction_RecomputesFromOriginals_AndRefusesProcessedOnlyReadings() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using var vm = fixture.CreateViewModel();
            async Task<List<MagnetometerReading>> SeekAsync(double[]? original)
            {
                var id = await fixture.Storage.StartSessionAsync("processed", new SensorConfig
                {
                    Type = SensorType.Generic, SampleRate = 10, ChannelCountOverride = 3,
                    ChannelNamesOverride = ["X", "Y", "Z"], ChannelUnitsOverride = ["nT", "nT", "nT"],
                }, new ConnectionConfig());
                await fixture.Storage.SaveReadingsAsync([new MagnetometerReading
                {
                    SessionId = id, Timestamp = DateTime.UtcNow, ChannelValues = [9, 20, 30],
                    OriginalChannelValues = original, IsOrthogonalityCorrected = true,
                }]);
                await fixture.Storage.EndSessionAsync(id);
                await vm.LoadSessionByIdAsync(id);
                vm.IsOrthogonalityCorrectionEnabled = true;
                vm.SelectedOrthogonalityProfile = new OrthogonalityParams { Unit = "nT", Offset = [1, 0, 0] };
                var displayed = new List<MagnetometerReading>();
                fixture.Bus.ProcessedReadingReceived += displayed.Add;
                vm.SeekTo(0);
                fixture.Bus.ProcessedReadingReceived -= displayed.Add;
                return displayed;
            }

            var reading = Assert.Single(await SeekAsync([10, 20, 30]));
            Assert.Equal(new double[] { 9, 20, 30 }, reading.ChannelValues);
            Assert.Equal(new double[] { 10, 20, 30 }, reading.OriginalChannelValues);

            Assert.Empty(await SeekAsync(null));
            Assert.Contains("1 条" + OrthogonalityCorrector.MissingOriginalDescription, vm.StatusMessage);
            Assert.False(fixture.Bus.IsPlaybackMode);
        });

    [Fact]
    public Task CurrentConnection_BlocksPlaybackAndSeek_EvenWhileDisconnectedForReconnect() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using var vm = fixture.CreateViewModel();
            await vm.LoadSessionByIdAsync(fixture.SessionId);
            await using var connection = new TcpDeviceConnection(new ConnectionConfig
            {
                Type = ConnectionType.Tcp, IpAddress = "127.0.0.1", Port = 12345,
            });
            fixture.Bus.PublishConnectionChanged(connection);
            var displayed = new List<MagnetometerReading>();
            var stopped = 0;
            fixture.Bus.ProcessedReadingReceived += displayed.Add;
            fixture.Bus.AcquisitionStopped += () => stopped++;

            Assert.False(connection.IsConnected);
            Assert.False(vm.PlayCommand.CanExecute(null));
            await vm.PlayCommand.ExecuteAsync(null);
            vm.SeekTo(0.5);
            vm.StopCommand.Execute(null);

            Assert.Empty(displayed);
            Assert.Equal(0, stopped);
            Assert.False(fixture.Bus.IsPlaybackMode);
            fixture.Bus.PublishConnectionChanged(null);
            Assert.True(vm.PlayCommand.CanExecute(null));
        });

    [Fact]
    public Task Playback_UsesRecordedTimeAtChosenSpeed_CompletesAndCanRestart() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using var vm = fixture.CreateViewModel();
            await vm.LoadSessionByIdAsync(fixture.SessionId);
            vm.PlaybackSpeed = 5;
            var displayed = new List<MagnetometerReading>();
            var rawCount = 0;
            var starts = 0;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Bus.ProcessedReadingReceived += displayed.Add;
            fixture.Bus.ReadingReceived += _ => rawCount++;
            fixture.Bus.AcquisitionStarted += _ => starts++;
            fixture.Bus.AcquisitionStopped += () => completion.TrySetResult();
            var clock = Stopwatch.StartNew();

            await vm.PlayCommand.ExecuteAsync(null);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The stored span is 1 second, while nominal SampleRate is deliberately 1000 Hz.
            // At 5x the last sample cannot be emitted after only a few nominal sample ticks.
            Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(180), clock.Elapsed.ToString());
            Assert.Equal(3, displayed.Count);
            Assert.Equal(PlaybackState.Completed, vm.State);
            Assert.Equal(1, vm.Progress);
            Assert.False(fixture.Bus.IsPlaybackMode);
            Assert.Equal(0, rawCount);

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await vm.PlayCommand.ExecuteAsync(null);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, starts);
            Assert.Equal(6, displayed.Count);
            Assert.False(fixture.Bus.IsPlaybackMode);
            Assert.Equal(3, (await fixture.Storage.GetReadingsAsync(fixture.SessionId)).Count);
        });

    [Fact]
    public Task StartingLiveAcquisition_ReleasesPlaybackWithoutStoppingTheNewAcquisition() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using var vm = fixture.CreateViewModel();
            await vm.LoadSessionByIdAsync(fixture.SessionId);
            vm.SeekTo(0.5);
            Assert.True(fixture.Bus.IsPlaybackMode);
            var stopped = 0;
            fixture.Bus.AcquisitionStopped += () => stopped++;

            await fixture.Bus.PublishAcquisitionStartingAsync(new SensorConfig());

            Assert.False(fixture.Bus.IsPlaybackMode);
            Assert.Equal(PlaybackState.Ready, vm.State);
            Assert.Equal(0, vm.CurrentIndex);
            Assert.Equal(0, stopped);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConnectingDuringPlayback_StopsPlaybackBeforeImmediateFirstFrameAndSavesOnlyLiveData(bool paused) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            var profiles = new SqliteCalibrationRepository(fixture.Database);
            var corrector = new OrthogonalityCorrector();
            var engine = new AcquisitionEngine(fixture.Bus, fixture.Storage);
            var sessions = new SessionListViewModel(fixture.Storage, new CsvExporter(fixture.Storage),
                engine, corrector, profiles);
            using var history = fixture.CreateViewModel();
            await history.LoadSessionByIdAsync(fixture.SessionId);
            var rawReadings = new List<MagnetometerReading>();
            var displayed = new List<MagnetometerReading>();
            fixture.Bus.ReadingReceived += rawReadings.Add;
            var liveReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Bus.ReadingReceived += _ => liveReady.TrySetResult();
            fixture.Bus.ProcessedReadingReceived += displayed.Add;
            history.SeekTo(0);
            history.PlaybackSpeed = 0.001; // Keep the recorded next point pending during connection preparation.
            await history.PlayCommand.ExecuteAsync(null);
            if (paused) history.PauseCommand.Execute(null);
            Assert.Equal(paused ? PlaybackState.Paused : PlaybackState.Playing, history.State);
            Assert.True(fixture.Bus.IsPlaybackMode);
            Assert.Equal(new double[] { 20, 1, 2, 3 }, Assert.Single(displayed).ChannelValues);
            Assert.Empty(rawReadings);

            var stopped = 0;
            fixture.Bus.AcquisitionStopped += () => stopped++;
            bool preparedBeforeFirstFrame = false;
            var transport = new ImmediateFirstFrameConnection(() =>
            {
                preparedBeforeFirstFrame = !fixture.Bus.IsPlaybackMode && history.State == PlaybackState.Ready
                    && sessions.ActiveSessionId != null && sessions.ActiveSessionId != fixture.SessionId
                    && stopped == 0;
            });
            var connection = new ConnectionViewModel(new ImmediateConnectionFactory(transport), engine, profiles)
            {
                SelectedConnectionType = ConnectionType.Tcp,
                ProtocolConfig = new ProtocolConfig
                {
                    FieldMappings = Enumerable.Range(0, 4).Select(i => new FieldMapping
                    { Name = $"Live{i}", Unit = "V", ChannelIndex = i, ByteOffset = i }).ToList(),
                },
            };
            try
            {
                await connection.ConnectCommand.ExecuteAsync(null);
                Assert.True(connection.IsConnected, connection.LastError);
                Assert.Equal(1, transport.ConnectCount);
                Assert.True(preparedBeforeFirstFrame);
                Assert.False(fixture.Bus.IsPlaybackMode);
                Assert.False(history.IsPlaying);
                Assert.False(history.IsPaused);
                Assert.Equal(PlaybackState.Ready, history.State);
                Assert.Equal(0, stopped);
                await liveReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(new double[] { 101, 102, 103, 104 }, Assert.Single(rawReadings).ChannelValues);
                string liveSessionId = Assert.IsType<string>(sessions.ActiveSessionId);

                // Stopping the actual connection must flush the immediately received tail batch.
                await connection.StopAcquisitionAsync();
                var live = Assert.Single(await fixture.Storage.GetReadingsAsync(liveSessionId));
                Assert.Equal(new double[] { 101, 102, 103, 104 }, live.ChannelValues);
                Assert.Equal(liveSessionId, live.SessionId);
                var storedSessions = await fixture.Storage.GetSessionsAsync();
                Assert.Equal(2, storedSessions.Count);
                Assert.Equal(1, storedSessions.Single(s => s.Id == liveSessionId).TotalReadings);
                Assert.NotNull(storedSessions.Single(s => s.Id == liveSessionId).EndedAt);
                var historical = await fixture.Storage.GetReadingsAsync(fixture.SessionId);
                Assert.Equal(3, historical.Count);
                Assert.Equal(new double[] { 20, 1, 2, 3 }, historical[0].ChannelValues);
                Assert.Equal(2, displayed.Count);
                Assert.Equal(live.ChannelValues, displayed[^1].ChannelValues);
                Assert.Equal(1, stopped);
                Assert.Null(sessions.ActiveSessionId);
                Assert.Equal(0, fixture.Storage.WriteStatus.PendingReadings);
            }
            finally { await connection.StopAcquisitionAsync(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PlaybackEndingDuringAsyncLivePreparation_DoesNotCancelConnectionOrEraseUnits(bool completes) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            var profiles = new SqliteCalibrationRepository(fixture.Database);
            var corrector = new OrthogonalityCorrector();
            var engine = new AcquisitionEngine(fixture.Bus, fixture.Storage);
            var sessions = new SessionListViewModel(fixture.Storage, new CsvExporter(fixture.Storage),
                engine, corrector, profiles);
            var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Match production subscription order: session preparation precedes History's automatic stop.
            fixture.Bus.AcquisitionStarting += async _ =>
            {
                preparing.TrySetResult();
                await releasePreparation.Task;
            };
            using var history = fixture.CreateViewModel();
            await history.LoadSessionByIdAsync(fixture.SessionId);
            history.SeekTo(0);
            history.PlaybackSpeed = 0.001;
            await history.PlayCommand.ExecuteAsync(null);
            string[] units = ["nT", "nT", "nT", "°C"];
            string[]? unitsAtConnect = null;
            var transport = new ImmediateFirstFrameConnection(() => unitsAtConnect = fixture.Bus.AcquisitionChannelUnits.ToArray());
            var connection = new ConnectionViewModel(new ImmediateConnectionFactory(transport), engine, profiles)
            {
                SelectedConnectionType = ConnectionType.Tcp,
                ProtocolConfig = new ProtocolConfig
                {
                    FieldMappings = Enumerable.Range(0, 4).Select(i => new FieldMapping
                    { Name = $"Live{i}", Unit = units[i], ChannelIndex = i, ByteOffset = i }).ToList(),
                },
            };
            var raw = new List<MagnetometerReading>();
            fixture.Bus.ReadingReceived += raw.Add;
            var liveReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Bus.ReadingReceived += _ => liveReady.TrySetResult();
            var connecting = connection.ConnectCommand.ExecuteAsync(null);
            try
            {
                await preparing.Task.WaitAsync(TimeSpan.FromSeconds(3));
                string liveSession = Assert.IsType<string>(sessions.ActiveSessionId);
                Assert.False(connecting.IsCompleted);
                Assert.Null(fixture.Bus.CurrentConnection);
                Assert.Equal(units, fixture.Bus.AcquisitionChannelUnits);
                Assert.True(history.IsPlaying);
                if (completes)
                {
                    // Advance recorded position to the known one-second endpoint, then execute the
                    // real completion tick. No wall-clock timing decides which side of preparation wins.
                    typeof(HistoryPlaybackViewModel).GetField("_positionAtTimerStart", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(history, TimeSpan.FromSeconds(1));
                    typeof(HistoryPlaybackViewModel).GetMethod("OnPlaybackTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(history, [null, EventArgs.Empty]);
                    Assert.Equal(PlaybackState.Completed, history.State);
                }
                else
                {
                    history.StopCommand.Execute(null);
                    Assert.Equal(PlaybackState.Ready, history.State);
                }
                Assert.False(fixture.Bus.IsPlaybackMode);
                Assert.Equal(units, fixture.Bus.AcquisitionChannelUnits);
                Assert.Empty(raw);

                releasePreparation.TrySetResult();
                await connecting.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(connection.IsConnected, connection.LastError);
                Assert.Equal(1, transport.ConnectCount);
                Assert.Equal(units, unitsAtConnect);
                Assert.Equal(liveSession, sessions.ActiveSessionId);
                await liveReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(new double[] { 101, 102, 103, 104 }, Assert.Single(raw).ChannelValues);
                await connection.StopAcquisitionAsync();
                Assert.Equal(new double[] { 101, 102, 103, 104 },
                    Assert.Single(await fixture.Storage.GetReadingsAsync(liveSession)).ChannelValues);
                Assert.Equal(3, (await fixture.Storage.GetReadingsAsync(fixture.SessionId)).Count);
                Assert.Empty(fixture.Bus.AcquisitionChannelUnits); // Actual live stop still clears its metadata.
            }
            finally
            {
                releasePreparation.TrySetResult();
                await connecting.WaitAsync(TimeSpan.FromSeconds(3));
                await connection.StopAcquisitionAsync();
            }
        });

    [Fact]
    public Task LegacyMissingUnits_AreNotInventedAsMagneticUnits() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await PlaybackFixture.CreateAsync();
            using (var connection = new SqliteConnection(fixture.Database.ConnectionString))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE sessions SET channel_units = '[]' WHERE id = $id";
                command.Parameters.AddWithValue("$id", fixture.SessionId);
                await command.ExecuteNonQueryAsync();
            }
            using var vm = fixture.CreateViewModel();
            await vm.LoadSessionByIdAsync(fixture.SessionId);
            SensorConfig? chartConfig = null;
            fixture.Bus.AcquisitionStarted += config => chartConfig = config;

            vm.SeekTo(0);

            Assert.NotNull(chartConfig);
            Assert.Equal(new[] { "未知单位", "未知单位", "未知单位", "未知单位" }, chartConfig.ChannelUnits);
            var displayed = 0;
            fixture.Bus.ProcessedReadingReceived += _ => displayed++;
            vm.IsOrthogonalityCorrectionEnabled = true;
            vm.SelectedOrthogonalityProfile = new OrthogonalityParams();
            vm.FirstChannelIndices = "1,2,3";
            vm.SeekTo(0.5);
            Assert.Equal(0, displayed);
            Assert.Contains("磁场单位", vm.StatusMessage);
        });

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindVisualChild<T>(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }

    private sealed class ImmediateConnectionFactory(ImmediateFirstFrameConnection connection) : IConnectionFactory
    {
        public IDeviceConnection Create(ConnectionConfig config) => connection;
    }

    private sealed class ImmediateFirstFrameConnection(Action beforeFirstFrame) : IDeviceConnection
    {
        public event EventHandler<byte[]>? DataReceived;
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged;
        public bool IsConnected { get; private set; }
        public int ConnectCount { get; private set; }
        public ConnectionConfig Config { get; } = new() { Type = ConnectionType.Tcp };

        public Task ConnectAsync(CancellationToken ct = default)
        {
            ConnectCount++;
            beforeFirstFrame();
            IsConnected = true;
            ConnectionStateChanged?.Invoke(this, true);
            // Fire synchronously, before the connection's ConnectAsync continuation can run.
            DataReceived?.Invoke(this, "101,102,103,104\n"u8.ToArray());
            return Task.CompletedTask;
        }

        public Task DisconnectAsync()
        {
            IsConnected = false;
            ConnectionStateChanged?.Invoke(this, false);
            return Task.CompletedTask;
        }

        public Task SendAsync(byte[] data, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PlaybackFixture : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"history_{Guid.NewGuid():N}.db");
        public DataBus Bus { get; } = new();
        public DatabaseInitializer Database { get; private set; } = null!;
        public SqliteStorageService Storage { get; private set; } = null!;
        public string SessionId { get; private set; } = "";

        public static async Task<PlaybackFixture> CreateAsync()
        {
            var fixture = new PlaybackFixture();
            fixture.Database = new DatabaseInitializer(fixture._path);
            await fixture.Database.InitializeAsync();
            fixture.Storage = new SqliteStorageService(fixture.Database, fixture.Bus);
            fixture.SessionId = await fixture.Storage.StartSessionAsync("four protocol channels", new SensorConfig
            {
                Type = SensorType.Generic,
                SampleRate = 1000,
                ChannelCountOverride = 4,
                ChannelNamesOverride = ["Temperature", "Bx", "By", "Bz"],
                ChannelUnitsOverride = ["°C", "nT", "nT", "nT"],
            }, new ConnectionConfig());
            var start = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
            await fixture.Storage.SaveReadingsAsync(Enumerable.Range(0, 3).Select(i => new MagnetometerReading
            {
                SessionId = fixture.SessionId,
                Timestamp = start.AddMilliseconds(i * 500),
                SensorType = SensorType.Generic,
                ChannelValues = [20 + i, 1 + i, 2 + i, 3 + i],
            }));
            await fixture.Storage.EndSessionAsync(fixture.SessionId);
            return fixture;
        }

        public HistoryPlaybackViewModel CreateViewModel() => new(Storage, Bus,
            new OrthogonalityCorrector(), new SqliteCalibrationRepository(Database));

        public void Dispose()
        {
            Storage.Dispose();
            using (var connection = new SqliteConnection(Database.ConnectionString))
            {
                connection.Open();
                SqliteConnection.ClearPool(connection);
            }
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
        }
    }
}
