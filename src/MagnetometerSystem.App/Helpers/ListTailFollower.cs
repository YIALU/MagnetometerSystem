using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MagnetometerSystem.App.Helpers;

/// <summary>
/// 让日志类列表跟到最后一条，同时把界面线程上的代价压到每批一次：
/// <list type="bullet">
/// <item>同一轮调度里的多次请求合并为一次，在集合通知全部处理完之后执行（不在集合通知里同步布局）；</item>
/// <item>用 ScrollViewer.ScrollToBottom，只记下目标位置，随下一次正常布局生效，不像 ScrollIntoView 那样立即强制整窗布局；</item>
/// <item>列表不可见（其他页签、收起、换页）或窗口最小化时不滚动，重新可见时补一次到最新。</item>
/// </list>
/// 只影响显示位置，不改变列表内容。
/// </summary>
internal sealed class ListTailFollower
{
    private readonly ListBox _list;
    private Window? _window;
    private bool _queued;
    private bool _behindWhileHidden;

    public ListTailFollower(ListBox list)
    {
        _list = list;
        _list.IsVisibleChanged += (_, _) => OnShownMaybeChanged();
        _list.Loaded += (_, _) => { AttachWindow(Window.GetWindow(_list)); OnShownMaybeChanged(); };
        _list.Unloaded += (_, _) => { AttachWindow(null); OnShownMaybeChanged(); };
    }

    /// <summary>实际执行滚动的次数（诊断与测试用）。</summary>
    public int ScrollCount { get; private set; }

    /// <summary>请求跟到最后一条。</summary>
    public void Request()
    {
        if (_queued) return;
        _queued = true;
        _list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Run);
    }

    /// <summary>
    /// 不跟随时（例如暂停滚动）开头移除了 <paramref name="removed"/> 项：按项滚动的列表把位置上移同样的项数，
    /// 用户正在看的行留在原处，直到它们自己被移除。
    /// </summary>
    public void KeepPosition(int removed)
    {
        if (removed <= 0 || FindScrollViewer() is not { CanContentScroll: true } viewer
            || VirtualizingPanel.GetScrollUnit(_list) != ScrollUnit.Item) return;
        viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset - removed));
    }

    /// <summary>列表是否显示在屏幕上：可见、已加载且窗口未最小化。</summary>
    public bool IsShown => _list.IsVisible && _list.IsLoaded && _window is not { WindowState: WindowState.Minimized };

    /// <summary><see cref="IsShown"/> 变化。</summary>
    public event Action<bool>? ShownChanged;

    private bool _lastShown;

    private void Run()
    {
        _queued = false;
        if (_list.Items.Count == 0) return;
        if (!IsShown) { _behindWhileHidden = true; return; }
        _behindWhileHidden = false;
        if (FindScrollViewer() is not { } viewer) return;
        viewer.ScrollToBottom();
        ScrollCount++;
    }

    private void OnShownMaybeChanged()
    {
        var shown = IsShown;
        if (shown != _lastShown) { _lastShown = shown; ShownChanged?.Invoke(shown); }
        if (_behindWhileHidden && shown) Request();
    }

    private void AttachWindow(Window? window)
    {
        if (ReferenceEquals(window, _window)) return;
        if (_window != null) _window.StateChanged -= OnWindowStateChanged;
        _window = window;
        if (_window != null) _window.StateChanged += OnWindowStateChanged;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => OnShownMaybeChanged();

    private ScrollViewer? FindScrollViewer()
    {
        if (VisualTreeHelper.GetChildrenCount(_list) == 0) _list.ApplyTemplate();
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(_list);
        while (queue.Count > 0)
        {
            var d = queue.Dequeue();
            if (d is ScrollViewer viewer) return viewer;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) queue.Enqueue(VisualTreeHelper.GetChild(d, i));
        }
        return null;
    }
}
