using System.Buffers.Binary;
using System.IO;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

public class JointCorrectionWorkflowTests
{
    internal static OrthogonalityParams JointProfile() => new()
    {
        Unit = "nT", SampleCount = 48, Offset = [1, 2, 3],
        Joint = new(new OrthogonalityParams { Unit = "nT", SampleCount = 48, Offset = [4, 5, 6] },
            [0, -1, 0, 1, 0, 0, 0, 0, 1], [3, 4, 5], 50000, 48, 48, 10)
    };

    internal sealed class FirstFrameFactory : IConnectionFactory
    {
        public byte[] Frame { get; set; } = "40,50,60,10,20,30\r\n"u8.ToArray();
        public Action? BeforeFrame { get; set; }
        public Action? SendNext { get; private set; }
        public IDeviceConnection Create(ConnectionConfig config) => new Connection(this, config);

        private sealed class Connection(FirstFrameFactory factory, ConnectionConfig config) : IDeviceConnection
        {
            public event EventHandler<byte[]>? DataReceived;
            public event EventHandler<string>? ErrorOccurred { add { } remove { } }
            public event EventHandler<bool>? ConnectionStateChanged;
            public bool IsConnected { get; private set; }
            public ConnectionConfig Config => config;
            public Task ConnectAsync(CancellationToken ct = default)
            {
                IsConnected = true;
                ConnectionStateChanged?.Invoke(this, true);
                factory.BeforeFrame?.Invoke();
                factory.SendNext = () => DataReceived?.Invoke(this, factory.Frame);
                factory.SendNext(); // ConnectAsync 返回前就到达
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
    }

    private static async Task<Core.Storage.SessionInfo> SavePairAsync(CalibrationWizardTests.Fixture f)
    {
        var id = await f.Storage.StartSessionAsync("refresh", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 6,
            ChannelNamesOverride = ["CH0", "CH1", "CH2", "CH3", "CH4", "CH5"],
            ChannelUnitsOverride = Enumerable.Repeat("nT", 6).ToArray()
        }, new ConnectionConfig());
        await f.Storage.SaveReadingsAsync([new MagnetometerReading
        {
            SessionId = id, Timestamp = DateTime.UtcNow, ChannelValues = [40, 50, 60, 10, 20, 30]
        }]);
        await f.Storage.EndSessionAsync(id);
        return Assert.Single(await f.Storage.GetSessionsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task JointBatch_ChangingSecondRequiresNewMappingBeforeConfirming(bool sameFirst) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await CalibrationWizardTests.Fixture.CreateAsync();
            var session = await SavePairAsync(f);
            Directory.CreateDirectory(f.RawDir);
            var path = Path.Combine(f.RawDir, "joint.csv");
            var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = path };
            var j1 = JointProfile();
            var j2 = JointProfile();
            if (sameFirst) j2.Id = j1.Id;
            j2.Joint!.Second.Offset[0] = 7;
            var batch = new SessionListViewModel(f.Storage, new CsvExporter(f.Storage),
                new AcquisitionEngine(f.Bus, f.Storage), new OrthogonalityCorrector(), f.Repository, dialogs)
            {
                SelectedSession = session, SelectedCorrectionProfile = j1,
                FirstCorrectionChannels = "0,1,2", SecondCorrectionChannels = "5,4,3"
            };
            batch.SelectedCorrectionProfile = j1.CopyForCorrection();
            Assert.Equal(("0,1,2", "5,4,3"), (batch.FirstCorrectionChannels, batch.SecondCorrectionChannels));
            batch.SelectedCorrectionProfile = j2;
            Assert.Equal(sameFirst ? "0,1,2" : "", batch.FirstCorrectionChannels);
            batch.FirstCorrectionChannels = "0,1,2";
            await batch.ApplyBatchCorrectionCommand.ExecuteAsync(session);
            Assert.True(dialogs.Confirmations.Count == 0,
                $"旧第二组 {batch.SecondCorrectionChannels} 进入确认，已落库={await f.Storage.HasCorrectedReadingsAsync(session.Id)}，已写 CSV={File.Exists(path)}");
            Assert.Empty(batch.SecondCorrectionChannels);
            Assert.False(await f.Storage.HasCorrectedReadingsAsync(session.Id));
            Assert.False(File.Exists(path));
            batch.SecondCorrectionChannels = "3,4,5";
            await batch.ApplyBatchCorrectionCommand.ExecuteAsync(session);
            Assert.Contains("探头 2 [3,4,5]", Assert.Single(dialogs.Confirmations).Message);
            Assert.Equal([39d, 48, 57, -12, 7, 29],
                Assert.Single(await f.Storage.GetCorrectedReadingsAsync(session.Id)).CorrectedValues);
            Assert.Contains(",39,48,57,-12,7,29,", (await File.ReadAllLinesAsync(path))[1]);
            Assert.Equal([40d, 50, 60, 10, 20, 30], Assert.Single(await f.Storage.GetReadingsAsync(session.Id)).ChannelValues);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ProfileRefresh_AllEntriesUseNewInstancesAndValuesWithoutLosingAxes(bool joint, bool clearDuringReload) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await CalibrationWizardTests.Fixture.CreateAsync();
            var session = await SavePairAsync(f);
            var pair = JointProfile();
            var other = pair.Joint!.Second;
            if (!joint) pair.Joint = null;
            async Task WriteAsync()
            {
                await f.Repository.SaveOrthogonalityProfileAsync(pair);
                if (!joint) await f.Repository.SaveOrthogonalityProfileAsync(other);
            }
            await WriteAsync();
            var engine = new AcquisitionEngine(f.Bus, f.Storage);
            var factory = new FirstFrameFactory();
            var protocol = ProtocolConfig.CreateDefaultAsciiDualTriaxial();
            for (int i = 0; i < 6; i++) protocol.FieldMappings[i].Name = session.ChannelNames[i];
            var live = new ConnectionViewModel(factory, engine, f.Repository) { ProtocolConfig = protocol };
            var corrector = new OrthogonalityCorrector();
            using var history = new HistoryPlaybackViewModel(f.Storage, f.Bus, corrector, f.Repository);
            await history.LoadSessionByIdAsync(session.Id);
            Directory.CreateDirectory(f.RawDir);
            var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = Path.Combine(f.RawDir, "refresh.csv") };
            var batch = new SessionListViewModel(f.Storage, new CsvExporter(f.Storage), engine,
                corrector, f.Repository, dialogs) { SelectedSession = session };

