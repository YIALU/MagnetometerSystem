using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Controls;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Services;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>48 点格子中的一格，绑定到固定的点号。</summary>
public sealed partial class ManualPointSlot(int point) : ObservableObject
{
    /// <summary>点号，从 0 开始。</summary>
    public int Point { get; } = point;
    public int Number => Point + 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description))]
    private bool _isRecorded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description))]
    private bool _isCurrent;

    public string Description => $"第 {Number} 点 · {ManualPoses.Faces[ManualPoses.FaceOf(Point)].Name} · {ManualPoses.HeadingOf(Point):0}° · "
        + (IsRecorded ? IsCurrent ? "正在重录" : "已记录，点击可重录" : IsCurrent ? "当前点" : "未记录，点击可先做这一点");

    /// <summary>格子外层的列表项没有另设名称，读屏软件读的就是这段文字。</summary>
    public override string ToString() => Description;
}

/// <summary>格子的一行：一个面的 8 个方向。</summary>
public sealed record ManualGuideRow(ManualPoseFace Face, IReadOnlyList<ManualPointSlot> Slots)
{
    /// <summary>列表行没有另设名称时，读屏软件读的就是这段文字。</summary>
    public override string ToString() =>
        $"第 {ManualPoses.FaceOf(Slots[0].Point) + 1} 面，已记录 {Slots.Count(s => s.IsRecorded)} / {Slots.Count}";
}

/// <summary>保存的设定；单三轴与双三轴的探头不同，轴对应分别保存。轴以名称保存，未设定为 null。</summary>
public sealed class ManualGuideSettings
{
    public const string PreferenceKey = "ManualCalibrationGuide";
    public string? Shape { get; set; }
    public AxisSetting Single { get; set; } = new();
    public AxisSetting Dual { get; set; } = new();

    public sealed class AxisSetting
    {
        public string? Head { get; set; }
        public string? Side { get; set; }
        public bool LeftHanded { get; set; }
    }
}

/// <summary>
/// 手动 48 点的实时指导：格子状态、当前点的示意图与说明、转动和停稳提示，以及外形与轴对应设定。
/// 计算在 <see cref="ManualPoseGuide"/>，当前点与样本在 <see cref="LiveCalibrationCollector"/>；这里只负责显示，从不阻止或触发记录。
/// </summary>
public sealed partial class ManualCalibrationGuideViewModel : ObservableObject
{
    private readonly LiveCalibrationCollector _collector;
    private readonly CalibrationSampleSet _samples;
    private readonly IUserPreferencesService? _preferences;
    private readonly Func<string> _completedStatus;
    private readonly ManualPoseGuide _guide = new();
    private ManualGuideSettings _settings = new();
    private bool _applyingSettings;
    private bool _settingsEdited;

    /// <param name="completedStatus">48 点都已记录时链路条显示的状态。</param>
    public ManualCalibrationGuideViewModel(LiveCalibrationCollector collector, CalibrationSampleSet samples,
        IUserPreferencesService? preferences, Func<string> completedStatus)
    {
        _collector = collector;
        _samples = samples;
        _preferences = preferences;
        _completedStatus = completedStatus;
        Rows = ManualPoses.Faces.Select(face => new ManualGuideRow(face,
            Enumerable.Range(face.FirstNumber - 1, ManualPoses.HeadingCount).Select(p => new ManualPointSlot(p)).ToArray())).ToArray();
        Slots = Rows.SelectMany(r => r.Slots).ToArray();
        RefreshPoints();
    }

    // ---- 格子与当前点 ----

    public IReadOnlyList<ManualGuideRow> Rows { get; }
    public IReadOnlyList<ManualPointSlot> Slots { get; }

    /// <summary>列标题：俯视顺时针的方向。</summary>
    public IReadOnlyList<string> Headings { get; } =
        Enumerable.Range(0, ManualPoses.HeadingCount).Select(i => $"{ManualPoses.HeadingOf(i):0}°").ToArray();

    /// <summary>用户换点或跳过之后触发，参数是给用户的说明。</summary>
    public event Action<string>? PointChanged;

    /// <summary>示意图显示的点：当前点；没有当前点时保持上一次显示的点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PoseTitle))]
    [NotifyPropertyChangedFor(nameof(PoseHow))]
    private int _displayPoint;

