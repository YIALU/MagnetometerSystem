using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;

namespace MagnetometerSystem.App.Views.Dialogs;

public partial class FeedbackDialog : Window
{
    private readonly FeedbackViewModel _vm;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _closeReady;
    private bool _closing;
    public FeedbackDialog(FeedbackViewModel vm)
    {
        InitializeComponent(); DataContext = _vm = vm;
        Loaded += async (_, _) => { await _vm.InitializeAsync(); _saveTimer.Start(); };
        _saveTimer.Tick += async (_, _) => { _saveTimer.Stop(); await _vm.SaveDraftAsync(); if (!_closeReady) _saveTimer.Start(); };
        Closing += async (_, e) =>
        {
            if (_closeReady) return;
            e.Cancel = true;
            if (_closing) return;
            if (_vm.IsSubmitting) { _vm.Status = "正在提交，请等待回执后关闭。"; return; }
            _closing = true; _saveTimer.Stop(); await _vm.SaveDraftAsync(); _closeReady = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        };
        Closed += (_, _) => _saveTimer.Stop();
    }
    public Task SaveDraftAsync() => _vm.SaveDraftAsync();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private Window? _preview;
    private async void PreviewLogs_Click(object sender, RoutedEventArgs e)
    {
        // 只开一个预览窗口：两个窗口可能显示不同内容，无法判断将发送哪一份。
        if (_preview is not null) { _preview.Activate(); return; }
        var box = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0), Padding = new Thickness(8)
        };
        var refresh = new Button { Content = "刷新日志", Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Right };
        // 主界面和这里都能刷新：两处共用同一份快照，读取期间都不能再刷新，显示的始终是将要发送的内容。
        void Show()
        {
            refresh.IsEnabled = _vm.CanRefreshLogs;
            if (_vm.IsReadingLogs) return;
            box.Text = _vm.CurrentLogText is { Length: > 0 } text ? text : "没有找到可附带的日志。";
            box.ScrollToEnd();
        }
        void OnLogsChanged(object? _, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(FeedbackViewModel.LogSnapshotText)) Show();
        }
        refresh.Click += async (_, _) => await _vm.RefreshLogsAsync();
        var hint = new TextBlock
        {
            Text = "提交时发送的就是下面这份内容，之后新增的日志不会加入；需要最新日志时点“刷新日志”。",
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0)
        };
        var header = new DockPanel { Margin = new Thickness(8) };
        DockPanel.SetDock(refresh, Dock.Right); header.Children.Add(refresh); header.Children.Add(hint);
        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top); layout.Children.Add(header); layout.Children.Add(box);
        var preview = _preview = new Window
        {
            Title = "将随反馈发送的日志", Owner = this, Width = 760, Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Content = layout
        };
        _vm.PropertyChanged += OnLogsChanged;
        preview.Closed += (_, _) => { _vm.PropertyChanged -= OnLogsChanged; _preview = null; };
        preview.Show();
        await _vm.PreviewLogsAsync();
        Show();
    }

    private void TimeSettings_Click(object sender, RoutedEventArgs e) => TimeSettings.Open(text => _vm.Status = text);

    private void IssueLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.ToString()) { UseShellExecute = true }); }
        catch { _vm.Status = "无法打开浏览器，请稍后重试。"; }
        e.Handled = true;
    }
}
