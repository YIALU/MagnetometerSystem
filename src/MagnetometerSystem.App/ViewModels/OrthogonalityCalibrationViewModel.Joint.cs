using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.App.ViewModels;

public partial class OrthogonalityCalibrationViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsJoint))]
    [NotifyPropertyChangedFor(nameof(SensorSummary))]
    [NotifyPropertyChangedFor(nameof(DualSaveHint))]
    [NotifyPropertyChangedFor(nameof(ReferenceFieldNotice))]
    private bool _jointMode;

    public bool IsJoint => IsDualSensor && JointMode;
    public string DualSaveHint => IsJoint
        ? "保存一套联合配置，包含两路内参、共享参考场和探头 2 到探头 1 的旋转与平移。保存后需手动选用。"
        : $"分别保存第一组（{ProbeLabel(_batchProbes.First)}）和第二组（{ProbeLabel(_batchProbes.Second)}）。第二组名称后加“_第二组”。";

    private static string ProbeLabel(FittedProbe? probe) => probe switch
    {
        FittedProbe.Probe1 => "探头 1",
        FittedProbe.Probe2 => "探头 2",
        _ => "应用时手填通道"
    };

    // 会话切换模式后按原始列重新取样。实时批次只有在原布局仍可核对且六轴选择
    // 完全相同的情况下才能跨模式使用。断开连接时没有下拉选项，不能视为已核对。
    private bool _batchWasJoint;
    private bool RequiresNewBatch => _samples.Count > 0 &&
        (_samples.ChannelCount != FittingGroups * 3 || _samples.SourceKey == FileSourceKey && IsJoint
         || _samples.SourceKey == PairedFileSourceKey && !IsJoint
         || _samples.Map != null && _batchWasJoint != IsJoint && !ConfirmedLiveMapping);

    private bool ConfirmedLiveMapping => DataSource == CalibrationDataSource.Live && Fitting.IsValid
        && CurrentFittingSourceKey().Length > 0 && !FittingMapMismatch;

    partial void OnJointModeChanged(bool value)
    {
        ++_sessionLoadVersion;
        InvalidateSolution();
        DataValidation = null;
        HasValidationWarnings = false;
        ValidationStatusText = "";
        if (IsCollecting || !IsDualSensor) return;

        // 独立拟合按出现顺序分组，联合拟合和回放按探头编号分组。先重新识别，
        // 不能只调整下拉框而把上一次读取的第一组当成新的探头 1。
        Fitting.ApplySuggestion();
        if (DataSource == CalibrationDataSource.Session && _loadedSession != null)
        {
            if (!Fitting.IsValid)
                CollectionStatus = "请按原始列号选择两组三轴，选齐后自动重新读取会话。";
            else if (_samples.Count == 0 || RequiresNewBatch || FittingMapMismatch)
            {
                CollectionStatus = "正在按当前拟合通道重新读取会话…";
                ReloadSessionIfSelected();
            }
            else
            {
                // 上次重读尚未完成就切回了原模式，原始样本及映射仍然匹配。
                CollectionStatus = WithReferenceNotice($"已恢复会话 '{_loadedSession.Name}' 的原拟合通道。");
                RunDataValidation();
            }
        }
    }

    // 直接把输入框绑定到 double? 时，WPF 转换失败会悄悄沿用上一次成功值。
    [ObservableProperty] private string _referenceInput = "";
    private bool _editingReference;
    public bool ReferenceInputValid => string.IsNullOrWhiteSpace(ReferenceInput)
        || ReferenceFieldStrength is double field && double.IsFinite(field) && field > 0;

    partial void OnReferenceInputChanged(string value)
    {
        _editingReference = true;
        try
        {
            ReferenceFieldStrength = double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out var field)
                ? field : null;
        }
        finally { _editingReference = false; }
        if (!ReferenceInputValid) InvalidateSolution();
        OnPropertyChanged(nameof(ReferenceInputValid));
        UpdateStepNavigation();
    }

    private long _solutionRevision;

    private void InvalidateSolution()
    {
        _solutionRevision++;
        CalculationResult = SecondCalculationResult = null;
        FirstGroupResult = SecondGroupResult = null;
        JointResult = null;
        SelectedJointPoint = null;
        SavedProfile = SavedSecondProfile = null;
        CalculationStatus = "尚未计算";
        SaveStatus = "";
        UpdateStepNavigation();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JointReference))]
    [NotifyPropertyChangedFor(nameof(JointVerdict))]
    [NotifyPropertyChangedFor(nameof(ManualJointResult))]
    private DualProbeResult? _jointResult;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RetakePointCommand))]
    private DualProbePoint? _selectedJointPoint;

    public bool ManualJointResult => JointResult != null && _samples.ManualPoints;

    public string JointReference => JointResult is { Success: true } result
        ? $"共享参考场  {result.ReferenceField:G10} {CollectedUnit}（{(ReferenceFieldStrength == null ? "共同有效点估算" : "手填")}）"
        : "";

    public string JointVerdict => JointResult is { } result
        ? $"共同有效 {result.ValidCount:N0} / {result.TotalCount:N0} 对    有效点{Verdict(result.ValidPassed)}    {(result.PointNumberNotice.Length == 0 ? "全批" : "文件内记录")}{Verdict(result.BatchPassed)}"
        : "";

    private static string Verdict(bool passed) => passed ? "通过" : "未通过";

    private async Task CalculateJointAsync(CalibrationSamples samples, double? reference, long revision)
    {
        var (result, firstGroup, secondGroup) = await Task.Run<(DualProbeResult, OrthoGroupResult?, OrthoGroupResult?)>(() =>
        {
            var fit = DualProbeCalculator.Calculate(samples, reference);
            if (!fit.Success) return (fit, null, null);

            // 原有的三面投影和内参评级只展示共同参与拟合的点；全点另按原点号绘制。
            var numbers = fit.Points.Where(p => p.IsValid).Select(p => p.Number).ToHashSet();
            OrthoGroupResult Group(OrthogonalityResult solution, List<double[]> rows)
            {
                var valid = rows.Where((_, i) => numbers.Contains(samples.PointNumbers?[i] ?? i + 1)).ToArray();
                var raw = OrthoMatrixHelpers.ToMatrix(valid);
                return new OrthoGroupResult(solution, raw, OrthoMatrixHelpers.ApplyAll(solution, raw));
            }
            return (fit, Group(fit.First, samples.First), Group(fit.Second, samples.Second));
        });

        if (revision != _solutionRevision || samples.Generation != _samples.Generation)
        {
            CalculationStatus = "拟合数据或输入已更换，请重新计算。";
            return;
        }
        JointResult = result;
        SelectedJointPoint = result.Points.FirstOrDefault(p => p.IsAbnormal) ?? result.Points.FirstOrDefault();
        if (!result.Success)
        {
            CalculationStatus = result.ErrorMessage;
            return;
        }
        CalculationResult = result.First;
        SecondCalculationResult = result.Second;
        FirstGroupResult = firstGroup;
        SecondGroupResult = secondGroup;
        CalculationStatus = result.BatchPassed
            ? result.PointNumberNotice.Length == 0 ? "全批通过，可保存联合配置。" : "文件内记录通过，请核对断档处是否漏测后再保存。"
            : ManualJointResult ? "全批未通过，请选中异常点重采。"
            : "全批未通过，请按原点号复测并重新加载。";
    }

    private bool CanRetakePoint() => IsJoint && ManualJointResult && SelectedJointPoint is { Number: >= 1 and <= ManualPointTarget }
        && !IsCollecting && !IsCalculating;

    partial void OnIsCalculatingChanged(bool value) => RetakePointCommand.NotifyCanExecuteChanged();

    /// <summary>沿用冻结的通道布局和原样本集。成功记录之前不动旧解，取消则直接返回结果。</summary>
    [RelayCommand(CanExecute = nameof(CanRetakePoint))]
    private void RetakePoint()
    {
        if (!CanRetakePoint() || SelectedJointPoint is not { } selected) return;
        if (DataSource != CalibrationDataSource.Live || _dataBus.CurrentConnection == null || _dataBus.IsPlaybackMode
            || _samples.Map is not { Count: 6 } map || _samples.SourceKey != CurrentFittingSourceKey() || FittingMapMismatch)
        {
            CalculationStatus = "请重新连接原设备，确认协议、单位与两组拟合通道和采集时相同，再重采。";
            return;
        }

        var names = _dataBus.AcquisitionChannelNames;
        var units = _dataBus.AcquisitionChannelUnits;
        var plan = new LiveCalibrationPlan(map.ToArray(), map.Select(i => names[i]).ToArray(), names, units,
            true, _samples.Generation, selected.Number - 1);
        SelectedMode = CalibrationCollectionMode.Manual48;
        CollectionSummary = $"重采第 {selected.Number} 点 · 记录后自动重算，点「结束采集」取消";
        var previousFile = RawFileName;
        _rawRecorder.Open(new CalibrationRawCsvHeader(ProfileName, SelectedSensorType.ToString(), CollectedUnit,
            SelectedMode.ToString(), plan.Labels));
        _rawRecorder.AppendComment($"重采第 {selected.Number} 点，前次记录 {previousFile}");
        RawFilePath = _rawRecorder.FilePath;
        _collector.Start(plan);
        IsCollecting = true;
        CurrentStep = 2;
        UpdateRawFileStatus();
        StartGuide();
        CollectionStatus = $"只重采第 {selected.Number} 点。停稳后记录两路最近 10 条新读数并自动重算，点「结束采集」取消。";
    }
}