    private ManualPoseFace DisplayFace => ManualPoses.Faces[ManualPoses.FaceOf(DisplayPoint)];
    public string PoseTitle => $"第 {DisplayPoint + 1} 点 · {DisplayFace.Name} · {ManualPoses.HeadingOf(DisplayPoint):0}°";
    public string PoseHow => DisplayFace.How;

    /// <summary>与上一次记录的点不在同一面时，说明怎么翻面；同一面时为 null。</summary>
    [ObservableProperty] private string? _faceChangeText;

    /// <summary>未完成的面和各差几点。</summary>
    [ObservableProperty] private string _missingText = "";

    /// <summary>开始、记录、撤销、换点、清空或换了一批样本之后：按样本集重建格子状态，并重新观察是否停稳。</summary>
    public void RefreshPoints()
    {
        var recorded = _samples.ManualPointRecords(out var last).Select(r => r.Point).ToHashSet();
        var current = _collector.CurrentPoint;
        foreach (var slot in Slots)
        {
            slot.IsRecorded = recorded.Contains(slot.Point);
            slot.IsCurrent = slot.Point == current;
        }
        if (current is { } point) DisplayPoint = point;
        else if (recorded.Count == 0) DisplayPoint = 0;
        int? lastFace = last is { } l ? ManualPoses.FaceOf(l) : null;
        FaceChangeText = ManualPoses.DescribeFaceChange(lastFace, ManualPoses.FaceOf(DisplayPoint)) is { } change
            ? lastFace == null ? change : "换面：" + change : null;
        MissingText = ManualPoses.DescribeMissing(recorded);
        SkipPointCommand.NotifyCanExecuteChanged();
        SelectPointCommand.NotifyCanExecuteChanged();
        _guide.Restart();
        Refresh();
    }

    private bool HasCurrentPoint() => !_collector.IsRetaking && _collector.CurrentPoint != null;

    [RelayCommand(CanExecute = nameof(HasCurrentPoint))]
    private void SkipPoint()
    {
        int? skipped = _collector.CurrentPoint;
        if (!_collector.SkipPoint())
        {
            if (skipped != null) PointChanged?.Invoke("没有其他未记录的点");
            return;
        }
        RefreshPoints();
        PointChanged?.Invoke($"已跳过第 {skipped + 1} 点（仍算未记录），当前为第 {_collector.CurrentPoint + 1} 点");
    }

    private bool CanSelectPoint(ManualPointSlot? slot) => !_collector.IsRetaking && _collector.GuideInput(null) != null;

    [RelayCommand(CanExecute = nameof(CanSelectPoint))]
    private void SelectPoint(ManualPointSlot? slot)
    {
        if (slot == null || !_collector.SelectPoint(slot.Point)) return;
        RefreshPoints();
        PointChanged?.Invoke(slot.IsRecorded
            ? $"重录第 {slot.Number} 点：摆好停稳后记录，会替换这一点原来的样本"
            : $"当前为第 {slot.Number} 点");
    }

    // ---- 实时提示 ----

    [ObservableProperty] private ManualGuideStage _stage = ManualGuideStage.Waiting;
    private const string NotCollecting = "开始采集后显示提示";
    [ObservableProperty] private string _guidanceText = NotCollecting;

    /// <summary>界面线程定时调用：按最近的新读数更新提示，页面与链路条显示同一内容。</summary>
    public void Refresh()
    {
        if (_collector.GuideInput(Axes) is not { } input)
        {
            Stage = ManualGuideStage.Waiting;
            GuidanceText = NotCollecting;
            return;
        }
        var guidance = _guide.Evaluate(input);
        Stage = guidance.Stage;
        GuidanceText = guidance.Text;
        var status = guidance.Stage == ManualGuideStage.Complete ? _completedStatus() : guidance.Text;
        _collector.PublishManualStatus(status);
    }

    // ---- 外形与轴对应 ----

    public sealed record AxisOption(string Label, ProbeAxis Axis);

