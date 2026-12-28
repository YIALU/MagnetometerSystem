using System.Windows;
using System.Windows.Controls;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Offline;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.App.Views.Dialogs;

public partial class OfflineRestoreWindow : Window
{
    public OfflineRestoreWindow(OfflineRestoreViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        Closed += (_, _) => model.Cancel();
    }

    public static async Task OpenAsync(Window? owner, string? directory = null, string? expected = null,
        string? activeId = null)
    {
        var dialogs = new WpfDialogService();
        directory ??= dialogs.PickFolder("打开原始报文目录");
        if (directory == null) return;
        if (RawDirectoryScanner.IsActiveDirectory(directory, activeId))
        {
            dialogs.Notify("该目录正在保存或收尾，请结束后再打开。", "离线还原");
            return;
        }
        var model = new OfflineRestoreViewModel();
        var window = new OfflineRestoreWindow(model) { Owner = owner };
        window.Show();
        await model.OpenAsync(directory, expected);
    }

    private async void SelectRange(object sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: IByteRange item } && DataContext is OfflineRestoreViewModel vm)
            await vm.LocateAsync(item.Segment, item.Offset);
    }

    private async void SelectSegment(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: SegmentRange s } && DataContext is OfflineRestoreViewModel vm)
            await vm.LocateAsync(s.Segment, s.Verified < s.Bytes ? s.Verified : 0);
    }
}
