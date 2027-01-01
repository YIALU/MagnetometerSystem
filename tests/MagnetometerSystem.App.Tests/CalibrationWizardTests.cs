using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

public class CalibrationWizardTests
{
    /// <summary>球面上均匀分布的方向，经已知偏移和非正交畸变后作为“原始”读数。</summary>
    private static double[] DistortedSample(int i, int count, double radius = 50000)
    {
        double z = 1 - 2.0 * (i + .5) / count, r = Math.Sqrt(1 - z * z), phi = i * Math.PI * (3 - Math.Sqrt(5));
        double x = r * Math.Cos(phi) * radius, y = r * Math.Sin(phi) * radius;
        z *= radius;
        return [1.02 * x + .01 * y + 120, .015 * x + .98 * y - 80, -.01 * y + 1.01 * z + 35];
    }

    private static MagnetometerReading Reading(double[] values) => new() { Timestamp = DateTime.Now, ChannelValues = values };

    internal sealed class Fixture : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"calib_{Guid.NewGuid():N}.db");
        /// <summary>原始 CSV 写到临时目录，不进入用户的 %LocalAppData%。</summary>
        public string RawDir { get; } = Path.Combine(Path.GetTempPath(), $"calib_raw_{Guid.NewGuid():N}");
        public DataBus Bus { get; } = new();
        public DatabaseInitializer Database { get; private set; } = null!;
        public SqliteStorageService Storage { get; private set; } = null!;
        public OrthogonalityCalibrationViewModel Ortho { get; private set; } = null!;
        public SqliteCalibrationRepository Repository { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(IDialogService? dialogs = null,
            Func<DatabaseInitializer, SqliteCalibrationRepository>? repository = null)
        {
            var f = new Fixture();
            f.Database = new DatabaseInitializer(f._path);
            await f.Database.InitializeAsync();
            f.Storage = new SqliteStorageService(f.Database, f.Bus);
            f.Repository = repository?.Invoke(f.Database) ?? new SqliteCalibrationRepository(f.Database);
            f.Ortho = new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(), f.Repository, f.Bus, f.Storage, dialogs)
            {
                RawDataDirectory = f.RawDir,
            };
            return f;
        }

        /// <summary>与真实采集一致：先发布本次采集的通道单位，再出现当前连接。拟合采集只在这之后开始。</summary>
        public async Task PrepareLiveAsync(int channels)
        {
            await Bus.PublishAcquisitionStartingAsync(new SensorConfig
            {
                Type = SensorType.Generic, SampleRate = 10, ChannelCountOverride = channels,
                ChannelNamesOverride = Enumerable.Range(0, channels).Select(i => $"B{i}").ToArray(),
                ChannelUnitsOverride = Enumerable.Repeat("nT", channels).ToArray(),
            });
            Bus.PublishConnectionChanged(new TcpDeviceConnection(new ConnectionConfig { IpAddress = "127.0.0.1", Port = 9, AutoReconnect = false }));
        }

        public void Dispose()
        {
            Bus.PublishConnectionChanged(null);
            Ortho.Cleanup();
            Storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
            if (Directory.Exists(RawDir)) Directory.Delete(RawDir, recursive: true);
        }
    }

    private static void SaveScreenshot(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path); encoder.Save(stream);
    }

    private static async Task WaitForAsync(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.True(ready(), "等待界面状态更新超时");
    }

    private static void AssertSamples(IReadOnlyList<double[]> actual, params double[][] expected)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i]);
    }

    [Fact]
    public Task ContinuousCollection_CalculatesSavesAndShowsInLibrary_WithoutBindingErrors() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        var page = new CalibrationPage(vm, new SensorCalibrationViewModel(f.Repository));
        var window = new Window
        {
            Content = new CalibrationPageView { DataContext = page }, Width = 1280, Height = 860,
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
        };
        var shots = Environment.GetEnvironmentVariable("MAGNETOMETER_TEST_SCREENSHOTS");
        var errors = new StringWriter();
        using var listener = new TextWriterTraceListener(errors);
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        try
        {
            window.Show();
            await vm.EnsureLoadedAsync();
            Assert.True(vm.CanGoNext); // 默认已选单三轴
            vm.NextStepCommand.Execute(null);
            Assert.Equal(2, vm.CurrentStep);

            vm.StartCollectingCommand.Execute(null);
            Assert.False(vm.IsCollecting); // 未连接时不能开始拟合采集
            Assert.Contains("请先连接设备", vm.CollectionStatus);
            await f.PrepareLiveAsync(3);
            vm.StartCollectingCommand.Execute(null);
            Assert.True(vm.IsCollecting, vm.CollectionStatus);
            Assert.Equal("nT", vm.CollectedUnit);
            Assert.False(vm.CanGoNext);
            Assert.Contains("先结束采集", vm.StepGateText);
            // 开始采集即显示原始 CSV 的位置与文件名，可以打开。
            var rawPath = Assert.IsType<string>(vm.RawFilePath);
            Assert.Equal(f.RawDir, vm.RawFileDirectory);
            Assert.Equal(Path.GetFileName(rawPath), vm.RawFileName);
            Assert.EndsWith("_raw.csv", vm.RawFileName);
            Assert.True(File.Exists(rawPath));
            Assert.True(vm.OpenRawFileCommand.CanExecute(null));
            Assert.True(vm.OpenRawFileFolderCommand.CanExecute(null));
            Assert.Equal("写入中 · 0 行", vm.RawFileStatus);
            window.UpdateLayout(); await WpfTestHost.PumpAsync();
            const int count = 240;
            // 从后台线程发布，与真实接收线程一致。
            await Task.Run(() => { for (int i = 0; i < count; i++) f.Bus.PublishReading(Reading(DistortedSample(i, count))); });
            await WaitForAsync(() => vm.CollectedSampleCount == count);
            Assert.Equal(count, vm.CollectedData.Count);
            Assert.Equal($"写入中 · {count} 行", vm.RawFileStatus);
            await WpfTestHost.PumpAsync();
            if (!string.IsNullOrEmpty(shots)) SaveScreenshot((FrameworkElement)window.Content, Path.Combine(shots, "calib-step2-collecting.png"));
            vm.StopCollectingCommand.Execute(null);
            Assert.Equal($"采集已结束 · 共 {count} 行", vm.RawFileStatus);
            await WpfTestHost.PumpAsync();
            if (!string.IsNullOrEmpty(shots)) SaveScreenshot((FrameworkElement)window.Content, Path.Combine(shots, "calib-step2-stopped.png"));
            Assert.False(vm.RawFileFailed);
            var rawLines = File.ReadAllLines(rawPath);
            Assert.Equal(count, rawLines.Count(l => l.Length > 0 && char.IsDigit(l[0])));
            Assert.StartsWith($"{count},", rawLines[^1]);
            Assert.True(vm.SphericityCoverage > 80);
            Assert.NotNull(vm.DataValidation);
            Assert.True(vm.CanGoNext);
            window.UpdateLayout(); await WpfTestHost.PumpAsync();

            vm.NextStepCommand.Execute(null);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            var result = Assert.IsType<OrthoGroupResult>(vm.DisplayedResult);
            Assert.Equal("优秀", result.Rating);
            Assert.Equal("ok", result.Level);
            Assert.Equal(9, result.Matrix.Length);
            Assert.Equal(count, result.Quality.SampleCount);
            Assert.True(result.Quality.ResidualStd < 1, $"残差标准差 {result.Quality.ResidualStd}");
            Assert.True(vm.CanGoNext);
            window.UpdateLayout(); await WpfTestHost.PumpAsync();

            vm.NextStepCommand.Execute(null);
            vm.ProfileName = "测试探头";
            await vm.SaveProfileCommand.ExecuteAsync(null);
            Assert.Contains("配置库", vm.SaveStatus);
            Assert.DoesNotContain("应用", vm.SaveStatus);
            var saved = Assert.Single(vm.Library.SavedProfiles);
            Assert.Equal("测试探头", saved.Name);
            Assert.Equal(count, saved.SampleCount);

            page.SelectedTab = CalibrationPage.LibraryTab;
            vm.Library.SelectedSavedProfile = saved;
            Assert.True(vm.Library.ExportSelectedProfileCsvCommand.CanExecute(null));
            window.UpdateLayout(); await WpfTestHost.PumpAsync();
            Assert.DoesNotContain("System.Windows.Data Error", errors.ToString());
        }
        finally
        {
            window.Close();
            PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
        }
    });

    [Fact]
    public Task ManualPoints_RecordUndoClearAndLinkBarRequest() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        vm.CurrentStep = 2;
        vm.SelectedMode = CalibrationCollectionMode.Manual48;
        await f.PrepareLiveAsync(6);
        vm.StartCollectingCommand.Execute(null);
        Assert.True(f.Bus.ManualOrthoState.IsActive);
        Assert.True(vm.Guide.Slots[0].IsCurrent);

        vm.RecordCurrentPointCommand.Execute(null);
        Assert.Equal(0, vm.CollectedSampleCount); // 还没有读数
        // 每点是最近 10 条读数的均值：不足 10 条时页面、链路条两个入口都不记录。
        for (int i = 0; i < 5; i++) f.Bus.PublishReading(Reading([1, 2, 3, 4, 5, 6]));
        vm.RecordCurrentPointCommand.Execute(null);
        f.Bus.RaiseManualOrthoRecord();
        Assert.Equal(0, vm.CollectedSampleCount);
        Assert.Contains("5/10", vm.CollectionStatus);
        Assert.False(vm.ManualState.HasEnoughBuffer);
        void Fill() { for (int i = 0; i < 10; i++) f.Bus.PublishReading(Reading([1, 2, 3, 4, 5, 6 + i])); }
        Fill();
        vm.RecordCurrentPointCommand.Execute(null);
        // 每点只用上一次记录之后的新读数：没有新读数时两个入口都不能用同一批读数再记一点。
        vm.RecordCurrentPointCommand.Execute(null);
        f.Bus.RaiseManualOrthoRecord();
        Assert.Equal(1, vm.CollectedSampleCount);
        Fill();
        f.Bus.RaiseManualOrthoRecord(); // 链路条上的“记录当前点”
        Fill();
        f.Bus.RaiseManualOrthoRecord();
        Assert.Equal(3, vm.CollectedSampleCount);
        Assert.Equal(3, f.Bus.ManualOrthoState.PointsRecorded);
        Assert.Equal([true, true, true, false], vm.Guide.Slots.Take(4).Select(s => s.IsRecorded));
        Assert.Equal(3, Assert.Single(vm.Guide.Slots, s => s.IsCurrent).Point);
        Assert.Equal([1d, 2, 3], vm.CollectedData[0]);

        vm.UndoLastPointCommand.Execute(null);
        Assert.Equal(2, vm.CollectedSampleCount);
        Assert.Equal(2, vm.CollectedData.Count);
        vm.ClearManualPointsCommand.Execute(null);
        Assert.Equal(0, vm.CollectedSampleCount);
        Assert.False(vm.UndoLastPointCommand.CanExecute(null));

        for (int i = 0; i < 3; i++) { Fill(); vm.RecordCurrentPointCommand.Execute(null); }
        Assert.Equal(vm.RawFilePath, f.Bus.ManualOrthoState.RawFilePath);
        vm.StopCollectingCommand.Execute(null);
        Assert.False(f.Bus.ManualOrthoState.IsActive);
        Assert.Equal(3, vm.CollectedSampleCount);
        // 原始 CSV 只追加：撤销、清空前写入的 3 行仍在，加上之后的 3 行。
        Assert.Equal("采集已结束 · 共 6 行", vm.RawFileStatus);
        // 退订前已在进行的读数回调在停止之后才执行：不能把链路条状态改回“采集中”。
        vm.Collector.OnReadingReceived(Reading([1, 2, 3, 4, 5, 6]));
        Assert.False(f.Bus.ManualOrthoState.IsActive);
        // 停止后链路条的请求不再记录。
        f.Bus.RaiseManualOrthoRecord();
        Assert.Equal(3, vm.CollectedSampleCount);
        await WpfTestHost.PumpAsync();
    });

    [Fact]
    public Task ManualDualPoints_KeepGroupsAlignedAndRawCsvRecordsUndoAndClear() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        vm.CurrentStep = 2;
        vm.SelectedMode = CalibrationCollectionMode.Manual48;
        await f.PrepareLiveAsync(6);
        vm.StartCollectingCommand.Execute(null);
        Assert.True(vm.IsCollecting, vm.CollectionStatus);
        var rawPath = Assert.IsType<string>(vm.RawFilePath);
        // 每个点是最近 10 条读数的均值：送满 10 条同一方位的读数再记录，第二组比第一组大 10。
        void RecordPoint(double v)
        {
            for (int i = 0; i < 10; i++) f.Bus.PublishReading(Reading([v, v + 1, v + 2, v + 10, v + 11, v + 12]));
            vm.RecordCurrentPointCommand.Execute(null);
        }

        foreach (var v in new double[] { 100, 200, 300 }) RecordPoint(v);
        AssertSamples(vm.CollectedData, [100, 101, 102], [200, 201, 202], [300, 301, 302]);
        AssertSamples(vm.SnapshotSecondGroupSamples(), [110, 111, 112], [210, 211, 212], [310, 311, 312]);
        // 撤销与清空同时作用于两组，第二组始终与第一组逐点对应。
        vm.UndoLastPointCommand.Execute(null);
        AssertSamples(vm.CollectedData, [100, 101, 102], [200, 201, 202]);
        AssertSamples(vm.SnapshotSecondGroupSamples(), [110, 111, 112], [210, 211, 212]);
        vm.ClearManualPointsCommand.Execute(null);
        Assert.Empty(vm.CollectedData);
        Assert.Empty(vm.SnapshotSecondGroupSamples());
        foreach (var v in new double[] { 400, 500 }) RecordPoint(v);
        AssertSamples(vm.CollectedData, [400, 401, 402], [500, 501, 502]);
        AssertSamples(vm.SnapshotSecondGroupSamples(), [410, 411, 412], [510, 511, 512]);
        vm.StopCollectingCommand.Execute(null);
        Assert.Equal("采集已结束 · 共 5 行", vm.RawFileStatus);

        var lines = File.ReadAllLines(rawPath);
        Assert.Contains("# Sensor Type         : DualTriaxialFluxgate", lines);
        Assert.Contains("# Unit                : nT", lines);
        Assert.Contains("# Collection Mode     : Manual48", lines);
        Assert.Contains("# Source Channels     : X1=B0, Y1=B1, Z1=B2, X2=B3, Y2=B4, Z2=B5", lines);
        var body = lines.SkipWhile(l => !l.StartsWith("point_index,")).ToArray();
        Assert.Equal("point_index,timestamp,X1,Y1,Z1,X2,Y2,Z2", body[0]);
        // 时间戳之外逐行核对。原始 CSV 只追加：撤销、清空写成注释行，已写的行不改，行号接着已写入的行数。
        static string WithoutTimestamp(string line)
        {
            if (line.StartsWith('#')) return "# " + line.Split(' ', 4)[3];
            var fields = line.Split(',');
            Assert.True(DateTime.TryParseExact(fields[1], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _), line);
            return string.Join(",", fields.Where((_, i) => i != 1));
        }
        Assert.Equal(
        [
            "1,100,101,102,110,111,112",
            "2,200,201,202,210,211,212",
            "3,300,301,302,310,311,312",
            "# 已撤销第 3 点",
            "# 已清空之前的 2 点，重新记录",
            "4,400,401,402,410,411,412",
            "5,500,501,502,510,511,512",
        ], body.Skip(1).Select(WithoutTimestamp));
    });

    /// <summary>手动记录一批点：每点送满 10 条同一方位的读数再记录。</summary>
    private static async Task CollectManualAsync(Fixture f, IEnumerable<double[]> points)
    {
        var vm = f.Ortho;
        var channels = vm.IsDualSensor ? 6 : 3;
        vm.CurrentStep = 2;
        vm.SelectedMode = CalibrationCollectionMode.Manual48;
        await f.PrepareLiveAsync(channels);
        if (vm.IsJoint)
        {
            // 测试协议只有 B0…B5，明确指定两组三轴，不按列序猜测。
            (vm.Fitting.FitX1, vm.Fitting.FitY1, vm.Fitting.FitZ1) = (0, 1, 2);
            (vm.Fitting.FitX2, vm.Fitting.FitY2, vm.Fitting.FitZ2) = (3, 4, 5);
        }
        vm.StartCollectingCommand.Execute(null);
        Assert.True(vm.IsCollecting, vm.CollectionStatus);
        foreach (var point in points)
        {
            for (int i = 0; i < 10; i++) f.Bus.PublishReading(Reading(point));
            vm.RecordCurrentPointCommand.Execute(null);
        }
    }

    [Fact]
    public Task JointFitting_UsesProbeNumbersAndRequiresExplicitAxesForUnknownNames() =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await Fixture.CreateAsync();
            var vm = f.Ortho;
            vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
            await f.PrepareLiveAsync(6); // B0…B5，独立模式保留既有顺序建议
            Assert.True(vm.Fitting.IsValid);
            vm.JointMode = true;
            Assert.False(vm.Fitting.IsValid);

            var id = await f.Storage.StartSessionAsync("reversed", new SensorConfig
            {
                Type = SensorType.Generic, ChannelCountOverride = 6,
                ChannelNamesOverride = ["X2", "X1", "Y2", "Y1", "Z2", "Z1"],
                ChannelUnitsOverride = Enumerable.Repeat("nT", 6).ToArray()
            }, new ConnectionConfig());
            await f.Storage.SaveReadingsAsync([new MagnetometerReading
            {
                Timestamp = DateTime.UtcNow, SessionId = id, ChannelValues = [10, 1, 20, 2, 30, 3]
            }]);
            await f.Storage.EndSessionAsync(id);
            await vm.LoadSessionDataAsync(Assert.Single(await f.Storage.GetSessionsAsync()));
            Assert.Equal([1, 3, 5, 0, 2, 4], vm.Fitting.SelectedMap());
            Assert.Equal([1d, 2, 3], Assert.Single(vm.CollectedData));
            Assert.Equal([10d, 20, 30], Assert.Single(vm.SnapshotSecondGroupSamples()));
        });

    // A、B 与 DualProbeCalculatorTests 同一组畸变球面。A 先出现，但探头编号为 2。
    private static double[] ReversedPair(int i)
    {
        double phi = i * Math.PI * (3 - Math.Sqrt(5)), z = 48000 * (1 - 2.0 * (i + .5) / 100);
        double radius = Math.Sqrt(48000d * 48000 - z * z), x = radius * Math.Cos(phi), y = radius * Math.Sin(phi);
        return [1.012 * x - .005 * y + 125, .995 * y + .002 * z - 65,
            .99 * y + .003 * z - 80, -1.01 * x - .004 * z + 66, z + 97, 1.003 * z - 211];
    }

    private static async Task<SessionInfo> LoadPairsAsync(Fixture f, string[] names)
    {
        var id = await f.Storage.StartSessionAsync("pairs", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 6, ChannelNamesOverride = names,
            ChannelUnitsOverride = Enumerable.Repeat("nT", 6).ToArray()
        }, new ConnectionConfig());
        var start = DateTime.UtcNow;
        await f.Storage.SaveReadingsAsync(Enumerable.Range(0, 100).Select(i => new MagnetometerReading
        {
            SessionId = id, Timestamp = start.AddSeconds(i), ChannelValues = ReversedPair(i)
        }).ToList());
        await f.Storage.EndSessionAsync(id);
        var session = Assert.Single(await f.Storage.GetSessionsAsync());
        await f.Ortho.LoadSessionDataAsync(session);
        return session;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReversedSession_SwitchingModesFitsAndReplaysByProbeNumber(bool jointFirst) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await Fixture.CreateAsync();
            var vm = f.Ortho;
            vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
            vm.JointMode = jointFirst;
            vm.NextStepCommand.Execute(null);
            var session = await LoadPairsAsync(f, ["X2", "X1", "Y2", "Y1", "Z2", "Z1"]);
            Assert.Equal(100, vm.CollectedSampleCount);
            var raw = ReversedPair(0);
            if (!jointFirst)
            {
                Assert.Equal([0, 2, 4, 1, 3, 5], vm.Fitting.SelectedMap());
                Assert.Equal([raw[0], raw[2], raw[4]], vm.CollectedData[0]);
                vm.PreviousStepCommand.Execute(null);
                Assert.Equal(1, vm.CurrentStep);
                vm.JointMode = true;
                vm.NextStepCommand.Execute(null);
                await WaitForAsync(() => vm.CanGoNext);
            }
            vm.ReferenceInput = "48000";
            vm.NextStepCommand.Execute(null);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            Assert.True(vm.JointResult?.BatchPassed, vm.CalculationStatus);
            vm.NextStepCommand.Execute(null);
            Assert.Equal(4, vm.CurrentStep);
            vm.ProfileName = "numbered";
            await vm.SaveProfileCommand.ExecuteAsync(null);
            var profile = Assert.Single(await f.Repository.GetOrthogonalityProfilesAsync());

            using var history = new HistoryPlaybackViewModel(f.Storage, f.Bus, new OrthogonalityCorrector(), f.Repository);
            await history.LoadSessionByIdAsync(session.Id);
            history.SelectedOrthogonalityProfile = profile;
            history.IsOrthogonalityCorrectionEnabled = true;
            var shown = new List<MagnetometerReading>();
            f.Bus.ProcessedReadingReceived += shown.Add;
            history.SeekTo(0);
            var replay = Assert.Single(shown).ChannelValues;
            history.StopCommand.Execute(null);
            Assert.Equal(("1,3,5", "0,2,4"), (history.FirstChannelIndices, history.SecondChannelIndices));
            Assert.Equal(-65, profile.Offset[0], 4);
            Assert.Equal(125, profile.Joint!.Second.Offset[0], 4);
            Assert.Equal(1, profile.Joint.Rotation[1], 5);
            Assert.Equal(-1, profile.Joint.Rotation[3], 5);
            Assert.All(profile.Joint.Translation, shift => Assert.Equal(0, shift, 4));
            Assert.Equal([1, 3, 5, 0, 2, 4], vm.Fitting.SelectedMap());
            Assert.Equal([raw[1], raw[3], raw[5]], vm.CollectedData[0]);
            Assert.Equal([raw[0], raw[2], raw[4]], vm.SnapshotSecondGroupSamples()[0]);
            for (int axis = 0; axis < 6; axis += 2) Assert.Equal(replay[axis + 1], replay[axis], 4);
            Assert.Equal(47520, replay[5], 4);
            Assert.Equal(raw, (await f.Storage.GetReadingsAsync(session.Id))[0].ChannelValues);

            // 联合切回独立，恢复按出现顺序的旧行为；旧解和已保存标记不跟着切换。
            for (int i = 0; i < 3; i++) vm.PreviousStepCommand.Execute(null);
            Assert.Equal(1, vm.CurrentStep);
            vm.JointMode = false;
            vm.NextStepCommand.Execute(null);
            await WaitForAsync(() => vm.CanGoNext);
            Assert.Null(vm.JointResult);
            Assert.Null(vm.SavedProfile);
            Assert.Equal([0, 2, 4, 1, 3, 5], vm.Fitting.SelectedMap());
            Assert.Equal([raw[0], raw[2], raw[4]], vm.CollectedData[0]);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            Assert.Equal(125, vm.CalculationResult!.Parameters.Offset[0], 4);
            Assert.Equal(-65, vm.SecondCalculationResult!.Parameters.Offset[0], 4);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AmbiguousSession_SwitchRequiresExplicitAxesBeforeCalculationAndSave(bool duplicate) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await Fixture.CreateAsync();
            var vm = f.Ortho;
            vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
            vm.NextStepCommand.Execute(null);
            await LoadPairsAsync(f, duplicate ? ["X1", "X1", "Y2", "Y1", "Z2", "Z1"] : ["a", "b", "c", "d", "e", "f"]);
            Assert.True(vm.CanGoNext);
            vm.PreviousStepCommand.Execute(null);
            vm.JointMode = true;
            vm.NextStepCommand.Execute(null);
            vm.NextStepCommand.Execute(null);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            await vm.SaveProfileCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.CurrentStep);
            Assert.False(vm.CanGoNext);
            Assert.False(vm.Fitting.IsValid);
            Assert.Null(vm.JointResult);
            Assert.Null(vm.SavedProfile);
            Assert.Empty(await f.Repository.GetOrthogonalityProfilesAsync());
            Assert.Equal(6, vm.Fitting.Options.Select(o => o.Label).Distinct().Count());

            (vm.Fitting.FitX1, vm.Fitting.FitY1, vm.Fitting.FitZ1) = (1, 3, 5);
            (vm.Fitting.FitX2, vm.Fitting.FitY2, vm.Fitting.FitZ2) = (0, 2, 4);
            await WaitForAsync(() => vm.CanGoNext);
            vm.NextStepCommand.Execute(null);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            Assert.True(vm.JointResult?.BatchPassed, vm.CalculationStatus);
            Assert.Equal(-65, vm.CalculationResult!.Parameters.Offset[0], 4);
            Assert.Equal(125, vm.SecondCalculationResult!.Parameters.Offset[0], 4);
            vm.NextStepCommand.Execute(null);
            vm.ProfileName = "custom";
            await vm.SaveProfileCommand.ExecuteAsync(null);
            var saved = Assert.Single(await f.Repository.GetOrthogonalityProfilesAsync());
            Assert.NotNull(saved.Joint);
            Assert.Equal(FittedProbe.Manual, saved.Probe);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task IndependentOrder_SavedPairSurvivesReloadPlaybackAndCsv(bool switchBack) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await Fixture.CreateAsync();
            var vm = f.Ortho;
            vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
            vm.JointMode = switchBack;
            vm.NextStepCommand.Execute(null);
            var session = await LoadPairsAsync(f, ["X2", "X1", "Y2", "Y1", "Z2", "Z1"]);
            vm.ReferenceInput = "48000";
            if (switchBack)
            {
                vm.NextStepCommand.Execute(null);
                await vm.RunCalculationCommand.ExecuteAsync(null);
                Assert.True(vm.JointResult?.BatchPassed);
                vm.PreviousStepCommand.Execute(null);
                vm.PreviousStepCommand.Execute(null);
                vm.JointMode = false;
                vm.NextStepCommand.Execute(null);
                await WaitForAsync(() => vm.CanGoNext);
            }
            Assert.Equal([0, 2, 4, 1, 3, 5], vm.Fitting.SelectedMap());
            vm.NextStepCommand.Execute(null);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            vm.NextStepCommand.Execute(null);
            Assert.Equal(4, vm.CurrentStep);
            Assert.Contains("第一组（探头 2）", vm.DualSaveHint);
            Assert.Contains("第二组（探头 1）", vm.DualSaveHint);
            vm.ProfileName = "P";
            await vm.SaveProfileCommand.ExecuteAsync(null);

            var repository = new SqliteCalibrationRepository(f.Database);
            var profiles = await repository.GetOrthogonalityProfilesAsync();
            var first = Assert.Single(profiles, p => p.Name == "P");
            var second = Assert.Single(profiles, p => p.Name == "P_第二组");
            Assert.Equal(125, first.Offset[0], 4);
            Assert.Equal(-65, second.Offset[0], 4);
            Assert.Equal(FittedProbe.Probe2, first.Probe);
            Assert.Equal(FittedProbe.Probe1, second.Probe);
            var corrector = new OrthogonalityCorrector();
            using var history = new HistoryPlaybackViewModel(f.Storage, f.Bus, corrector, repository);
            await history.LoadSessionByIdAsync(session.Id);
            history.SelectedOrthogonalityProfile = first;
            history.SelectedSecondProfile = second;
            history.IsOrthogonalityCorrectionEnabled = true;
            var shown = new List<MagnetometerReading>();
            f.Bus.ProcessedReadingReceived += shown.Add;
            history.SeekTo(0);
            history.StopCommand.Execute(null);

            Directory.CreateDirectory(f.RawDir);
            var path = Path.Combine(f.RawDir, "independent.csv");
            var dialogs = new FakeDialogService { ConfirmAnswer = true, SaveFilePath = path };
            var engine = new AcquisitionEngine(f.Bus, f.Storage);
            var sessions = new SessionListViewModel(f.Storage, new CsvExporter(f.Storage),
                engine, corrector, repository, dialogs)
            {
                SelectedSession = session, SelectedCorrectionProfile = first, SelectedCorrectionProfileSecond = second
            };
            await sessions.ApplyBatchCorrectionCommand.ExecuteAsync(session);
            var saved = await f.Storage.GetCorrectedReadingsAsync(session.Id);
            var exported = (await File.ReadAllLinesAsync(path)).Skip(1).Select(line =>
                line.Split(',').Skip(1).Take(6).Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray()).ToArray();
            var originals = await f.Storage.GetReadingsAsync(session.Id);
            var playback = Assert.Single(shown);
            Assert.Equal(100, saved.Count);
            Assert.Equal(100, exported.Length);
            Assert.Equal(100, originals.Count);
            static string Z(double[] values) => FormattableString.Invariant($"Z1={values[5]:F2}, Z2={values[4]:F2}");
            Assert.True(Math.Abs(playback.ChannelValues[5] - 47520) < .001,
                $"要求两轴 47520 nT，回放 {Z(playback.ChannelValues)}，落库 {Z(saved[0].CorrectedValues)}，CSV {Z(exported[0])}");
            Assert.Equal(("0,2,4", "1,3,5"), (history.FirstChannelIndices, history.SecondChannelIndices));
            Assert.Equal(ReversedPair(0), playback.OriginalChannelValues);
            Assert.Equal(saved[0].CorrectedValues, playback.ChannelValues);
            Assert.Contains("P' [0,2,4]", Assert.Single(dialogs.Confirmations).Message);
            Assert.Contains("P_第二组' [1,3,5]", dialogs.Confirmations[0].Message);

            // 重载后直接选择 P 和 P_第二组，真实 ASCII 解析器在连接返回前接收同一首帧。
            var protocol = ProtocolConfig.CreateDefaultAsciiDualTriaxial();
            for (int i = 0; i < 6; i++) protocol.FieldMappings[i].Name = session.ChannelNames[i];
            var frame = string.Join(",", ReversedPair(0).Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
            var factory = new JointCorrectionWorkflowTests.FirstFrameFactory
            { Frame = System.Text.Encoding.ASCII.GetBytes(frame + "\r\n") };
            var live = new ConnectionViewModel(factory, engine, repository)
            {
                ProtocolConfig = protocol, ActiveOrthogonalityProfile = first, SecondOrthogonalityProfile = second,
                IsOrthogonalityCorrectionEnabled = true
            };
            shown.Clear();
            await live.ConnectCommand.ExecuteAsync(null);
            Assert.True(engine.IsConnected, live.LastError);
            string liveId = engine.SaveState.SessionId!;
            await live.StopAcquisitionAsync();
            Assert.Equal(playback.ChannelValues, Assert.Single(shown).ChannelValues);
            Assert.Equal(ReversedPair(0), Assert.Single(await f.Storage.GetReadingsAsync(liveId)).ChannelValues);
            for (int i = 0; i < 100; i++)
            {
                var z = 48000 * (1 - 2.0 * (i + .5) / 100);
                double phi = i * Math.PI * (3 - Math.Sqrt(5)), radius = Math.Sqrt(48000d * 48000 - z * z);
                double x = radius * Math.Cos(phi), y = radius * Math.Sin(phi);
                double[] expected = [x, y, y, -x, z, z];
                for (int axis = 0; axis < 6; axis++)
                {
                    Assert.Equal(expected[axis], saved[i].CorrectedValues[axis], 4);
                    Assert.Equal(expected[axis], exported[i][axis], 4);
                }
                Assert.Equal(ReversedPair(i), originals[i].ChannelValues);
                Assert.False(originals[i].IsOrthogonalityCorrected);
            }
        });

    private sealed class DelayedWrites(DatabaseInitializer db, int failAt = 0)
        : SqliteCalibrationRepository(db), ICalibrationRepository
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        async Task ICalibrationRepository.SaveOrthogonalityProfileAsync(OrthogonalityParams profile)
        {
            int call = ++Calls;
            if (call == 1) await Release.Task;
            if (call == failAt) throw new IOException("模拟写入失败");
            await SaveOrthogonalityProfileAsync(profile);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task DelayedIndependentSave_NeverBorrowsRejectedJointParametersOrOverwritesNewState(int failAt) =>
        WpfTestHost.RunAsync(async () =>
        {
            var dialogs = new FakeDialogService();
            using var f = await Fixture.CreateAsync(dialogs, db => new DelayedWrites(db, failAt));
            var writes = Assert.IsType<DelayedWrites>(f.Repository);
            var vm = f.Ortho;
            vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
            vm.SensorSerial = "old-device";
            vm.ProfileName = "old";
            vm.ProfileNotes = "old-note";
            var first = Enumerable.Range(0, 103).Select(i => DistortedSample(i, 103)).ToList();
            var second = first.Select(p => new[] { p[1] + 3, -p[0], p[2] }).ToList();
            second[3] = second[3].Select(v => v * 1.5).ToArray();
            vm.ReplaceSamples(first, second, "nT", 6);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            var original = Assert.IsType<OrthogonalityResult>(vm.SecondCalculationResult).Parameters;
            var oldOffset = original.Offset.ToArray();
            var pending = vm.SaveProfileCommand.ExecuteAsync(null);
            Assert.Equal(1, writes.Calls);
            try
            {
                original.Offset[0] += 55;
                vm.JointMode = true;
                vm.SensorSerial = "new-device";
                vm.ProfileName = "new";
                vm.ProfileNotes = "new-note";
                await vm.RunCalculationCommand.ExecuteAsync(null);
                Assert.True(vm.JointResult!.ValidPassed, vm.CalculationStatus);
                Assert.False(vm.JointResult.BatchPassed);
            }
            finally { writes.Release.TrySetResult(); await pending; }

            var saved = await writes.GetOrthogonalityProfilesAsync();
            if (failAt == 0)
            {
                Assert.Equal(2, saved.Count);
                var other = Assert.Single(saved, p => p.Id == original.Id);
                Assert.Equal("old_第二组", other.Name);
                Assert.Equal(oldOffset, other.Offset);
                Assert.All(saved, p => Assert.Equal("old-device", p.SensorSerial));
                var record = Assert.Single(await writes.GetOrthogonalityHistoryAsync("old-device"));
                Assert.Equal("old-note", record.Notes);
            }
            else
            {
                Assert.Empty(saved);
                Assert.Contains("模拟写入失败", Assert.Single(dialogs.Notifications).Message);
            }
            Assert.Null(vm.SavedProfile);
            Assert.Null(vm.SavedSecondProfile);
            Assert.Empty(vm.SaveStatus);
            Assert.False(vm.JointResult!.BatchPassed);
        });

    [Fact]
    public Task DelayedJointSave_FreezesNestedArraysAndHistoryBeforeRecalculation() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync(repository: db => new DelayedWrites(db));
        var writes = Assert.IsType<DelayedWrites>(f.Repository);
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        vm.JointMode = true;
        vm.SensorSerial = "pair";
        vm.ProfileNotes = "first solution";
        var data = Enumerable.Range(0, 101).Select(i => DistortedSample(i, 101)).ToList();
        vm.ReplaceSamples(data, data, "nT", 6);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.True(vm.JointResult?.BatchPassed, vm.CalculationStatus);
        var alignment = vm.JointResult!.Alignment!;
        var expected = (alignment.Second.Offset[0], alignment.Rotation[0], alignment.Translation[0]);
        var pending = vm.SaveProfileCommand.ExecuteAsync(null);
        try
        {
            alignment.Second.Offset[0] += 2;
            alignment.Rotation[0] = -2;
            alignment.Translation[0] += 10;
            vm.ProfileNotes = "second solution";
            vm.ReferenceInput = "51000";
            await vm.RunCalculationCommand.ExecuteAsync(null);
        }
        finally { writes.Release.TrySetResult(); await pending; }

        var saved = Assert.Single(await writes.GetOrthogonalityProfilesAsync());
        Assert.Equal(expected, (saved.Joint!.Second.Offset[0], saved.Joint.Rotation[0], saved.Joint.Translation[0]));
        Assert.Equal("first solution", Assert.Single(await writes.GetOrthogonalityHistoryAsync("pair")).Notes);
        Assert.Null(vm.SavedProfile);
        Assert.Null(vm.SavedSecondProfile);
        Assert.Empty(vm.SaveStatus);
        Assert.Equal(51000, vm.JointResult!.ReferenceField);
    });

    [Fact]
    public Task SaveProfile_RejectsReentryAndReportsSecondWriteFailure() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync(repository: db => new DelayedWrites(db, 2));
        var writes = Assert.IsType<DelayedWrites>(f.Repository);
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        var data = Enumerable.Range(0, 108).Select(i => DistortedSample(i, 108)).ToList();
        vm.ReplaceSamples(data, data, "nT", 6);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        var pending = vm.SaveProfileCommand.ExecuteAsync(null);
        try
        {
            await vm.SaveProfileCommand.ExecuteAsync(null);
            Assert.Equal(1, writes.Calls);
            Assert.False(vm.SaveProfileCommand.CanExecute(null));
        }
        finally { writes.Release.TrySetResult(); await pending; }
        Assert.Equal(2, writes.Calls);
        Assert.Equal(Assert.Single(await writes.GetOrthogonalityProfilesAsync()).Id, vm.SavedProfile?.Id);
        Assert.Null(vm.SavedSecondProfile);
        Assert.Contains("第一组已保存", vm.SaveStatus);
        Assert.Contains("模拟写入失败", vm.SaveStatus);
        Assert.True(vm.SaveProfileCommand.CanExecute(null));
        await vm.SaveProfileCommand.ExecuteAsync(null);
        Assert.Equal(2, (await writes.GetOrthogonalityProfilesAsync()).Count);
    });

    [Fact]
    public Task SaveProfile_ValidatesBothGroupsBeforeFirstWrite() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        var data = Enumerable.Range(0, 108).Select(i => DistortedSample(i, 108)).ToList();
        vm.ReplaceSamples(data, data, "nT", 6);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        vm.SecondCalculationResult!.Parameters.Offset[0] = double.NaN;
        await vm.SaveProfileCommand.ExecuteAsync(null);
        Assert.Empty(await f.Repository.GetOrthogonalityProfilesAsync());
        Assert.Contains("失败", vm.SaveStatus);
    });

    [Theory]
    [InlineData("record")]
    [InlineData("cancel")]
    [InlineData("layout")]
    public Task JointManual_AfterIndependentCollectionPreservesConfirmedMap(string action) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await Fixture.CreateAsync();
            var vm = f.Ortho;
            vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
            vm.SelectedMode = CalibrationCollectionMode.Manual48;
            vm.NextStepCommand.Execute(null);
            await f.PrepareLiveAsync(6); // B0…B5 不含探头编号，手选交错的六轴。
            void Confirm()
            {
                (vm.Fitting.FitX1, vm.Fitting.FitY1, vm.Fitting.FitZ1) = (0, 2, 4);
                (vm.Fitting.FitX2, vm.Fitting.FitY2, vm.Fitting.FitZ2) = (1, 3, 5);
            }
            void Send(int point, bool anomaly = false)
            {
                var a = DistortedSample(point, 48);
                for (int i = 0; i < 10; i++)
                    f.Bus.PublishReading(Reading([a[0], a[1] + 80, a[1], -a[0] + 120,
                        a[2], a[2] + 90 + (anomaly ? 26000 : 0)]));
            }
            Confirm();
            vm.StartCollectingCommand.Execute(null);
            for (int i = 0; i < 48; i++)
            {
                Send(i, i == 3);
                await vm.RecordCurrentPointCommand.ExecuteAsync(null);
            }
            vm.StopCollectingCommand.Execute(null);
            vm.PreviousStepCommand.Execute(null);
            vm.JointMode = true;
            vm.NextStepCommand.Execute(null);
            Assert.False(vm.CanGoNext);
            Confirm();
            vm.NextStepCommand.Execute(null);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            Assert.Equal(4, vm.SelectedJointPoint?.Number);
            var partial = Assert.IsType<DualProbeResult>(vm.JointResult);
            Assert.False(partial.BatchPassed);
            var old = vm.SnapshotSecondGroupSamples()[3];
            vm.RetakePointCommand.Execute(null);
            Assert.True(vm.IsCollecting);
            if (action == "layout")
            {
                f.Bus.PublishConnectionChanged(null);
                await f.PrepareLiveAsync(7);
                vm.StopCollectingCommand.Execute(null);
                Assert.True(vm.FittingMapMismatch);
                Assert.Equal(7, vm.Fitting.Options.Count);
                vm.RetakePointCommand.Execute(null);
                Assert.False(vm.IsCollecting);
                Assert.Same(old, vm.SnapshotSecondGroupSamples()[3]);
                await vm.RunCalculationCommand.ExecuteAsync(null);
                Assert.Null(vm.JointResult);
                Assert.False(vm.CanGoNext);
                return;
            }
            if (action == "cancel")
            {
                vm.StopCollectingCommand.Execute(null);
                Assert.Same(partial, vm.JointResult);
                Assert.Same(old, vm.SnapshotSecondGroupSamples()[3]);
                Assert.Equal([0, 2, 4, 1, 3, 5], vm.Fitting.SelectedMap());
                vm.RetakePointCommand.Execute(null);
                Assert.True(vm.IsCollecting);
            }
            Send(3);
            await vm.RecordCurrentPointCommand.ExecuteAsync(null);
            Assert.True(vm.JointResult?.BatchPassed, vm.CalculationStatus);
            Assert.NotSame(old, vm.SnapshotSecondGroupSamples()[3]);
            Assert.Equal([0, 2, 4, 1, 3, 5], vm.Fitting.SelectedMap());
            Assert.True(vm.CanGoNext);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            Assert.True(vm.JointResult?.BatchPassed, vm.CalculationStatus);
        });

    [Fact]
    public Task JointManual_RetakesOneSynchronousPairAndOnlySavesAnAcceptedBatch() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        vm.JointMode = true;
        double[] Pair(int i)
        {
            var a = DistortedSample(i, 48);
            return [.. a, a[1] + 80, -a[0] + 120, a[2] + 90];
        }
        var input = Enumerable.Range(0, 48).Select(Pair).ToArray();
        input[3][5] += 26000;
        await CollectManualAsync(f, input);
        vm.StopCollectingCommand.Execute(null);
        var originalPath = vm.RawFilePath!;
        var originalCsv = File.ReadAllText(originalPath);
        var first = vm.CollectedData.ToArray();
        var second = vm.SnapshotSecondGroupSamples();
        vm.NextStepCommand.Execute(null);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        var partial = Assert.IsType<DualProbeResult>(vm.JointResult);
        Assert.True(partial.ValidPassed, vm.CalculationStatus);
        Assert.False(partial.BatchPassed);
        Assert.Equal(47, partial.ValidCount);
        Assert.Equal(4, vm.SelectedJointPoint?.Number);
        Assert.Contains("估算", vm.JointReference);
        Assert.False(vm.CanGoNext);
        vm.NextStepCommand.Execute(null);
        Assert.Equal(3, vm.CurrentStep);
        await vm.SaveProfileCommand.ExecuteAsync(null);
        Assert.Empty(await f.Repository.GetOrthogonalityProfilesAsync());

        // 旧缓冲、选择其他姿态或不足十条新样本都不能改动原批次。
        Assert.True(vm.RetakePointCommand.CanExecute(null));
        vm.RetakePointCommand.Execute(null);
        Assert.Equal(2, vm.CurrentStep);
        Assert.Equal(3, vm.Collector.CurrentPoint);
        Assert.Equal(0, vm.Collector.BufferedCount);
        Assert.False(vm.Collector.SelectPoint(18));
        Assert.False(vm.Collector.SkipPoint());
        Assert.Null(vm.Collector.ClearPoints());
        Assert.Null(vm.Collector.UndoLastPoint());
        for (int i = 0; i < 9; i++) f.Bus.PublishReading(Reading(Pair(3)));
        await vm.RecordCurrentPointCommand.ExecuteAsync(null);
        Assert.Same(partial, vm.JointResult);
        Assert.Same(second[3], vm.SnapshotSecondGroupSamples()[3]);
        vm.StopCollectingCommand.Execute(null);
        Assert.Equal(3, vm.CurrentStep);
        Assert.Same(partial, vm.JointResult);
        vm.RetakePointCommand.Execute(null);
        Assert.Equal(0, vm.Collector.BufferedCount);
        for (int i = 0; i < 10; i++) f.Bus.PublishReading(Reading(Pair(3)));
        await vm.RecordCurrentPointCommand.ExecuteAsync(null);
        Assert.False(vm.IsCollecting);
        Assert.Equal(3, vm.CurrentStep);
        Assert.NotSame(partial, vm.JointResult);
        Assert.True(vm.JointResult!.BatchPassed, vm.CalculationStatus);
        Assert.True(vm.CanGoNext);
        Assert.Equal(Enumerable.Range(0, 48), vm.ManualPointRecords().Select(p => p.Point));
        var renewed = vm.SnapshotSecondGroupSamples();
        for (int i = 0; i < 48; i++)
        {
            if (i == 3) continue;
            Assert.Same(first[i], vm.CollectedData[i]);
            Assert.Same(second[i], renewed[i]);
        }
        Assert.NotSame(first[3], vm.CollectedData[3]);
        Assert.NotSame(second[3], renewed[3]);
        Assert.Equal(Pair(3)[5], renewed[3][2], 6);
        Assert.Equal(originalCsv, File.ReadAllText(originalPath));
        Assert.Contains("重采第 4 点", File.ReadAllText(vm.RawFilePath!));

        vm.NextStepCommand.Execute(null);
        await vm.SaveProfileCommand.ExecuteAsync(null);
        var profile = Assert.Single(await f.Repository.GetOrthogonalityProfilesAsync());
        Assert.NotNull(profile.Joint);
        Assert.Null(vm.SavedSecondProfile);
        Assert.Equal(48, profile.Joint.ValidCount);
        var corrected = new OrthogonalityCorrector().ApplyToReading(profile, null, Reading(Pair(3)), [0, 1, 2], [3, 4, 5]);
        for (int axis = 0; axis < 3; axis++)
            Assert.Equal(corrected.ChannelValues[axis], corrected.ChannelValues[axis + 3], 5);
        vm.ReferenceInput = "invalid";
        Assert.False(vm.ReferenceInputValid);
        Assert.Null(vm.JointResult);
        Assert.Null(vm.SavedProfile);
        vm.ReferenceInput = "49500";
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.Equal(49500d, vm.JointResult!.ReferenceField);
        Assert.Contains("手填", vm.JointReference);
        vm.JointMode = false;
        Assert.Null(vm.CalculationResult);
        Assert.Null(vm.JointResult);
    });

    [Fact]
    public Task JointCsv_MissingSecondProbeRetainsNumberAndCannotReuseCompressedRows() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        vm.DataSource = CalibrationDataSource.File;
        vm.FittingUnit = "nT";
        Directory.CreateDirectory(f.RawDir);
        var path = Path.Combine(f.RawDir, "pairs.csv");
        var rows = Enumerable.Range(0, 105).Select(i =>
        {
            var v = DistortedSample(i, 105);
            return FormattableString.Invariant($"{(i == 0 ? int.MaxValue : 500 - i)},{v[0]:R},{v[1]:R},{v[2]:R},{v[0]:R},{v[1]:R},")
                + (i == 7 ? "" : v[2].ToString("R", CultureInfo.InvariantCulture));
        });
        File.WriteAllLines(path, rows.Prepend("point,X1,Y1,Z1,X2,Y2,Z2"));
        vm.ImportCsvFile(path);
        Assert.Equal(104, vm.SnapshotSecondGroupSamples().Count);
        vm.JointMode = true;
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.Null(vm.JointResult);
        vm.ImportCsvFile(path);
        Assert.Equal(105, vm.SnapshotSecondGroupSamples().Count);
        Assert.Contains("断档", vm.CollectionStatus);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.True(vm.JointResult?.ValidPassed, vm.CalculationStatus);
        Assert.False(vm.JointResult!.BatchPassed);
        Assert.Equal(493, Assert.Single(vm.JointResult.Points, p => p.IsAbnormal).Number);
        Assert.Contains("断档", vm.JointResult.PointNumberNotice);
        Assert.Equal(int.MaxValue, vm.JointResult.Points[^1].Number);
        Assert.False(vm.RetakePointCommand.CanExecute(null));

        // 删去缺测行后只能确认实际提供的记录通过。断号不可静默改成连续编号。
        File.WriteAllLines(path, rows.Where((_, i) => i != 7).Prepend("point,X1,Y1,Z1,X2,Y2,Z2"));
        vm.ImportCsvFile(path);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.True(vm.JointResult!.BatchPassed);
        Assert.Equal(104, vm.JointResult.TotalCount);
        Assert.Contains("文件内记录通过", vm.JointVerdict);
        Assert.Contains("断档", vm.CalculationStatus);
    });

    [Fact]
    public Task JointView_ShowsOriginalNumbersAndSwitchesBetweenFieldAndDifferenceCurves() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        vm.JointMode = true;
        var points = Enumerable.Range(0, 102).Select(i => DistortedSample(i, 102)).ToList();
        var second = points.Select(p => p.ToArray()).ToList();
        second[7][2] = double.NaN;
        vm.ReplaceSamples(points, second, "nT", 6);
        vm.CurrentStep = 3;
        var view = new OrthogonalityCalibrationView { DataContext = vm };
        var window = new Window { Content = view, Width = 1180, Height = 790, Left = -10000, Top = -10000,
            ShowActivated = false, ShowInTaskbar = false };
        using var errors = new StringWriter();
        using var listener = new TextWriterTraceListener(errors);
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        try
        {
            window.Show();
            await vm.RunCalculationCommand.ExecuteAsync(null);
            await WpfTestHost.PumpAsync();
            Assert.True(view.JointPanel.IsVisible);
            Assert.Equal(102, view.JointPanel.PointTable.Items.Count);
            Assert.Equal(8, Assert.IsType<DualProbePoint>(view.JointPanel.PointTable.SelectedItem).Number);
            Assert.True(view.JointPanel.NextIssue.IsEnabled);
            for (int mode = 0; mode < 4; mode++)
            {
                view.JointPanel.PlotKind.SelectedIndex = mode;
                await WpfTestHost.PumpAsync();
                Assert.NotEmpty(view.JointPanel.BeforeChart.Plot.GetPlottables());
                Assert.NotEmpty(view.JointPanel.AfterChart.Plot.GetPlottables());
            }
            view.JointReferenceInput.SetCurrentValue(System.Windows.Controls.TextBox.TextProperty, "50000");
            await WpfTestHost.PumpAsync();
            Assert.Equal(50000d, vm.ReferenceFieldStrength);
            Assert.False(view.JointPanel.IsVisible);
            Assert.DoesNotContain("System.Windows.Data Error", errors.ToString());
        }
        finally
        {
            window.Close();
            PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
        }
    });

    private static double[] UpperHemisphere(int i, int count)
    {
        double z = 1 - (i + .5) / count, r = Math.Sqrt(1 - z * z), phi = i * Math.PI * (3 - Math.Sqrt(5));
        return [50000 * r * Math.Cos(phi), 50000 * r * Math.Sin(phi), 50000 * z];
    }

    [Fact]
    public Task Manual48_Calculates_AndKeepsItsMinimumAfterSwitchingMode() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        await CollectManualAsync(f, Enumerable.Range(0, 48).Select(i => DistortedSample(i, 48)));
        Assert.Equal("已达 48 点，可以结束采集", f.Bus.ManualOrthoState.StatusMessage);
        Assert.Contains("可以结束采集", vm.CollectionStatus);
        vm.StopCollectingCommand.Execute(null);
        Assert.Contains("43 个有效样本", vm.StepGateText);
        Assert.DoesNotContain("200", vm.ValidationStatusText);
        Assert.DoesNotContain("方位覆盖不足", vm.ValidationStatusText);

        // 采完后切换界面选项：门槛与提示仍按这一批的采集方式。
        vm.SelectedMode = CalibrationCollectionMode.Continuous;
        vm.NextStepCommand.Execute(null);
        Assert.DoesNotContain("200", vm.ValidationStatusText);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.True(vm.CalculationResult?.Success, vm.CalculationStatus);
        Assert.Equal(48, vm.CalculationResult!.Quality.SampleCount);
        Assert.InRange(vm.CalculationResult.Parameters.Offset[0], 119, 121);
        Assert.True(vm.CanGoNext);

        // 换入文件后恢复 100，即使界面又选回手动。
        vm.SelectedMode = CalibrationCollectionMode.Manual48;
        Directory.CreateDirectory(f.RawDir);
        foreach (var count in new[] { 99, 100 })
        {
            var path = Path.Combine(f.RawDir, $"file{count}.csv");
            File.WriteAllLines(path, Enumerable.Range(0, count).Select(i =>
                string.Join(",", DistortedSample(i, count).Select(v => v.ToString("R", CultureInfo.InvariantCulture)))));
            vm.ImportCsvFile(path);
            Assert.Equal(count, vm.CollectedSampleCount);
            Assert.Contains("建议至少 200 个", vm.ValidationStatusText);
            await vm.RunCalculationCommand.ExecuteAsync(null);
            AssertDefaultMinimum(vm, count);
        }
    });

    private static void AssertDefaultMinimum(OrthogonalityCalibrationViewModel vm, int count)
    {
        if (count >= 100) { Assert.True(vm.CalculationResult?.Success, vm.CalculationStatus); return; }
        Assert.Null(vm.CalculationResult);
        Assert.Contains("当前 99 个", vm.CalculationStatus);
        Assert.Contains("需要 100 个", vm.CalculationStatus);
        Assert.Contains("还差 1 个", vm.CalculationStatus);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(100)]
    public Task ContinuousAndSession_KeepOneHundredMinimum(int count) => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        await f.PrepareLiveAsync(3);
        vm.StartCollectingCommand.Execute(null);
        for (int i = 0; i < count; i++) f.Bus.PublishReading(Reading(DistortedSample(i, count)));
        await WaitForAsync(() => vm.CollectedSampleCount == count);
        vm.StopCollectingCommand.Execute(null);
        Assert.Contains("建议至少 200 个", vm.ValidationStatusText);
        vm.SelectedMode = CalibrationCollectionMode.Manual48; // 连续采完再选手动，不能放宽门槛
        await vm.RunCalculationCommand.ExecuteAsync(null);
        AssertDefaultMinimum(vm, count);

        // 经真实 SQLite 保存并加载的会话。
        var id = await f.Storage.StartSessionAsync("已保存会话", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 3, ChannelNamesOverride = ["X", "Y", "Z"], ChannelUnitsOverride = ["nT", "nT", "nT"],
        }, new ConnectionConfig());
        await f.Storage.SaveReadingsAsync(Enumerable.Range(0, count).Select(i => new MagnetometerReading
        {
            SessionId = id, Timestamp = DateTime.UtcNow.AddMilliseconds(i), ChannelValues = DistortedSample(i, count),
        }).ToArray());
        await f.Storage.EndSessionAsync(id);
        var session = Assert.Single((await f.Storage.GetSessionsAsync()).Where(s => s.Id == id));
        await vm.LoadSessionDataAsync(session);
        Assert.Equal(count, vm.CollectedSampleCount);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        AssertDefaultMinimum(vm, count);
    });

    [Fact]
    public Task DualManual_OnlySecondGroupShort_NamesTheGroup() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        // 45 点：第一组全部有效；第二组有 3 个异常点，剔除后只剩 42 个。
        await CollectManualAsync(f, Enumerable.Range(0, 45).Select(i =>
        {
            var second = DistortedSample(i, 45, i % 15 == 7 ? 62000 : 50000);
            return DistortedSample(i, 45).Concat(second).ToArray();
        }));
        vm.StopCollectingCommand.Execute(null);
        Assert.Contains("第二组有效样本不足", vm.CollectionStatus);
        Assert.DoesNotContain("第一组", vm.CollectionStatus);

        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.True(vm.CalculationResult?.Success, vm.CalculationStatus);
        Assert.Null(vm.SecondCalculationResult);
        Assert.Contains("第二组计算失败", vm.CalculationStatus);
        Assert.Contains("当前 42 个", vm.CalculationStatus);
        Assert.Contains("需要 43 个", vm.CalculationStatus);
        Assert.Contains("已剔除 3 个", vm.CalculationStatus);
        Assert.DoesNotContain("第一组计算失败", vm.CalculationStatus);

        // 第二组没有样本（例如导入的文件缺列）时也说明差多少。
        vm.ReplaceSamples(Enumerable.Range(0, 100).Select(i => DistortedSample(i, 100)).ToList(), [], "nT", 6);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.Contains("第二组计算失败", vm.CalculationStatus);
        Assert.Contains("还差 100 个", vm.CalculationStatus);
        // 仅第一组不足。
        vm.ReplaceSamples(Enumerable.Range(0, 99).Select(i => DistortedSample(i, 99)).ToList(),
            Enumerable.Range(0, 100).Select(i => DistortedSample(i, 100)).ToList(), "nT", 6);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.Contains("第一组计算失败", vm.CalculationStatus);
        Assert.DoesNotContain("第二组计算失败", vm.CalculationStatus);
    });

    [Fact]
    public Task DualManual_OnlySecondGroupConcentrated_WarnsButStillCalculates() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        await CollectManualAsync(f, Enumerable.Range(0, 48).Select(i =>
            DistortedSample(i, 48).Concat(UpperHemisphere(i, 48)).ToArray()));
        vm.StopCollectingCommand.Execute(null);
        Assert.True(vm.HasValidationWarnings);
        Assert.StartsWith("第二组方位覆盖不足", vm.ValidationStatusText);
        Assert.DoesNotContain("第一组", vm.ValidationStatusText);

        vm.NextStepCommand.Execute(null);
        Assert.Equal(3, vm.CurrentStep);
        Assert.StartsWith("第二组方位覆盖不足", vm.ValidationStatusText);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.True(vm.CalculationResult?.Success, vm.CalculationStatus);
        Assert.True(vm.SecondCalculationResult?.Success, vm.CalculationStatus);
        Assert.Equal("计算完成", vm.CalculationStatus);
    });

    [Fact]
    public Task Manual48_WithNonFinitePoint_DoesNotSayCollectionCanEnd() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        // 剔除规则遇到非有限值会整批失效：48 点都已记录也不能提示可以结束。
        // 采满后重录第 48 点，验证结束提示。
        await CollectManualAsync(f, Enumerable.Range(0, 48).Select(i => DistortedSample(i, 48)));
        vm.Guide.SelectPointCommand.Execute(vm.Guide.Slots[47]);
        for (int i = 0; i < 10; i++) f.Bus.PublishReading(Reading([double.NaN, 1, 1]));
        vm.RecordCurrentPointCommand.Execute(null);
        Assert.Equal(48, vm.CollectedSampleCount);
        Assert.DoesNotContain("可以结束采集", f.Bus.ManualOrthoState.StatusMessage);
        Assert.DoesNotContain("可以结束采集", vm.CollectionStatus);
        Assert.Contains("数据无效", vm.CollectionStatus);
    });

    [Fact]
    public Task RawFile_ExistingNameIsNotOverwritten_AndWriteFailureIsShownWithoutStoppingCollection() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        await f.PrepareLiveAsync(3);

        // 同一秒内已有同名文件（例如刚停止又开始）：另起新名，不覆盖已有的原始数据。
        Directory.CreateDirectory(f.RawDir);
        var now = DateTime.Now;
        var existing = Enumerable.Range(0, 3)
            .Select(s => Path.Combine(f.RawDir, $"{vm.ProfileName}_{now.AddSeconds(s):yyyyMMdd_HHmmss}_raw.csv")).ToArray();
        foreach (var path in existing) File.WriteAllText(path, "keep");
        vm.StartCollectingCommand.Execute(null);
        var second = Assert.IsType<string>(vm.RawFilePath);
        Assert.EndsWith("_raw_2.csv", second);
        Assert.True(File.Exists(second));
        Assert.All(existing, path => Assert.Equal("keep", File.ReadAllText(path)));

        // 写入中途失败（此处让写入器失效）：停止写这个文件并说明原因，拟合样本照常累积。
        for (int i = 0; i < 2; i++) f.Bus.PublishReading(Reading([1, 2, 3 + i]));
        await WaitForAsync(() => vm.CollectedSampleCount == 2);
        Assert.IsType<StreamWriter>(vm.RawRecorder.CurrentWriter).Dispose();
        for (int i = 0; i < 3; i++) f.Bus.PublishReading(Reading([1, 2, 5 + i]));
        await WaitForAsync(() => vm.CollectedSampleCount == 5);
        Assert.True(vm.RawFileFailed);
        Assert.Contains("写入失败", vm.RawFileStatus);
        Assert.Contains("此前已写入 2 行", vm.RawFileStatus);
        vm.StopCollectingCommand.Execute(null);
        Assert.True(vm.RawFileFailed);
        Assert.Equal(5, vm.CollectedSampleCount);
        Assert.Equal(2, File.ReadAllLines(second).Count(l => l.Length > 0 && char.IsDigit(l[0])));
    });

    [Fact]
    public Task RawFile_CreateFailureIsShown_AndCollectionStillRuns() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        await f.PrepareLiveAsync(3);
        // 目录位置被同名文件占用，无法创建目录。
        Directory.CreateDirectory(f.RawDir);
        var blocked = Path.Combine(f.RawDir, "blocked");
        File.WriteAllText(blocked, "");
        vm.RawDataDirectory = blocked;

        vm.StartCollectingCommand.Execute(null);
        Assert.True(vm.IsCollecting, vm.CollectionStatus);
        Assert.True(vm.RawFileFailed);
        Assert.Contains("无法创建文件", vm.RawFileStatus);
        Assert.Equal(blocked, vm.RawFileDirectory);
        for (int i = 0; i < 3; i++) f.Bus.PublishReading(Reading([1, 2, 3 + i]));
        await WaitForAsync(() => vm.CollectedSampleCount == 3);
        vm.StopCollectingCommand.Execute(null);
        Assert.True(vm.RawFileFailed);
        Assert.Contains("本次采集的点不会写入文件", vm.RawFileStatus);
        Assert.DoesNotContain("。。", vm.RawFileStatus);
    });

    /// <summary>
    /// 接收端在自己的锁内回调 ReadingReceived，界面线程刷新接收计数时也要拿这把锁。
    /// 校正采集若在回调里同步等待界面线程，两边会互相等待。
    /// </summary>
    [Fact]
    public Task ContinuousCollection_NeverBlocksReceiveThreadOnUi() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        await f.PrepareLiveAsync(3);
        vm.StartCollectingCommand.Execute(null);
        Assert.True(vm.IsCollecting, vm.CollectionStatus);
        var receiveGate = new object();
        const int count = 400;
        var producer = Task.Run(() =>
        {
            for (int i = 0; i < count; i++)
                lock (receiveGate) f.Bus.PublishReading(Reading(DistortedSample(i, count)));
        });
        while (!producer.IsCompleted)
        {
            lock (receiveGate) { }
            await WpfTestHost.PumpAsync();
        }
        await producer.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => vm.CollectedSampleCount == count);
        vm.StopCollectingCommand.Execute(null);
    });

    [Fact]
    public Task CsvImport_MapsHeaderAliasesTimestampsAndDelimiters_AndReportsSkippedLines() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync(new FakeDialogService { ConfirmAnswer = true });
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        vm.DataSource = CalibrationDataSource.File;
        Directory.CreateDirectory(f.RawDir);
        string Write(string name, params string[] lines)
        {
            var path = Path.Combine(f.RawDir, name);
            File.WriteAllLines(path, lines);
            return path;
        }

        // 不猜测单位：没有明确选择单位时不读取文件。
        var aliases = Write("aliases.csv", "time,BZ,bx,by", "t0,3,1,2", "t1,6,4,5", "t2,oops,7,8", "", "t3,9,7,8");
        vm.ImportCsvFile(aliases);
        Assert.Contains("请先明确选择", vm.CollectionStatus);
        Assert.Equal(0, vm.CollectedSampleCount);

        // 表头按列名（不分大小写的别名）而不是列位置取 X、Y、Z；解析失败的行计入跳过，空行不计。
        vm.FittingUnit = "uT";
        vm.ImportCsvFile(aliases);
        Assert.Equal("已从文件导入 3 个样本（跳过 1 行）。第 4 行 Z（第 2 列）不是有效数值。", vm.CollectionStatus);
        Assert.Equal("uT", vm.CollectedUnit);
        AssertSamples(vm.CollectedData, [1, 2, 3], [4, 5, 6], [7, 8, 9]);

        // 双三轴、分号分隔。两组各自拟合：第二组缺列的行只计入第一组。
        vm.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        vm.ImportCsvFile(Write("dual.csv", "X1;Y1;Z1;X2;Y2;Z2", "1;2;3;4;5;6", "7;8;9;;;", "10;11;12;13;14;15"));
        Assert.Equal("已从文件导入 3 个样本。第二组只有 2 个样本：第 3 行缺少 X2（第 4 列），缺少 Y2（第 5 列），缺少 Z2（第 6 列）。", vm.CollectionStatus);
        AssertSamples(vm.CollectedData, [1, 2, 3], [7, 8, 9], [10, 11, 12]);
        AssertSamples(vm.SnapshotSecondGroupSamples(), [4, 5, 6], [13, 14, 15]);

        // 无表头、制表符分隔、第一列是时间戳：跳过时间戳列，数值按不变区域性解析（含指数）。
        vm.SelectedSensorType = SensorType.TriaxialFluxgate;
        vm.ImportCsvFile(Write("timestamps.txt", "2026-01-01 00:00:00.000\t1.5\t-2.5\t3e2", "2026-01-01 00:00:00.100\t4\t5\t6"));
        Assert.Equal("已从文件导入 2 个样本", vm.CollectionStatus);
        AssertSamples(vm.CollectedData, [1.5, -2.5, 300], [4, 5, 6]);

        // 没有一行有效：报告失败，保留之前导入的样本。
        vm.ImportCsvFile(Write("invalid.csv", "x,y,z", "1,2", "1,two,3"));
        Assert.StartsWith("导入失败：文件中未找到有效的三轴数据", vm.CollectionStatus);
        AssertSamples(vm.CollectedData, [1.5, -2.5, 300], [4, 5, 6]);
        Assert.Equal(2, vm.CollectedSampleCount);
    });

    [Fact]
    public Task FileSessionAndHelpCommandsGoThroughTheDialogService() => WpfTestHost.RunAsync(async () =>
    {
        var dialogs = new FakeDialogService();
        using var f = await Fixture.CreateAsync(dialogs);
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        vm.DataSource = CalibrationDataSource.File;

        // 没有明确选择单位时不打开文件对话框。
        vm.ImportFromFileCommand.Execute(null);
        Assert.Empty(dialogs.OpenFileRequests);
        Assert.Contains("请先明确选择", vm.CollectionStatus);

        // 取消文件对话框：什么都不导入。
        vm.FittingUnit = "nT";
        vm.ImportFromFileCommand.Execute(null);
        Assert.Equal("导入三轴校正数据", Assert.Single(dialogs.OpenFileRequests).Title);
        Assert.Equal(0, vm.CollectedSampleCount);

        Directory.CreateDirectory(f.RawDir);
        var path = Path.Combine(f.RawDir, "picked.csv");
        File.WriteAllLines(path, ["x,y,z", "1,2,3", "4,5,6", "7,8,9"]);
        dialogs.OpenFilePath = path;
        vm.ImportFromFileCommand.Execute(null);
        Assert.Equal("已从文件导入 3 个样本", vm.CollectionStatus);
        Assert.Equal(3, vm.CollectedSampleCount);

        vm.ShowCsvFormatHelpCommand.Execute(null);
        Assert.Equal(HelpTopic.CalibrationCsvFormat, Assert.Single(dialogs.HelpTopics));

        // 取消选择会话：来源和样本不变。
        await vm.LoadFromSessionCommand.ExecuteAsync(null);
        Assert.Same(f.Storage, Assert.Single(dialogs.SessionRequests));
        Assert.Equal(CalibrationDataSource.File, vm.DataSource);
        Assert.Equal(3, vm.CollectedSampleCount);

        // 选中的会话交给会话导入：通道元数据不完整时不加载，来源和样本都不变，只说明原因。
        dialogs.Session = new SessionInfo { Name = "缺通道名", ChannelCount = 3 };
        await vm.LoadFromSessionCommand.ExecuteAsync(null);
        Assert.Equal(CalibrationDataSource.File, vm.DataSource);
        Assert.Contains("通道数不一致", vm.CollectionStatus);
        Assert.Equal(3, vm.CollectedSampleCount);
    });

    private static string WriteCsv(Fixture f, string name, params string[] lines)
    {
        Directory.CreateDirectory(f.RawDir);
        var path = Path.Combine(f.RawDir, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    [Fact]
    public Task CsvImport_ChecksHeaderUnitAgainstTheSelectedUnit() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        vm.DataSource = CalibrationDataSource.File;
        var path = WriteCsv(f, "export.csv", "Timestamp,X [nT],Y [nT],Z [nT]", "2026-01-01 08:00:00.000,1,2,3", "2026-01-01 08:00:01.000,4,5,6");

        vm.FittingUnit = "uT";
        vm.ImportCsvFile(path);
        Assert.StartsWith("导入失败", vm.CollectionStatus);
        Assert.Contains("nT", vm.CollectionStatus);
        Assert.Contains("uT", vm.CollectionStatus);
        Assert.Equal(0, vm.CollectedSampleCount);

        vm.FittingUnit = "nT";
        vm.ImportCsvFile(path);
        AssertSamples(vm.CollectedData, [1, 2, 3], [4, 5, 6]);
        Assert.Equal("nT", vm.CollectedUnit);

        // 表头写明的不是磁场单位，或三轴单位不同：不能按所选单位套用。
        foreach (var header in new[] { "X [V],Y [V],Z [V]", "X [nT],Y [uT],Z [nT]" })
        {
            vm.ImportCsvFile(WriteCsv(f, "units.csv", header, "7,8,9"));
            Assert.StartsWith("导入失败", vm.CollectionStatus);
            AssertSamples(vm.CollectedData, [1, 2, 3], [4, 5, 6]);
        }
    });

    [Fact]
    public Task CsvImport_NamesTheSkippedRowAndColumn() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync(new FakeDialogService { ConfirmAnswer = true });
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        vm.DataSource = CalibrationDataSource.File;
        vm.FittingUnit = "nT";
        vm.ImportCsvFile(WriteCsv(f, "missing.csv", "X,Y,Z,Temp", "1,,3,25", "1,2,3,25"));
        AssertSamples(vm.CollectedData, [1, 2, 3]);
        Assert.Contains("第 2 行缺少 Y（第 2 列）", vm.CollectionStatus);
    });

    /// <summary>跳过的行超过一成时，替换样本之前先确认；取消则原样本不变。</summary>
    [Fact]
    public Task CsvImport_AsksBeforeReplacingSamplesWhenManyRowsAreSkipped() => WpfTestHost.RunAsync(async () =>
    {
        var dialogs = new FakeDialogService();
        using var f = await Fixture.CreateAsync(dialogs);
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        vm.DataSource = CalibrationDataSource.File;
        vm.FittingUnit = "nT";
        string[] Rows(int full, int shorter) => ["X;Y;Z;Note", .. Enumerable.Repeat("1;2;3;ok", full), .. Enumerable.Repeat("1;2;3", shorter)];

        // 正好一成：不打扰，照常在状态里说明。
        vm.ImportCsvFile(WriteCsv(f, "few.csv", Rows(90, 10)));
        Assert.Empty(dialogs.Confirmations);
        Assert.Equal(90, vm.CollectedSampleCount);

        var many = WriteCsv(f, "many.csv", Rows(300, 2700));
        vm.ImportCsvFile(many);
        var message = Assert.Single(dialogs.Confirmations).Message;
        foreach (var part in new[] { "2700", "3000", "90%", "第 302 行", "只有 3 列" }) Assert.Contains(part, message);
        Assert.Equal(90, vm.CollectedSampleCount);
        Assert.Contains("取消", vm.CollectionStatus);

        dialogs.ConfirmAnswer = true;
        vm.ImportCsvFile(many);
        Assert.Equal(300, vm.CollectedSampleCount);
        Assert.Contains("跳过 2700 行", vm.CollectionStatus);
    });

    [Fact]
    public Task CsvImport_ExplainsWhyTheCollectionSidecarCannotBeImported() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        // 软件自己写出的手动采集记录：含重录和撤销。
        await CollectManualAsync(f, Enumerable.Range(0, 3).Select(i => DistortedSample(i, 48)));
        vm.UndoLastPointCommand.Execute(null);
        vm.StopCollectingCommand.Execute(null);
        var before = vm.CollectedData.ToArray();
        var path = Assert.IsType<string>(vm.RawFilePath);

        foreach (var file in new[] { path, WriteCsv(f, "stripped.csv", File.ReadAllLines(path).Where(l => !l.StartsWith('#')).ToArray()) })
        {
            vm.ImportCsvFile(file);
            Assert.StartsWith("导入失败", vm.CollectionStatus);
            Assert.Contains("校正采集的原始记录", vm.CollectionStatus);
            Assert.Contains("撤销", vm.CollectionStatus);
            Assert.Contains("已保存会话", vm.CollectionStatus);
            Assert.Equal(before, vm.CollectedData);
        }
    });

    // ---- 参考场强（Issue #36-25）----

    [Fact]
    public Task ReferenceField_FirstUnitSameUnitAndChangedUnit() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        // 第一次确定单位（选择文件单位）：旧数值不套用，并说明原来填的是什么。
        vm.ReferenceFieldStrength = 50000;
        vm.FittingUnit = "nT";
        Assert.Null(vm.ReferenceFieldStrength);
        Assert.Contains("参考场强", vm.CollectionStatus);
        Assert.Contains("50000", vm.CollectionStatus);

        // 重新填写后，同单位换批保留，不再提示。
        vm.ReferenceFieldStrength = 48000;
        vm.DataSource = CalibrationDataSource.File;
        var path = WriteCsv(f, "same.csv", "x,y,z", "1,2,3", "4,5,6", "7,8,9");
        vm.ImportCsvFile(path);
        vm.ImportCsvFile(path);
        Assert.Equal(48000, vm.ReferenceFieldStrength);
        Assert.Equal("已从文件导入 3 个样本", vm.CollectionStatus);

        // 改变单位：清空并说明。
        vm.FittingUnit = "uT";
        Assert.Equal(48000, vm.ReferenceFieldStrength);   // 样本仍是 nT，参考场强仍属于它
        vm.ImportCsvFile(path);
        Assert.Null(vm.ReferenceFieldStrength);
        Assert.Contains("48000 nT", vm.CollectionStatus);
        Assert.Contains("48000 nT", vm.ReferenceFieldNotice);

        // 重新填写后提示消失；计算使用新填写的数值。
        vm.ReferenceFieldStrength = 48;
        Assert.Null(vm.ReferenceFieldNotice);
    });

    [Fact]
    public Task ReferenceField_FirstUnitFromLiveCollectionIsReported() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        vm.ReferenceFieldStrength = 50000;
        vm.CurrentStep = 2;
        await f.PrepareLiveAsync(3);
        vm.StartCollectingCommand.Execute(null);
        Assert.True(vm.IsCollecting, vm.CollectionStatus);
        Assert.Null(vm.ReferenceFieldStrength);
        Assert.Contains("参考场强", vm.CollectionStatus);
        vm.StopCollectingCommand.Execute(null);
    });

    // ---- 断开重连（Issue #35-09）----

    [Fact]
    public Task ManualCollection_SurvivesReconnectAndUsesOnlyNewReadings() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.Ortho;
        await CollectManualAsync(f, [[50, 50, 50]]);
        for (int i = 0; i < 10; i++) f.Bus.PublishReading(Reading([100, 100, 100]));
        Assert.True(vm.ManualState.HasEnoughBuffer);

        f.Bus.PublishConnectionChanged(null);
        f.Bus.PublishAcquisitionStopped();
        Assert.False(vm.ManualState.HasEnoughBuffer);
        Assert.Contains("已断开", vm.CollectionStatus);
        vm.RecordCurrentPointCommand.Execute(null);
        AssertSamples(vm.CollectedData, [50, 50, 50]);
        Assert.True(vm.IsCollecting);

        await f.PrepareLiveAsync(3);
        f.Bus.PublishReading(Reading([200, 200, 200]));
        vm.RecordCurrentPointCommand.Execute(null);
        Assert.Equal(1, vm.CollectedSampleCount);
        for (int i = 0; i < 9; i++) f.Bus.PublishReading(Reading([200, 200, 200]));
        vm.RecordCurrentPointCommand.Execute(null);
        AssertSamples(vm.CollectedData, [50, 50, 50], [200, 200, 200]);
        vm.StopCollectingCommand.Execute(null);
    });

    [Fact]
    public Task ManualCollection_NonFinitePointsDoNotBreakTheCoverageUpdate() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        // 第 6 点触发一次覆盖度估算；其中一点无效时不能抛异常，也不能显示“数据质量良好”。
        await CollectManualAsync(f, Enumerable.Range(0, 6).Select(i => i == 2 ? [double.NaN, 1, 1] : DistortedSample(i, 6)));
        Assert.Equal(6, f.Ortho.CollectedSampleCount);
        Assert.InRange(f.Ortho.SphericityCoverage, 1, 100);
        Assert.Contains("1 个样本含 NaN 或无穷大", f.Ortho.ValidationStatusText);
        f.Ortho.StopCollectingCommand.Execute(null);
    });

    /// <summary>混合表头末尾有空列，时间的毫秒逗号没有加引号：整份拒绝，原样本不变。</summary>
    [Theory]
    [InlineData(';')]
    [InlineData('\t')]
    public Task CsvImport_KeepsTheSamplesWhenAMixedHeaderIsShiftedByOneColumn(char separator) => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync(new FakeDialogService { ConfirmAnswer = true });
        var vm = f.Ortho;
        vm.CurrentStep = 2;
        vm.DataSource = CalibrationDataSource.File;
        vm.FittingUnit = "nT";
        var header = $"Date{separator}Time,X [nT],Y [nT],Z [nT],";
        vm.ImportCsvFile(WriteCsv(f, "good.csv", header, $"2026-12-27{separator}12:00:00.123,4,5,6,", $"2026-12-27{separator}12:00:00.124,7,8,9,"));
        AssertSamples(vm.CollectedData, [4, 5, 6], [7, 8, 9]);

        vm.ImportCsvFile(WriteCsv(f, "shifted.csv", [header, .. Enumerable.Range(123, 100).Select(ms => $"2026-12-27{separator}12:00:00,{ms},1,2,3")]));
        Assert.StartsWith("导入失败", vm.CollectionStatus);
        AssertSamples(vm.CollectedData, [4, 5, 6], [7, 8, 9]);
    });
}