    public IReadOnlyList<AxisOption> AxisOptions { get; } =
    [
        new("+X", ProbeAxis.PlusX), new("-X", ProbeAxis.MinusX), new("+Y", ProbeAxis.PlusY),
        new("-Y", ProbeAxis.MinusY), new("+Z", ProbeAxis.PlusZ), new("-Z", ProbeAxis.MinusZ),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayShape))]
    private bool _isDual;

    /// <summary>单三轴探头的外形，由用户选择；双三轴固定为梯度杆。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayShape))]
    private ProbeShape _shape = ProbeShape.Cube;

    public ProbeShape DisplayShape => IsDual ? ProbeShape.Rod : Shape;

    [ObservableProperty] private ProbeAxis? _headAxis;
    [ObservableProperty] private ProbeAxis? _sideAxis;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRightHanded))]
    private bool _isLeftHanded;

    public bool IsRightHanded { get => !IsLeftHanded; set => IsLeftHanded = !value; }

    private ProbeAxes? Axes => ProbeAxes.Create(HeadAxis, SideAxis, IsLeftHanded);
    public bool HasAxes => Axes != null;

    public string AxisTitle => IsDual ? "轴对应（按第一组的轴）" : "轴对应";

    /// <summary>设定是否可用，以及保存失败的说明。</summary>
    public string AxisHint => _saveError ?? (HasAxes
        ? "转向提示与实际相反时，检查左右手系。"
        : HeadAxis != null && SideAxis != null
            ? "“头”和“侧”不能是同一个轴，请重新选择。"
            : "未设定：只显示示意图，不提示角度。按探头标注选择“头”“侧”朝向传感器的哪个轴。");

    private string? _saveError;

    partial void OnIsDualChanged(bool value) => ApplySettings();
    partial void OnShapeChanged(ProbeShape value) => OnSettingChanged();
    partial void OnHeadAxisChanged(ProbeAxis? value) => OnSettingChanged();
    partial void OnSideAxisChanged(ProbeAxis? value) => OnSettingChanged();
    partial void OnIsLeftHandedChanged(bool value) => OnSettingChanged();

    private ManualGuideSettings.AxisSetting CurrentAxisSetting => IsDual ? _settings.Dual : _settings.Single;

    private void OnSettingChanged()
    {
        if (_applyingSettings) return;
        _settingsEdited = true;
        _settings.Shape = Shape.ToString();
        var axes = CurrentAxisSetting;
        (axes.Head, axes.Side, axes.LeftHanded) = (HeadAxis?.ToString(), SideAxis?.ToString(), IsLeftHanded);
        NotifyAxesChanged();
        PendingSave = SaveAsync(PendingSave);
    }

    private void NotifyAxesChanged()
    {
        OnPropertyChanged(nameof(HasAxes));
        OnPropertyChanged(nameof(AxisHint));
        OnPropertyChanged(nameof(AxisTitle));
        Refresh();
    }

    /// <summary>把保存的设定显示到界面；名称无法识别时视为未设定。</summary>
    private void ApplySettings()
    {
        _applyingSettings = true;
        var axes = CurrentAxisSetting;
        Shape = Enum.TryParse<ProbeShape>(_settings.Shape, out var shape) && shape == ProbeShape.Cylinder ? shape : ProbeShape.Cube;
        HeadAxis = ParseAxis(axes.Head);
        SideAxis = ParseAxis(axes.Side);
        IsLeftHanded = axes.LeftHanded;
        _applyingSettings = false;
        NotifyAxesChanged();
    }

    private static ProbeAxis? ParseAxis(string? name) =>
        Enum.TryParse<ProbeAxis>(name, out var axis) && Enum.IsDefined(axis) ? axis : null;

    /// <summary>读取保存的设定；读取期间用户已经改过时以用户的为准。</summary>
    public async Task LoadSettingsAsync()
    {
        if (_preferences == null) return;
        try
        {
            var saved = await _preferences.GetPreferenceAsync<ManualGuideSettings>(ManualGuideSettings.PreferenceKey);
            if (saved == null || _settingsEdited) return;
            _settings = new ManualGuideSettings { Shape = saved.Shape, Single = saved.Single ?? new(), Dual = saved.Dual ?? new() };
            ApplySettings();
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError($"读取手动 48 点设定失败: {ex}"); }
    }

    /// <summary>最近一次保存（测试等待它完成）。</summary>
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// 立即发出：写入按发出的顺序完成，最后写入的总是最新设定；退出时保存设置排在后面，会等已发出的写入。
    /// 结果按顺序显示。
    /// </summary>
    private async Task SaveAsync(Task previous)
    {
        if (_preferences == null) return;
        var saving = _preferences.SetPreferenceAsync(ManualGuideSettings.PreferenceKey, _settings);
        await previous;
        string? error = null;
        try { await saving; }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"保存手动 48 点设定失败: {ex}");
            error = $"设定未能保存，本次仍可使用：{DatabaseErrorText.Describe(ex)}";
        }
        if (error == _saveError) return;
        _saveError = error;
        OnPropertyChanged(nameof(AxisHint));
    }
}