            async Task RefreshAsync()
            {
                await live.LoadOrthogonalityProfilesCommand.ExecuteAsync(null);
                await history.LoadOrthogonalityProfilesCommand.ExecuteAsync(null);
                await batch.LoadCorrectionProfilesCommand.ExecuteAsync(null);
            }
            await RefreshAsync();
            OrthogonalityParams First(IEnumerable<OrthogonalityParams> list) => Assert.Single(list, p => p.Id == pair.Id);
            OrthogonalityParams? Second(IEnumerable<OrthogonalityParams> list) =>
                joint ? null : Assert.Single(list, p => p.Id == other.Id);
            live.ActiveOrthogonalityProfile = First(live.AvailableOrthogonalityProfiles);
            live.SecondOrthogonalityProfile = Second(live.IndependentProfiles);
            history.SelectedOrthogonalityProfile = First(history.AvailableProfiles);
            history.SelectedSecondProfile = Second(history.IndependentProfiles);
            batch.SelectedCorrectionProfile = First(batch.AvailableProfiles);
            batch.SelectedCorrectionProfileSecond = Second(batch.IndependentProfiles);
            live.FirstOrthogonalityChannelsText = history.FirstChannelIndices = batch.FirstCorrectionChannels = "0,1,2";
            live.SecondOrthogonalityChannelsText = history.SecondChannelIndices = batch.SecondCorrectionChannels = "3,4,5";
            live.IsOrthogonalityCorrectionEnabled = history.IsOrthogonalityCorrectionEnabled = true;
            if (clearDuringReload)
            {
                // 无界面回归也主动模拟换源期间两只下拉框的临时空选项。真实绑定另由 STA 测试覆盖。
                live.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(live.IndependentProfiles))
                        live.ActiveOrthogonalityProfile = live.SecondOrthogonalityProfile = null;
                };
                history.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(history.IndependentProfiles))
                        history.SelectedOrthogonalityProfile = history.SelectedSecondProfile = null;
                };
                batch.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(batch.IndependentProfiles))
                        batch.SelectedCorrectionProfile = batch.SelectedCorrectionProfileSecond = null;
                };
            }
            var frames = System.Threading.Channels.Channel.CreateUnbounded<MagnetometerReading>();
            f.Bus.ProcessedReadingReceived += frame => frames.Writer.TryWrite(frame);
            async Task<double[]> Next() =>
                (await frames.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).ChannelValues;
            double[] current;
            try
            {
                await live.ConnectCommand.ExecuteAsync(null);
                Assert.True(engine.IsConnected, live.LastError);
                Assert.Equal(39d, (await Next())[0]);
                pair.Offset[0] = 7;
                other.Offset[1] = 8;
                await WriteAsync();
                await RefreshAsync();
                Assert.NotNull(live.ActiveOrthogonalityProfile);
                Assert.NotNull(history.SelectedOrthogonalityProfile);
                Assert.NotNull(batch.SelectedCorrectionProfile);
                factory.SendNext!();
                current = await Next();
            }
            finally { await live.StopAcquisitionAsync(); }
            history.SeekTo(0);
            var replay = await Next();
            history.StopCommand.Execute(null);
            await batch.ApplyBatchCorrectionCommand.ExecuteAsync(session);
            var saved = Assert.Single(await f.Storage.GetCorrectedReadingsAsync(session.Id)).CorrectedValues;
            Assert.Equal([33d, 33, 33], new[] { current[0], replay[0], saved[0] });
            double[] expected = joint ? [33, 48, 57, -9, 10, 29] : [33, 48, 57, 6, 12, 24];
            Assert.Equal(expected, current);
            Assert.Equal(expected, replay);
            Assert.Equal(expected, saved);
            Assert.Contains("," + string.Join(",", expected) + ",", (await File.ReadAllLinesAsync(dialogs.SaveFilePath))[1]);
            Assert.Same(First(live.AvailableOrthogonalityProfiles), live.ActiveOrthogonalityProfile);
            Assert.Same(First(history.AvailableProfiles), history.SelectedOrthogonalityProfile);
            Assert.Same(First(batch.AvailableProfiles), batch.SelectedCorrectionProfile);
            Assert.Same(Second(live.IndependentProfiles), live.SecondOrthogonalityProfile);
            Assert.Same(Second(history.IndependentProfiles), history.SelectedSecondProfile);
            Assert.Same(Second(batch.IndependentProfiles), batch.SelectedCorrectionProfileSecond);
            Assert.Equal(("0,1,2", "3,4,5"), (live.FirstOrthogonalityChannelsText, live.SecondOrthogonalityChannelsText));
            Assert.Equal(("0,1,2", "3,4,5"), (history.FirstChannelIndices, history.SecondChannelIndices));
            Assert.Equal(("0,1,2", "3,4,5"), (batch.FirstCorrectionChannels, batch.SecondCorrectionChannels));

            if (joint) // 同一外层 ID 下换成另一套第二组，原选择不能继续生效。
            {
                other.Id = Guid.NewGuid().ToString();
                await WriteAsync();
            }
            else
            {
                pair.Probe = FittedProbe.Probe2;
                await f.Repository.SaveOrthogonalityProfileAsync(pair);
                await f.Repository.DeleteOrthogonalityProfileAsync(other.Id);
            }
            await RefreshAsync();
            Assert.Null(live.ActiveOrthogonalityProfile);
            Assert.Null(live.SecondOrthogonalityProfile);
            Assert.Null(history.SelectedOrthogonalityProfile);
            Assert.Null(history.SelectedSecondProfile);
            Assert.Null(batch.SelectedCorrectionProfile);
            Assert.Null(batch.SelectedCorrectionProfileSecond);
            Assert.Equal(("", ""), (batch.FirstCorrectionChannels, batch.SecondCorrectionChannels));
            await batch.ApplyBatchCorrectionCommand.ExecuteAsync(session);
            Assert.Single(dialogs.Confirmations);
            history.SeekTo(0);
            Assert.False(frames.Reader.TryRead(out _));
        });

    [Fact]
    public Task JointBatch_ChangingProfileDuringConfirmationDoesNotCommitStaleSnapshot() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await CalibrationWizardTests.Fixture.CreateAsync();
            var session = await SavePairAsync(f);
            Directory.CreateDirectory(f.RawDir);
            var path = Path.Combine(f.RawDir, "cancelled.csv");
            var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = path };
            var batch = new SessionListViewModel(f.Storage, new CsvExporter(f.Storage),
                new AcquisitionEngine(f.Bus, f.Storage), new OrthogonalityCorrector(), f.Repository, dialogs)
            {
                SelectedSession = session, SelectedCorrectionProfile = JointProfile(),
                FirstCorrectionChannels = "0,1,2", SecondCorrectionChannels = "3,4,5"
            };
            dialogs.BeforeAnswer = () => batch.SelectedCorrectionProfile = JointProfile();
            await batch.ApplyBatchCorrectionCommand.ExecuteAsync(session);
            Assert.Single(dialogs.Confirmations);
            Assert.False(await f.Storage.HasCorrectedReadingsAsync(session.Id));
            Assert.Empty(dialogs.SaveFileRequests);
            Assert.False(File.Exists(path));
        });

    private static byte[] Cct5Frame(double[] values)
    {
        var frame = new byte[43];
        frame[0] = 0xFF; frame[1] = 0x5A; frame[2] = 0xA1; frame[3] = 0x24;
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(frame.AsSpan(8 + 4 * i), (float)values[i]);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(40), Crc16.Compute(frame.AsSpan(2, 38), Crc16Variant.Ibm));
        frame[42] = 0x33;
        return frame;
    }

    [Theory]
    [InlineData("cct5")]
    [InlineData("reversed")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    [InlineData("whileStarting")]
    [InlineData("editor")]
    public Task LiveJoint_RechecksLayoutBeforeFirstFrameOnReconnect(string change) =>
        WpfTestHost.RunAsync(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("joint-reconnect-");
            var db = new DatabaseInitializer(Path.Combine(directory.FullName, "test.db"));
            await db.InitializeAsync();
            try
            {
                var bus = new DataBus();
                using var storage = new SqliteStorageService(db, bus);
                var profiles = new SqliteCalibrationRepository(db);
                var engine = new AcquisitionEngine(bus, storage);
                var factory = new FirstFrameFactory();
                var joint = JointProfile();
                var live = new ConnectionViewModel(factory, engine, profiles)
                {
                    ProtocolConfig = ProtocolConfig.CreateDefaultAsciiDualTriaxial(),
                    ActiveOrthogonalityProfile = joint,
                    FirstOrthogonalityChannelsText = "0,1,2",
                    SecondOrthogonalityChannelsText = "3,4,5",
                    IsOrthogonalityCorrectionEnabled = true
                };
                var shown = new List<MagnetometerReading>();
                bus.ProcessedReadingReceived += shown.Add;
                async Task<string> Run(double[] raw, double[]? corrected)
                {
                    shown.Clear();
                    await live.ConnectCommand.ExecuteAsync(null);
                    Assert.True(engine.IsConnected, live.LastError);
                    string id = engine.SaveState.SessionId!;
                    await live.StopAcquisitionAsync();
                    var stored = Assert.Single(await storage.GetReadingsAsync(id));
                    Assert.Equal(raw, stored.ChannelValues);
                    Assert.False(stored.IsOrthogonalityCorrected);
                    Assert.False(await storage.HasCorrectedReadingsAsync(id));
                    var displayed = Assert.Single(shown);
                    Assert.Equal(corrected ?? raw, displayed.ChannelValues);
                    Assert.Equal(corrected != null, displayed.IsOrthogonalityCorrected);
                    if (corrected != null) Assert.Equal(raw, displayed.OriginalChannelValues);
                    return id;
                }

                double[] ascii = [40, 50, 60, 10, 20, 30];
                double[] normal = [39, 48, 57, -12, 10, 29];
                await Run(ascii, normal);
                await Run(ascii, normal);
                if (change == "editor")
                {
                    live.RemoveFieldMappingCommand.Execute(live.ProtocolConfig.FieldMappings[5]);
                    Assert.Empty(live.FirstOrthogonalityChannelsText);
                    Assert.Empty(live.SecondOrthogonalityChannelsText);
                    // 删除一轴后，不能继续显示旧的六轴映射或把旧改正作用到五列上。
                    factory.Frame = "40,50,60,10,20\r\n"u8.ToArray();
                    await Run([40, 50, 60, 10, 20], null);
                    return;
                }
                if (change == "whileStarting")
                {
                    // 当前解析器已冻结为 ASCII，下一次连接选用的协议不能在本次首帧上生效。
                    factory.BeforeFrame = () => live.ProtocolConfig = ProtocolConfig.CreateCct5Gradiometer();
                    await Run(ascii, null);
                    Assert.Contains("协议", engine.LastDiagnostic);
                    return;
                }

                double[] raw, expected;
                if (change == "cct5")
                {
                    live.SelectedSavedProtocol = ProtocolConfig.CreateCct5Gradiometer();
                    live.LoadSelectedProtocolCommand.Execute(null);
                    raw = [40, 10, 50, 20, 60, 30, 7, 8];
                    expected = [39, -12, 48, 10, 57, 29, 7, 8];
                    factory.Frame = Cct5Frame(raw);
                }
                else
                {
                    // 原地改协议，保留同一 ID、通道数和单位，模拟编辑器没有触发对象替换。
                    string[] names = change switch
                    {
                        "unknown" => ["A", "B", "C", "D", "E", "F"],
                        "duplicate" => ["X2", "X1", "Y2", "Y1", "Z2", "X1"],
                        _ => ["X2", "X1", "Y2", "Y1", "Z2", "Z1"]
                    };
                    for (int i = 0; i < names.Length; i++) live.ProtocolConfig.FieldMappings[i].Name = names[i];
                    raw = [10, 40, 20, 50, 30, 60];
                    expected = [-12, 39, 10, 48, 29, 57];
                    factory.Frame = "10,40,20,50,30,60\r\n"u8.ToArray();
                    if (change is "unknown" or "duplicate")
                    {
                        await Run(raw, null);
                        Assert.Contains("通道", engine.LastDiagnostic);
                        Assert.Empty(live.FirstOrthogonalityChannelsText);
                        Assert.Empty(live.SecondOrthogonalityChannelsText);
                        live.FirstOrthogonalityChannelsText = "1,3,5";
                        live.SecondOrthogonalityChannelsText = "0,2,4";
                        await Run(raw, expected); // 同一布局允许沿用刚确认的映射

                        // 只改源列位置，通道名、单位、ID 均不变，旧的手工映射也必须失效。
                        live.ProtocolConfig.FieldMappings[0].ByteOffset = 1;
                        live.ProtocolConfig.FieldMappings[1].ByteOffset = 0;
                        await Run([40, 10, 20, 50, 30, 60], null);
                        Assert.Empty(live.FirstOrthogonalityChannelsText);
                        Assert.Empty(live.SecondOrthogonalityChannelsText);
                        return;
                    }
                }

                var sessionId = await Run(raw, expected);
                var corrector = new OrthogonalityCorrector();
                using var history = new HistoryPlaybackViewModel(storage, bus, corrector, profiles);
                await history.LoadSessionByIdAsync(sessionId);
                history.SelectedOrthogonalityProfile = joint;
                history.IsOrthogonalityCorrectionEnabled = true;
                Assert.Equal((history.FirstChannelIndices, history.SecondChannelIndices),
                    (live.FirstOrthogonalityChannelsText, live.SecondOrthogonalityChannelsText));
                shown.Clear();
                history.SeekTo(0);
                Assert.Equal(expected, Assert.Single(shown).ChannelValues);
                history.StopCommand.Execute(null);
                var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = Path.Combine(directory.FullName, "test.csv") };
                var sessions = new SessionListViewModel(storage, new CsvExporter(storage), engine, corrector, profiles, dialogs)
                {
                    SelectedSession = history.LoadedSession,
                    SelectedCorrectionProfile = joint,
                    FirstCorrectionChannels = live.FirstOrthogonalityChannelsText,
                    SecondCorrectionChannels = live.SecondOrthogonalityChannelsText
                };
                await sessions.ApplyBatchCorrectionCommand.ExecuteAsync(sessions.SelectedSession);
                Assert.Equal(expected, Assert.Single(await storage.GetCorrectedReadingsAsync(sessionId)).CorrectedValues);
                Assert.Equal(raw, Assert.Single(await storage.GetReadingsAsync(sessionId)).ChannelValues);
            }
            finally
            {
                using (var connection = new SqliteConnection(db.ConnectionString)) SqliteConnection.ClearPool(connection);
                directory.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData("normal", false)]
    [InlineData("cct5", false)]
    [InlineData("reversed", true)]
    [InlineData("custom", true)]
    [InlineData("manual", true)]
    [InlineData("duplicateIdentity", true)]
    [InlineData("moved", false)]
    [InlineData("single", false)]
    public Task IndependentOrder_AllEntriesRequireTheSameAxes(string scenario, bool needsMapping) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var fixture = await CalibrationWizardTests.Fixture.CreateAsync();
            var storage = fixture.Storage;
            var bus = fixture.Bus;
            var profiles = fixture.Repository;
            var engine = new AcquisitionEngine(bus, storage);
            var corrector = new OrthogonalityCorrector();
            var factory = new FirstFrameFactory();
            var protocol = scenario switch
            {
                "single" => ProtocolConfig.CreateDefaultAsciiTriaxial(),
                "cct5" => ProtocolConfig.CreateCct5Gradiometer(),
                _ => ProtocolConfig.CreateDefaultAsciiDualTriaxial()
            };
            // 刻意使用不反映探头顺序的名字。旧参数没有身份，只能在分组规则一致时给默认值。
            var first = new OrthogonalityParams { Name = "P_第二组", Unit = "nT", Offset = [1, 2, 3] };
            var second = new OrthogonalityParams { Name = "P", Unit = "nT", Offset = [4, 5, 6] };
            double[] raw = [40, 50, 60, 10, 20, 30], expected = [39, 48, 57, 6, 15, 24];
            (string a, string b) = ("0,1,2", "3,4,5");
            switch (scenario)
            {
                case "single":
                    raw = [40, 50, 60]; expected = [39, 48, 57]; b = "";
                    break;
                case "cct5":
                    raw = [40, 10, 50, 20, 60, 30, 7, 8]; expected = [39, 6, 48, 15, 57, 24, 7, 8];
                    (a, b) = ("0,2,4", "1,3,5");
                    break;
                case "reversed":
                    string[] names = ["X2", "X1", "Y2", "Y1", "Z2", "Z1"];
                    for (int i = 0; i < 6; i++) protocol.FieldMappings[i].Name = names[i];
                    raw = [40, 10, 50, 20, 60, 30]; expected = [39, 6, 48, 15, 57, 24];
                    (a, b) = ("0,2,4", "1,3,5");
                    break;
                case "custom":
                    for (int i = 0; i < 6; i++) protocol.FieldMappings[i].Name = $"CH{i}";
                    break;
                case "manual":
                    first.Probe = second.Probe = FittedProbe.Manual;
                    break;
                case "duplicateIdentity":
                    first.Probe = second.Probe = FittedProbe.Probe2;
                    break;
                case "moved":
                    // 从反序拟合会话切换到正序协议，配置顺序保持 A、B，通道索引随实际探头变化。
                    first.Probe = FittedProbe.Probe2;
                    second.Probe = FittedProbe.Probe1;
                    raw = [10, 20, 30, 40, 50, 60]; expected = [6, 15, 24, 39, 48, 57];
                    (a, b) = ("3,4,5", "0,1,2");
                    break;
            }

            factory.Frame = scenario == "cct5" ? Cct5Frame(raw)
                : System.Text.Encoding.ASCII.GetBytes(string.Join(",", raw.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "\r\n");
            var live = new ConnectionViewModel(factory, engine, profiles)
            {
                ProtocolConfig = protocol, ActiveOrthogonalityProfile = first,
                SecondOrthogonalityProfile = scenario == "single" ? null : second,
                IsOrthogonalityCorrectionEnabled = true
            };
            var shown = new List<MagnetometerReading>();
            bus.ProcessedReadingReceived += shown.Add;
            async Task<string> RunLive(bool apply)
            {
                shown.Clear();
                await live.ConnectCommand.ExecuteAsync(null);
                Assert.True(engine.IsConnected, live.LastError);
                var id = engine.SaveState.SessionId!;
                await live.StopAcquisitionAsync();
                var reading = Assert.Single(shown);
                Assert.Equal(apply ? expected : raw, reading.ChannelValues);
                Assert.Equal(apply, reading.IsOrthogonalityCorrected);
                Assert.Equal(raw, Assert.Single(await storage.GetReadingsAsync(id)).ChannelValues);
                return id;
            }
            var sessionId = await RunLive(!needsMapping);
            if (needsMapping)
            {
                Assert.Contains("通道", engine.LastDiagnostic);
                live.FirstOrthogonalityChannelsText = a;
                live.SecondOrthogonalityChannelsText = b;
                await RunLive(true);
            }
            Assert.Equal((a, b), (live.FirstOrthogonalityChannelsText, live.SecondOrthogonalityChannelsText));
            using var history = new HistoryPlaybackViewModel(storage, bus, corrector, profiles);
            await history.LoadSessionByIdAsync(sessionId);
            history.SelectedOrthogonalityProfile = first;
            history.SelectedSecondProfile = live.SecondOrthogonalityProfile;
            history.IsOrthogonalityCorrectionEnabled = true;
            Directory.CreateDirectory(fixture.RawDir);
            var path = Path.Combine(fixture.RawDir, "axes.csv");
            var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = path };
            var sessions = new SessionListViewModel(storage, new CsvExporter(storage), engine, corrector, profiles, dialogs)
            {
                SelectedSession = history.LoadedSession, SelectedCorrectionProfile = first,
                SelectedCorrectionProfileSecond = live.SecondOrthogonalityProfile
            };
            shown.Clear();
            if (needsMapping)
            {
                history.SeekTo(0);
                Assert.Empty(shown);
                Assert.Contains("通道", history.StatusMessage);
                await sessions.ApplyBatchCorrectionCommand.ExecuteAsync(sessions.SelectedSession);
                Assert.Empty(dialogs.Confirmations);
                Assert.Contains("通道", Assert.Single(dialogs.Notifications).Message);
                Assert.False(await storage.HasCorrectedReadingsAsync(sessionId));
                Assert.False(File.Exists(path));
                history.FirstChannelIndices = sessions.FirstCorrectionChannels = a;
                history.SecondChannelIndices = sessions.SecondCorrectionChannels = b;
            }
            Assert.Equal((a, b), (history.FirstChannelIndices, history.SecondChannelIndices));
            history.SeekTo(0);
            Assert.Equal(expected, Assert.Single(shown).ChannelValues);
            history.StopCommand.Execute(null);
            await sessions.ApplyBatchCorrectionCommand.ExecuteAsync(sessions.SelectedSession);
            Assert.Equal(expected, Assert.Single(await storage.GetCorrectedReadingsAsync(sessionId)).CorrectedValues);
            Assert.Equal(expected, (await File.ReadAllLinesAsync(path))[1].Split(',').Skip(1).Take(expected.Length)
                .Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray());
            Assert.Equal(raw, Assert.Single(await storage.GetReadingsAsync(sessionId)).ChannelValues);
        });

    [Fact]
    public Task Cct5_UsesRealAxisOrderAndDiscardsPreviousMappingsOnAmbiguousSessions() =>
        WpfTestHost.RunAsync(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("cct5-mapping-");
            var db = new DatabaseInitializer(Path.Combine(directory.FullName, "test.db"));
            await db.InitializeAsync();
            try
            {
                var bus = new DataBus();
                using var storage = new SqliteStorageService(db, bus);
                var profiles = new SqliteCalibrationRepository(db);
                var corrector = new OrthogonalityCorrector();
                using var history = new HistoryPlaybackViewModel(storage, bus, corrector, profiles);
                var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = Path.Combine(directory.FullName, "test.csv") };
                var sessions = new SessionListViewModel(storage, new CsvExporter(storage),
                    new AcquisitionEngine(bus, storage), corrector, profiles, dialogs);
                var joint = JointProfile();
                var protocol = ProtocolConfig.CreateCct5Gradiometer();
                var raw = new MagnetometerReading { Timestamp = DateTime.UtcNow, ChannelValues = [40, 10, 50, 20, 60, 30, 7, 8] };
                var units = protocol.DerivedChannelUnits.ToArray();
                async Task<string> Load(string[] names)
                {
                    var id = await storage.StartSessionAsync("axes", new SensorConfig
                    {
                        Type = SensorType.Generic, ChannelCountOverride = names.Length,
                        ChannelNamesOverride = names, ChannelUnitsOverride = units
                    }, new ConnectionConfig());
                    raw.SessionId = id;
                    await storage.SaveReadingsAsync([raw]);
                    await storage.EndSessionAsync(id);
                    await history.LoadSessionByIdAsync(id);
                    sessions.SelectedSession = history.LoadedSession;
                    return id;
                }

                var shown = new List<MagnetometerReading>();
                bus.ProcessedReadingReceived += shown.Add;
                var cct5 = await Load(protocol.DerivedChannelNames.ToArray());
                history.SelectedOrthogonalityProfile = joint;
                history.IsOrthogonalityCorrectionEnabled = true;
                history.SeekTo(0);
                var live = new AcquisitionDisplay(correct: true, first: joint,
                    firstChannels: "0,2,4", secondChannels: "1,3,5").Apply(corrector, raw, units);
                Assert.Equal(new double[] { 39, -12, 48, 10, 57, 29, 7, 8 }, live.ChannelValues);
                Assert.Equal(live.ChannelValues, Assert.Single(shown).ChannelValues);
                Assert.Equal(("0,2,4", "1,3,5"), (history.FirstChannelIndices, history.SecondChannelIndices));
                history.StopCommand.Execute(null);
                sessions.SelectedCorrectionProfile = joint;
                // 联合批量延续要求明确填写两组序号的约定，不能把回放建议隐式视作用户确认。
                await sessions.ApplyBatchCorrectionCommand.ExecuteAsync(sessions.SelectedSession);
                Assert.Contains("两组", Assert.Single(dialogs.Notifications).Message);
                Assert.Empty(dialogs.Confirmations);
                Assert.False(await storage.HasCorrectedReadingsAsync(cct5));
                sessions.FirstCorrectionChannels = "0,2,4";
                sessions.SecondCorrectionChannels = "1,3,5";
                await sessions.ApplyBatchCorrectionCommand.ExecuteAsync(sessions.SelectedSession);
                Assert.Equal(live.ChannelValues, Assert.Single(await storage.GetCorrectedReadingsAsync(cct5)).CorrectedValues);

                foreach (var names in new string[][]
                {
                    ["A", "B", "C", "D", "E", "F", "ADC6", "ADC7"],
                    ["X1", "X2", "Y1", "Y2", "Z1", "Z2", "X1", "ADC7"],
                    ["X1", "X2", "Y1", "Y2", "Z1", "other", "ADC6", "ADC7"]
                })
                {
                    shown.Clear();
                    await Load(names);
                    history.SeekTo(0);
                    Assert.Empty(shown);
                    Assert.Contains("通道", history.StatusMessage);
                    Assert.Empty(sessions.FirstCorrectionChannels);
                    Assert.Empty(sessions.SecondCorrectionChannels);
                    history.FirstChannelIndices = "0,2,4";
                    history.SecondChannelIndices = "1,3,5";
                    history.SeekTo(0);
                    Assert.Equal(live.ChannelValues, Assert.Single(shown).ChannelValues);
                    history.StopCommand.Execute(null);
                }
            }
            finally
            {
                using (var connection = new SqliteConnection(db.ConnectionString)) SqliteConnection.ClearPool(connection);
                directory.Delete(recursive: true);
            }
        });

    [Fact]
    public Task HistoryAndConfirmedBatchUseBothMappingsAndPreserveTheOriginalSession() => WpfTestHost.RunAsync(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("joint-workflow-");
        var db = new DatabaseInitializer(Path.Combine(directory.FullName, "readings.db"));
        await db.InitializeAsync();
        try
        {
            var bus = new DataBus();
            var corrector = new OrthogonalityCorrector();
            var profiles = new SqliteCalibrationRepository(db);
            var profile = new OrthogonalityParams
            {
                Unit = "nT", SampleCount = 48, Offset = [1, 2, 3],
                Joint = new(new OrthogonalityParams { Unit = "nT", SampleCount = 48, Offset = [4, 5, 6] },
                    [0, -1, 0, 1, 0, 0, 0, 0, 1], [3, 4, 5], 50000, 48, 48, 10)
            };
            await profiles.SaveOrthogonalityProfileAsync(profile);
            using var storage = new SqliteStorageService(db, bus);
            var id = await storage.StartSessionAsync("paired", new SensorConfig
            {
                Type = SensorType.Generic, ChannelCountOverride = 7,
                ChannelNamesOverride = ["Temp", "X2", "Y2", "Z2", "X1", "Y1", "Z1"],
                ChannelUnitsOverride = ["°C", "nT", "nT", "nT", "nT", "nT", "nT"]
            }, new ConnectionConfig());
            double[] raw = [25, 10, 20, 30, 40, 50, 60];
            double[] expected = [25, -12, 10, 29, 39, 48, 57];
            await storage.SaveReadingsAsync([new MagnetometerReading
            {
                SessionId = id, Timestamp = DateTime.UtcNow, ChannelValues = raw.ToArray()
            }]);
            await storage.EndSessionAsync(id);
            using var history = new HistoryPlaybackViewModel(storage, bus, corrector, profiles);
            await history.EnsureLoadedAsync();
            await history.LoadSessionByIdAsync(id);
            history.SelectedSecondProfile = new OrthogonalityParams { Unit = "nT" };
            history.SelectedOrthogonalityProfile = Assert.Single(history.AvailableProfiles);
            Assert.Null(history.SelectedSecondProfile);
            Assert.False(history.CanSelectSecondProfile);
            Assert.Empty(history.IndependentProfiles);
            history.FirstChannelIndices = "4,5,6";
            history.SecondChannelIndices = "0,2,3";
            history.IsOrthogonalityCorrectionEnabled = true;
            var displayed = new List<MagnetometerReading>();
            var publishedRaw = new List<MagnetometerReading>();
            bus.ProcessedReadingReceived += displayed.Add;
            bus.ReadingReceived += publishedRaw.Add;
            history.SeekTo(0);
            Assert.Empty(displayed);
            Assert.Contains("单位", history.StatusMessage);
            history.SecondChannelIndices = "1,2,3";
            history.SeekTo(0);
            Assert.Equal(expected, Assert.Single(displayed).ChannelValues);
            Assert.Equal(raw, displayed[0].OriginalChannelValues);
            history.IsOrthogonalityCorrectionEnabled = false;
            history.SeekTo(0);
            Assert.Equal(raw, displayed[^1].ChannelValues);
            Assert.Empty(publishedRaw);
            Assert.False(await storage.HasCorrectedReadingsAsync(id));
            var single = new OrthogonalityParams { Unit = "nT", Offset = [1, 2, 3] };
            history.SelectedOrthogonalityProfile = single;
            history.IsOrthogonalityCorrectionEnabled = true;
            Assert.True(history.CanSelectSecondProfile);
            history.SelectedSecondProfile = profile.Joint.Second;
            // 这是 X2 先出现的会话。联合模式所填映射不能替两条无身份记录的独立参数确认顺序。
            int previousCount = displayed.Count;
            history.SeekTo(0);
            Assert.Equal(previousCount, displayed.Count);
            Assert.Contains("通道", history.StatusMessage);
            history.FirstChannelIndices = "4,5,6";
            history.SecondChannelIndices = "1,2,3";
            history.SeekTo(0);
            Assert.Equal(new double[] { 25, 6, 15, 24, 39, 48, 57 }, displayed[^1].ChannelValues);
            history.ClearSecondProfileCommand.Execute(null);
            history.SeekTo(0);
            Assert.Equal(new double[] { 25, 10, 20, 30, 39, 48, 57 }, displayed[^1].ChannelValues);
            history.StopCommand.Execute(null);

            var dialogs = new FakeDialogService
            {
                ConfirmAnswer = true, SaveFilePath = Path.Combine(directory.FullName, "paired.csv")
            };
            var engine = new AcquisitionEngine(bus, storage);
            var sessions = new SessionListViewModel(storage, new CsvExporter(storage), engine,
                corrector, profiles, dialogs);
            await sessions.LoadCorrectionProfilesCommand.ExecuteAsync(null);
            var session = Assert.Single(await storage.GetSessionsAsync());
            sessions.SelectedCorrectionProfileSecond = new OrthogonalityParams { Unit = "nT" };
            sessions.SelectedCorrectionProfile = Assert.Single(sessions.AvailableProfiles);
            Assert.Null(sessions.SelectedCorrectionProfileSecond);
            Assert.False(sessions.CanSelectSecondProfile);
            sessions.FirstCorrectionChannels = "4,5,6";
            sessions.SecondCorrectionChannels = "0,2,3";
            await sessions.ApplyBatchCorrectionCommand.ExecuteAsync(session);
            Assert.Empty(dialogs.Confirmations);
            Assert.Contains("单位", Assert.Single(dialogs.Notifications).Message);
            sessions.SecondCorrectionChannels = "1,2,3";
            await sessions.ApplyBatchCorrectionCommand.ExecuteAsync(session);
            Assert.Contains("探头 2 [1,2,3] 对齐到探头 1 [4,5,6]", Assert.Single(dialogs.Confirmations).Message);
            Assert.Equal(expected, Assert.Single(await storage.GetCorrectedReadingsAsync(id)).CorrectedValues);
            Assert.Contains(",25,-12,10,29,39,48,57,", (await File.ReadAllLinesAsync(dialogs.SaveFilePath))[1]);
            Assert.Equal(raw, Assert.Single(await storage.GetReadingsAsync(id)).ChannelValues);
            sessions.SelectedCorrectionProfile = single;
            Assert.True(sessions.CanSelectSecondProfile);
            sessions.SelectedCorrectionProfileSecond = profile.Joint.Second;
            sessions.ClearSecondProfileCommand.Execute(null);
            Assert.Null(sessions.SelectedCorrectionProfileSecond);

            var live = new ConnectionViewModel(new ConnectionFactory(), engine, profiles);
            await live.LoadOrthogonalityProfilesCommand.ExecuteAsync(null);
            live.SecondOrthogonalityProfile = single;
            live.ActiveOrthogonalityProfile = Assert.Single(live.AvailableOrthogonalityProfiles);
            Assert.False(live.CanSelectSecondProfile);
            Assert.Null(live.SecondOrthogonalityProfile);
            Assert.Empty(live.IndependentProfiles);
            live.ActiveOrthogonalityProfile = single;
            Assert.True(live.CanSelectSecondProfile);
            live.SecondOrthogonalityProfile = profile.Joint.Second;
            live.ClearSecondProfileCommand.Execute(null);
            Assert.Null(live.SecondOrthogonalityProfile);

            // 同一条联合记录在选择之后受损，刷新时移除三处旧选择，但保留健康独立配置。
            history.SelectedOrthogonalityProfile = profile;
            sessions.SelectedCorrectionProfile = profile;
            live.ActiveOrthogonalityProfile = profile;
            await profiles.SaveOrthogonalityProfileAsync(single);
            using (var connection = new SqliteConnection(db.ConnectionString))
            {
                await connection.OpenAsync();
                using var corrupt = connection.CreateCommand();
                corrupt.CommandText = "UPDATE orthogonality_profiles SET joint_json='{' WHERE id=$id";
                corrupt.Parameters.AddWithValue("$id", profile.Id);
                Assert.Equal(1, await corrupt.ExecuteNonQueryAsync());
            }
            await history.LoadOrthogonalityProfilesCommand.ExecuteAsync(null);
            await sessions.LoadCorrectionProfilesCommand.ExecuteAsync(null);
            await live.LoadOrthogonalityProfilesCommand.ExecuteAsync(null);
            Assert.Null(history.SelectedOrthogonalityProfile);
            Assert.Null(sessions.SelectedCorrectionProfile);
            Assert.Null(live.ActiveOrthogonalityProfile);
            Assert.Equal(single.Id, Assert.Single(history.AvailableProfiles).Id);
            Assert.Equal(single.Id, Assert.Single(sessions.AvailableProfiles).Id);
            Assert.Equal(single.Id, Assert.Single(live.AvailableOrthogonalityProfiles).Id);
        }
        finally
        {
            using (var connection = new SqliteConnection(db.ConnectionString)) SqliteConnection.ClearPool(connection);
            directory.Delete(recursive: true);
        }
    });
}
