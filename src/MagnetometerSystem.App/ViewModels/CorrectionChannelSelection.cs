using System.Collections.ObjectModel;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.App.ViewModels;

/// <summary>
/// 实时、回放与批量共用。自动建议与用户手填分开记录，重新选择参数时不能把旧建议当成用户确认。
/// 两组同时更新，调用方再一次性通知界面或发布显示快照。
/// </summary>
internal sealed class CorrectionChannelSelection
{
    private string? _manualFirst, _manualSecond;
    private string _suggestedFirst = "", _suggestedSecond = "";
    private OrthogonalityParams? _first, _second;

    public bool HasManualInput => _manualFirst != null || _manualSecond != null;
    public string First { get => _manualFirst ?? _suggestedFirst; set => _manualFirst = value; }
    public string Second { get => _manualSecond ?? _suggestedSecond; set => _manualSecond = value; }

    public void Refresh((int[]? First, int[]? Second) suggestion, OrthogonalityParams? first,
        OrthogonalityParams? second, bool layoutChanged)
    {
        second = first?.Joint?.Second ?? second;
        bool firstChanged = NeedsConfirmation(_first, first);
        bool pairChanged = firstChanged && (_first?.Joint != null || first?.Joint != null);
        if (layoutChanged || firstChanged) _manualFirst = null;
        if (layoutChanged || pairChanged || NeedsConfirmation(_second, second)) _manualSecond = null;
        (_first, _second) = (first, second);
        _suggestedFirst = suggestion.First == null ? "" : string.Join(",", suggestion.First);
        _suggestedSecond = suggestion.Second == null ? "" : string.Join(",", suggestion.Second);
    }

    // 同一布局、同一条配置的手填映射优先。切换模式时两组均需重新确认，
    // 换一条独立参数时不影响另一组。没有选过参数时允许用户先填写索引。
    private static bool NeedsConfirmation(OrthogonalityParams? old, OrthogonalityParams? next) =>
        old != null && (next == null || old.Id != next.Id || old.Probe != next.Probe
            || (old.Joint == null) != (next.Joint == null)
            || old.SensorSerial != next.SensorSerial
            || OrthogonalityParams.CanonicalUnit(old.Unit) != OrthogonalityParams.CanonicalUnit(next.Unit));

    // WPF 更换 ItemsSource 时可能先把 SelectedItem 回写为 null。先解析两组的新实例，
    // 安装列表期间忽略选择回调，完成后由调用方一次更新通道和生效快照。
    public bool Reloading { get; private set; }

    public void ReloadProfiles(IReadOnlyList<OrthogonalityParams> profiles,
        OrthogonalityParams? first, OrthogonalityParams? second,
        Action<ObservableCollection<OrthogonalityParams>, OrthogonalityParams?, OrthogonalityParams?> install)
    {
        var usable = new ObservableCollection<OrthogonalityParams>(profiles.Where(IsUsable));
        OrthogonalityParams? Resolve(OrthogonalityParams? old)
        {
            if (old == null) return null;
            var next = usable.FirstOrDefault(p => p.Id == old.Id);
            return NeedsConfirmation(old, next) || NeedsConfirmation(old.Joint?.Second, next?.Joint?.Second)
                ? null : next;
        }

        var selected = Resolve(first);
        var independent = first?.Joint == null && second?.Joint == null ? Resolve(second) : null;
        Reloading = true;
        try { install(usable, selected, independent); }
        finally { Reloading = false; }
    }

    private static bool IsUsable(OrthogonalityParams profile)
    {
        if (profile.LoadError != null) return false;
        try { profile.Validate(); return true; }
        catch (ArgumentException) { return false; }
    }
}
