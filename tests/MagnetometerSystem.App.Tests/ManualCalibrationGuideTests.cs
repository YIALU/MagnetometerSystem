using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MagnetometerSystem.App.Controls;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Services;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.App.Tests;

/// <summary>手动 48 点的实时指导：格子、样本与点号对应，提示经总线读数产生，设定存入真实 SQLite。</summary>
public class ManualCalibrationGuideTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"guide_{Guid.NewGuid():N}.db");
        private readonly string _rawDir = Path.Combine(Path.GetTempPath(), $"guide_raw_{Guid.NewGuid():N}");
        private readonly List<OrthogonalityCalibrationViewModel> _models = [];
        private DatabaseInitializer _database = null!;
        private SqliteStorageService _storage = null!;
        private TimeSpan _now = TimeSpan.FromMinutes(1);
        public DataBus Bus { get; } = new();

        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            f._database = new DatabaseInitializer(f._path);
            await f._database.InitializeAsync();
            f._storage = new SqliteStorageService(f._database, f.Bus);
            return f;
        }

        public OrthogonalityCalibrationViewModel CreateVm(bool dual = false)
        {
            var vm = new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(), new SqliteCalibrationRepository(_database),
                Bus, _storage, preferences: new UserPreferencesService(_database))
            {
                RawDataDirectory = _rawDir,
                SelectedSensorType = dual ? SensorType.DualTriaxialFluxgate : SensorType.TriaxialFluxgate,
                CurrentStep = 2,
                SelectedMode = CalibrationCollectionMode.Manual48,
            };
            vm.Collector.Clock = () => _now;
            _models.Add(vm);
            return vm;
        }

        public async Task StartAsync(OrthogonalityCalibrationViewModel vm)
        {
            int channels = vm.IsDualSensor ? 6 : 3;
            await Bus.PublishAcquisitionStartingAsync(new SensorConfig
            {
                Type = SensorType.Generic, SampleRate = 10, ChannelCountOverride = channels,
                ChannelNamesOverride = (vm.IsDualSensor ? new[] { "X1", "Y1", "Z1", "X2", "Y2", "Z2" } : ["X", "Y", "Z"]),
                ChannelUnitsOverride = Enumerable.Repeat("nT", channels).ToArray(),
            });
            Bus.PublishConnectionChanged(new TcpDeviceConnection(new ConnectionConfig { IpAddress = "127.0.0.1", Port = 9, AutoReconnect = false }));
            vm.StartCollectingCommand.Execute(null);
            Assert.True(vm.IsCollecting, vm.CollectionStatus);
        }

        /// <summary>探头静止在某个姿态，送 <paramref name="count"/> 条读数；第二组为第一组的 2 倍，便于核对对应关系。</summary>
        public void Hold(OrthogonalityCalibrationViewModel vm, double[] reading, int count = 10)
        {
            for (int i = 0; i < count; i++)
                Bus.PublishReading(new MagnetometerReading
                {
                    Timestamp = DateTime.Now,
                    ChannelValues = vm.IsDualSensor ? [.. reading, .. reading.Select(v => 2 * v)] : reading,
                });
            Advance(vm, 0);
            Advance(vm, 1);
        }

        public void Advance(OrthogonalityCalibrationViewModel vm, double seconds)
        {
            _now += TimeSpan.FromSeconds(seconds);
            vm.Guide.Refresh();
        }

        public void Dispose()
        {
            Bus.PublishConnectionChanged(null);
            foreach (var vm in _models) vm.Cleanup();
            _storage.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
            if (Directory.Exists(_rawDir)) Directory.Delete(_rawDir, recursive: true);
        }
    }

    /// <summary>头 = +Z、侧 = +X、右手系的探头在某个面、某个方向的读数（磁倾角 45°，带零偏与比例误差）。</summary>
    private static double[] Pose(int face, double heading)
    {
        var (head, side) = ManualPoses.At(face, heading);
        var field = new Vector3(21000, 28000, -35000);
        return [1.005 * Vector3.Dot(field, side) + 120, .996 * Vector3.Dot(field, Vector3.Cross(head, side)) - 90, Vector3.Dot(field, head) + 60];
    }

    private static double[] Pose(int point) => Pose(ManualPoses.FaceOf(point), ManualPoses.HeadingOf(point));

    private static void SetAxes(OrthogonalityCalibrationViewModel vm)
    {
        vm.Guide.HeadAxis = ProbeAxis.PlusZ;
        vm.Guide.SideAxis = ProbeAxis.PlusX;
    }

    private static int[] Recorded(OrthogonalityCalibrationViewModel vm) =>
        vm.Guide.Slots.Where(s => s.IsRecorded).Select(s => s.Point).ToArray();

    private static int? Current(OrthogonalityCalibrationViewModel vm) => vm.Guide.Slots.SingleOrDefault(s => s.IsCurrent)?.Point;

    private static void AssertValues(double[] expected, double[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i], 6);
    }

    [Fact]
    public Task Grid_IsSixRowsByEight_AndStaysAlignedWithBothGroups() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.CreateVm(dual: true);
        Assert.Equal(6, vm.Guide.Rows.Count);
        Assert.All(vm.Guide.Rows, r => Assert.Equal(8, r.Slots.Count));
        Assert.Equal(Enumerable.Range(1, 48), vm.Guide.Slots.Select(s => s.Number));
        Assert.Equal(ManualPoses.Faces.Select(x => x.Name), vm.Guide.Rows.Select(r => r.Face.Name));
        await f.StartAsync(vm);

        var expected = new Dictionary<int, double[]>();
        void Record(int point, double[] reading, bool fromLinkBar = false)
        {
            Assert.Equal(point, Current(vm));
            f.Hold(vm, reading);
            if (fromLinkBar) f.Bus.RaiseManualOrthoRecord(); else vm.RecordCurrentPointCommand.Execute(null);
            expected[point] = reading;
            Check();
        }
        void Check()
        {
            Assert.Equal(expected.Keys.Order(), Recorded(vm));
            var records = vm.ManualPointRecords();
            var second = vm.SnapshotSecondGroupSamples();
            Assert.Equal(expected.Count, records.Count);
            Assert.Equal(expected.Count, second.Count);
            Assert.Equal(expected.Count, vm.CollectedData.Count);
            Assert.Equal(expected.Count, vm.CollectedSampleCount);
            for (int i = 0; i < records.Count; i++)
            {
                AssertValues(expected[records[i].Point], records[i].Sample);
                AssertValues(records[i].Sample, vm.CollectedData[i]);
                AssertValues(records[i].Sample.Select(v => 2 * v).ToArray(), second[i]);
            }
        }

        Record(0, Pose(0));
        vm.Guide.SkipPointCommand.Execute(null);         // 跳过第 2 点：仍算未记录
        Record(2, Pose(2), fromLinkBar: true);
        vm.Guide.SelectPointCommand.Execute(vm.Guide.Slots[20]);   // 换顺序
        Record(20, Pose(20));
        vm.Guide.SelectPointCommand.Execute(vm.Guide.Slots[0]);    // 重录
        var before = expected[0];
        Record(0, Pose(0, 5), fromLinkBar: true);
        Assert.Contains("已重录第 1 点", vm.CollectionStatus);
        Assert.Equal(1, Current(vm));                    // 接着做最前面的未记录点

        vm.UndoLastPointCommand.Execute(null);           // 撤销重录：恢复原样本，并回到该点
        expected[0] = before;
        Check();
        Assert.Equal(0, Current(vm));
        vm.UndoLastPointCommand.Execute(null);
        expected.Remove(20);
        Check();
        Assert.Equal(20, Current(vm));
        vm.ClearManualPointsCommand.Execute(null);
        expected.Clear();
        Check();
        Assert.Equal(0, Current(vm));
    });

    [Fact]
    public Task AfterFortyEight_NothingIsAppended_AndReRecordingNeedsASelection() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.CreateVm();
        SetAxes(vm);
        await f.StartAsync(vm);
        for (int point = 0; point < 48; point++)
        {
            f.Hold(vm, Pose(point));
            Assert.Equal(ManualGuideStage.Ready, vm.Guide.Stage);
            vm.RecordCurrentPointCommand.Execute(null);
        }
        Assert.Equal("已达 48 点，可以结束采集", f.Bus.ManualOrthoState.StatusMessage);
        Assert.Null(Current(vm));
        Assert.Equal("6 个面都已采满", vm.Guide.MissingText);

        // 之后的读数不改变状态，两个入口都不再追加。
        f.Hold(vm, Pose(3));
        Assert.Equal("已达 48 点，可以结束采集", f.Bus.ManualOrthoState.StatusMessage);
        Assert.False(vm.ManualState.HasEnoughBuffer);
        vm.RecordCurrentPointCommand.Execute(null);
        f.Bus.RaiseManualOrthoRecord();
        Assert.Equal(48, vm.CollectedSampleCount);
        Assert.Contains("先在格子里选", vm.CollectionStatus);

        vm.Guide.SelectPointCommand.Execute(vm.Guide.Slots[3]);
        f.Hold(vm, Pose(0, 138));
        vm.RecordCurrentPointCommand.Execute(null);
        Assert.Equal(48, vm.CollectedSampleCount);
        AssertValues(Pose(0, 138), vm.ManualPointRecords().Single(r => r.Point == 3).Sample);
        Assert.Null(Current(vm));

        vm.StopCollectingCommand.Execute(null);
        Assert.DoesNotContain("整面没转", vm.CollectionStatus);
        await vm.RunCalculationCommand.ExecuteAsync(null);
        Assert.True(vm.CalculationResult?.Success, vm.CalculationStatus);
    });

    [Fact]
    public Task Guidance_FollowsReadings_AndPageAndLinkBarAgree() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.CreateVm(dual: true);
        await f.StartAsync(vm);
        void Expect(ManualGuideStage stage, string text)
        {
            Assert.Equal((stage, true), (vm.Guide.Stage, vm.Guide.GuidanceText.Contains(text)));
            Assert.StartsWith(vm.Guide.GuidanceText, f.Bus.ManualOrthoState.StatusMessage);
        }

        // 未设定轴：只显示示意图，仍可手动记录。
        f.Hold(vm, Pose(0));
        Expect(ManualGuideStage.DrawingOnly, "未设定");
        Assert.True(vm.ManualState.HasEnoughBuffer);
        SetAxes(vm);
        f.Advance(vm, 1);
        Expect(ManualGuideStage.Ready, "可以记录");
        vm.RecordCurrentPointCommand.Execute(null);
        Assert.Equal(1, vm.CollectedSampleCount);
        Expect(ManualGuideStage.Waiting, "等待新读数");

        f.Hold(vm, Pose(0, 0));                                   // 原地不动
        Expect(ManualGuideStage.Turn, "再顺时针转约 45°");
        Assert.True(vm.ManualState.HasEnoughBuffer);              // 只作提示，不阻止记录
        f.Hold(vm, Pose(0, 80));
        Expect(ManualGuideStage.Turn, "再逆时针转约 35°");
        vm.Guide.SkipPointCommand.Execute(null);
        f.Hold(vm, Pose(0, 90), count: 9);
        Expect(ManualGuideStage.HoldStill, "9/10");
        f.Hold(vm, Pose(0, 90), count: 1);
        Expect(ManualGuideStage.Ready, "可以记录");
        f.Advance(vm, 6);
        Expect(ManualGuideStage.DrawingOnly, "读数中断");
        f.Hold(vm, [double.NaN, 1, 1], count: 1);
        Expect(ManualGuideStage.DrawingOnly, "无效");

        // 换面：文字说明怎么翻，仍停在原姿态时不提示可以记录。
        f.Hold(vm, Pose(0, 90));
        f.Bus.RaiseManualOrthoRecord();
        vm.Guide.SelectPointCommand.Execute(vm.Guide.Slots[8]);
        Assert.Equal("换面：上下翻过来", vm.Guide.FaceChangeText);
        Assert.Contains("第 9 点", vm.Guide.PoseTitle);
        f.Hold(vm, Pose(0, 90));
        Expect(ManualGuideStage.ChangeFace, "头朝下");
        f.Hold(vm, Pose(1, 210));
        Expect(ManualGuideStage.Ready, "可以记录");
    });

    [Fact]
    public Task StoppingWithAFaceUntouched_NamesTheFace() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.CreateVm();
        await f.StartAsync(vm);
        foreach (int point in Enumerable.Range(0, 48).Where(p => p / 8 != 3 && p != 47))
        {
            vm.Guide.SelectPointCommand.Execute(vm.Guide.Slots[point]);
            f.Hold(vm, Pose(point));
            vm.RecordCurrentPointCommand.Execute(null);
        }
        Assert.Equal("未完成：侧标朝右（第 25–32 点）差 8 点；侧标朝左（第 41–48 点）差 1 点", vm.Guide.MissingText);
        vm.StopCollectingCommand.Execute(null);
        Assert.Contains("整面没转：侧标朝右（第 25–32 点）", vm.CollectionStatus);
        Assert.Contains("还差 4 个", vm.CollectionStatus);         // 与点数门槛的说明并存
        Assert.DoesNotContain("可以结束", vm.CollectionStatus);
        Assert.Contains("侧标朝右", vm.Guide.MissingText);
        Assert.Null(Current(vm));

        // 换入文件或会话的样本后，格子不再显示上一批手动点。
        vm.ReplaceSamples([[1, 2, 3]], [], "nT", 3);
        Assert.Empty(Recorded(vm));
    });

    [Fact]
    public Task Settings_ArePersistedPerSensorType_AndNeverGuessed() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var first = f.CreateVm();
        await first.EnsureLoadedAsync();
        Assert.Null(first.Guide.HeadAxis);
        Assert.Null(first.Guide.SideAxis);
        Assert.False(first.Guide.IsLeftHanded);                    // 默认右手系
        Assert.Contains("未设定", first.Guide.AxisHint);
        first.Guide.HeadAxis = ProbeAxis.MinusY;
        first.Guide.SideAxis = ProbeAxis.PlusY;
        Assert.Contains("不能是同一个轴", first.Guide.AxisHint);
        first.Guide.SideAxis = ProbeAxis.PlusZ;
        first.Guide.IsLeftHanded = true;
        first.Guide.Shape = ProbeShape.Cylinder;
        await first.Guide.PendingSave;

        var second = f.CreateVm();
        await second.EnsureLoadedAsync();
        Assert.Equal((ProbeAxis.MinusY, ProbeAxis.PlusZ, true), (second.Guide.HeadAxis, second.Guide.SideAxis, second.Guide.IsLeftHanded));
        Assert.Equal(ProbeShape.Cylinder, second.Guide.DisplayShape);

        // 双三轴单独设定：不能把单三轴的设定当成它的。
        second.SelectedSensorType = SensorType.DualTriaxialFluxgate;
        Assert.Null(second.Guide.HeadAxis);
        Assert.Equal(ProbeShape.Rod, second.Guide.DisplayShape);
        Assert.Contains("第一组", second.Guide.AxisTitle);
        second.Guide.HeadAxis = ProbeAxis.PlusX;
        second.Guide.SideAxis = ProbeAxis.MinusZ;
        await second.Guide.PendingSave;

        var third = f.CreateVm(dual: true);
        await third.EnsureLoadedAsync();
        Assert.Equal((ProbeAxis.PlusX, ProbeAxis.MinusZ, false), (third.Guide.HeadAxis, third.Guide.SideAxis, third.Guide.IsLeftHanded));
        third.SelectedSensorType = SensorType.TriaxialFluxgate;
        Assert.Equal((ProbeAxis.MinusY, true), (third.Guide.HeadAxis, third.Guide.IsLeftHanded));
    });

    [Fact]
    public Task ContinuousCollection_IsNotAffected() => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.CreateVm();
        vm.SelectedMode = CalibrationCollectionMode.Continuous;
        await f.StartAsync(vm);
        f.Hold(vm, Pose(0), count: 25);
        f.Bus.RaiseManualOrthoRecord();
        Assert.Equal(25, vm.CollectedSampleCount);
        Assert.False(f.Bus.ManualOrthoState.IsActive);
        Assert.Null(Current(vm));
        Assert.Empty(Recorded(vm));
        vm.StopCollectingCommand.Execute(null);
        Assert.Equal("采集完成，共 25 个样本", vm.CollectionStatus);
    });

    /// <summary>真实视图：格子可点击，示意图随当前点变化，没有绑定错误；设置截图目录时保存 PNG。</summary>
    [Theory]
    [InlineData(ProbeShape.Cube, 3)]
    [InlineData(ProbeShape.Cylinder, 27)]
    [InlineData(ProbeShape.Rod, 19)]
    public Task View_RendersGridAndPoseDrawing(ProbeShape shape, int target) => WpfTestHost.RunAsync(async () =>
    {
        using var f = await Fixture.CreateAsync();
        var vm = f.CreateVm(dual: shape == ProbeShape.Rod);
        if (shape != ProbeShape.Rod) vm.Guide.Shape = shape;
        var window = new Window
        {
            Content = new CalibrationPageView { DataContext = new CalibrationPage(vm, new SensorCalibrationViewModel(new SqliteCalibrationRepository(new DatabaseInitializer("unused.db")))) },
            Width = 1280, Height = 860, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
        };
        var errors = new StringWriter();
        using var listener = new TextWriterTraceListener(errors);
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        try
        {
            window.Show();
            await SaveAsync($"manual48-{shape}-start.png");
            SetAxes(vm);
            await f.StartAsync(vm);
            for (int point = 0; point < target; point++)
            {
                f.Hold(vm, Pose(point));
                vm.RecordCurrentPointCommand.Execute(null);
            }
            f.Hold(vm, Pose(ManualPoses.FaceOf(target), ManualPoses.HeadingOf(target) - 30));
            window.UpdateLayout(); await WpfTestHost.PumpAsync();

            var drawing = Assert.Single(Descendants<ProbePoseView>(window), v => v.IsVisible);
            Assert.Equal((shape, target), (drawing.Shape, drawing.Point));
            Assert.True(drawing.ActualWidth >= 180 && drawing.ActualHeight >= 160, $"示意图 {drawing.ActualWidth}×{drawing.ActualHeight}");
            var cells = Descendants<Button>(window).Where(b => b.DataContext is ManualPointSlot && b.IsVisible).ToArray();
            Assert.Equal(48, cells.Length);
            // 不滚动就能看到提示、示意图和「记录当前点」。
            var record = Assert.Single(Descendants<Button>(window), b => b.IsVisible && Equals(b.Content, "记录当前点"));
            var viewport = Descendants<ScrollViewer>(window).First(v => v.IsAncestorOf(record));
            foreach (FrameworkElement element in new FrameworkElement[] { record, drawing })
            {
                var bottom = element.TranslatePoint(new Point(0, element.ActualHeight), viewport).Y;
                Assert.True(bottom <= 520, $"{element.GetType().Name} 底边在 {bottom:0}，窗口较矮时会被挤出可视区");
            }
            await SaveAsync($"manual48-{shape}-turn.png");

            f.Hold(vm, Pose(target));
            Assert.Equal(ManualGuideStage.Ready, vm.Guide.Stage);
            await SaveAsync($"manual48-{shape}-ready.png");

            ((IInvokeProvider)new ButtonAutomationPeer(cells[1])).Invoke();
            await WpfTestHost.PumpAsync();
            Assert.Equal(1, Current(vm));
            Assert.Equal(1, drawing.Point);
            await SaveAsync($"manual48-{shape}-redo.png");
            Assert.DoesNotContain("System.Windows.Data Error", errors.ToString());
        }
        finally
        {
            window.Close();
            PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
        }

        async Task SaveAsync(string name)
        {
            window.UpdateLayout(); await WpfTestHost.PumpAsync();
            if (Environment.GetEnvironmentVariable("MAGNETOMETER_TEST_SCREENSHOTS") is not { Length: > 0 } directory) return;
            var content = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(directory);
            using var stream = File.Create(Path.Combine(directory, name));
            encoder.Save(stream);
        }
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }
}
