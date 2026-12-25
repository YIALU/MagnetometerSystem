using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MagnetometerSystem.App.Helpers;
using MagnetometerSystem.App.ViewModels;

namespace MagnetometerSystem.App.Views;

public partial class AcquisitionWorkspaceView : UserControl
{
    private MainViewModel? _vm;
    private DeviceCommandViewModel? _log;
    private INotifyCollectionChanged? _rawLines, _records;
    private double _dockHeight = 230;
    private readonly ListTailFollower _trafficFollower, _rawFollower, _recordFollower;

    // 诊断与测试用：各列表为跟到最新一条而滚动的次数。
    internal int TrafficScrollCount => _trafficFollower.ScrollCount;
    internal int RawScrollCount => _rawFollower.ScrollCount;
    internal int RecordScrollCount => _recordFollower.ScrollCount;

    public AcquisitionWorkspaceView()
    {
        InitializeComponent();
        _trafficFollower = new ListTailFollower(TrafficLog);
        _rawFollower = new ListTailFollower(RawList);
        _recordFollower = new ListTailFollower(RecordList);
        _trafficFollower.ShownChanged += shown => _log?.SetTrafficViewVisible(this, shown);
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
        Unloaded += (_, _) => Attach(null);
        Loaded += (_, _) => Attach(DataContext as MainViewModel);
    }

    private void Attach(MainViewModel? vm)
    {
        if (ReferenceEquals(vm, _vm)) return;
        if (_vm != null) _vm.WorkspaceLayout.PropertyChanged -= OnLayoutChanged;
        if (_rawLines != null) _rawLines.CollectionChanged -= OnRawLinesChanged;
        if (_records != null) _records.CollectionChanged -= OnRecordsChanged;
        if (_log != null) { _log.TrafficLogFlushed -= OnTrafficFlushed; _log.SetTrafficViewVisible(this, false); }
        _vm = vm;
        _rawLines = vm?.ConnectionVM.RawDataLines;
        _records = vm?.ConnectionVM.ParseRecords;
        _log = vm?.DeviceCommandVM;
        if (vm == null) return;
        vm.WorkspaceLayout.PropertyChanged += OnLayoutChanged;
        if (_rawLines != null) _rawLines.CollectionChanged += OnRawLinesChanged;
        if (_records != null) _records.CollectionChanged += OnRecordsChanged;
        if (_log != null) { _log.TrafficLogFlushed += OnTrafficFlushed; _log.SetTrafficViewVisible(this, _trafficFollower.IsShown); }
        ApplyLayout();
    }

    /// <summary>新增或合并到最后一行时滚到底部（每批一次）。</summary>
    private void OnRecordsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace) _recordFollower.Request();
    }

    private void OnLayoutChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceLayoutViewModel.DockOpen) or nameof(WorkspaceLayoutViewModel.SidePanelOpen))
            ApplyLayout();
    }

    /// <summary>
    /// 停靠区高度由分隔条调整（本地值），收起时记住高度，展开时恢复；
    /// 侧栏收起时连同间距一起让出宽度给曲线。
    /// </summary>
    private void ApplyLayout()
    {
        if (_vm == null) return;
        var layout = _vm.WorkspaceLayout;
        if (layout.DockOpen)
        {
            DockRow.Height = new GridLength(_dockHeight);
            DockRow.MinHeight = 140;
            DockSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            if (DockRow.ActualHeight > 140) _dockHeight = DockRow.ActualHeight;
            DockRow.MinHeight = 0;
            DockRow.Height = GridLength.Auto;
            DockSplitter.Visibility = Visibility.Collapsed;
        }
        SidePanel.Visibility = layout.SidePanelOpen ? Visibility.Visible : Visibility.Collapsed;
        SideColumn.Width = layout.SidePanelOpen ? new GridLength(350) : new GridLength(0);
        SideGapColumn.Width = layout.SidePanelOpen ? new GridLength(12) : new GridLength(0);
    }

    private void DockTab_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is { WorkspaceLayout.DockOpen: false }) _vm.WorkspaceLayout.DockOpen = true;
    }

    /// <summary>日志每次刷新跟到最新一条；暂停滚动时保持用户正在看的行不动。</summary>
    private void OnTrafficFlushed(int removedFromHead)
    {
        if (_log?.PauseAutoScroll == true) _trafficFollower.KeepPosition(removedFromHead);
        else _trafficFollower.Request();
    }

    private void OnRawLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add) _rawFollower.Request();
    }
}
