using System.Windows.Controls;
using MagnetometerSystem.App.Helpers;
using MagnetometerSystem.App.ViewModels;

namespace MagnetometerSystem.App.Views;

public partial class DeviceCommandView : UserControl
{
    private DeviceCommandViewModel? _vm;
    private readonly ListTailFollower _trafficFollower;

    public DeviceCommandView()
    {
        InitializeComponent();
        _trafficFollower = new ListTailFollower(TrafficList);
        _trafficFollower.ShownChanged += shown => _vm?.SetTrafficViewVisible(this, shown);
        DataContextChanged += (_, _) => Attach(DataContext as DeviceCommandViewModel);
        Unloaded += (_, _) => Attach(null);
        Loaded += (_, _) => Attach(DataContext as DeviceCommandViewModel);
    }

    /// <summary>为跟到最新一条而滚动的次数（诊断与测试用）。</summary>
    internal int TrafficScrollCount => _trafficFollower.ScrollCount;

    private void Attach(DeviceCommandViewModel? vm)
    {
        if (ReferenceEquals(vm, _vm)) return;
        if (_vm != null) { _vm.TrafficLogFlushed -= OnTrafficFlushed; _vm.SetTrafficViewVisible(this, false); }
        _vm = vm;
        if (_vm != null) { _vm.TrafficLogFlushed += OnTrafficFlushed; _vm.SetTrafficViewVisible(this, _trafficFollower.IsShown); }
    }

    /// <summary>每次刷新跟到最新一条；暂停滚动时保持用户正在看的行不动。</summary>
    private void OnTrafficFlushed(int removedFromHead)
    {
        if (_vm?.PauseAutoScroll == true) _trafficFollower.KeepPosition(removedFromHead);
        else _trafficFollower.Request();
    }
}
