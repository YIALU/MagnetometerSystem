using System.Windows;
using MagnetometerSystem.App.Views.Dialogs;
using MagnetometerSystem.Infrastructure.Recording;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MagnetometerSystem.App.ViewModels;

namespace MagnetometerSystem.App.Views;

public partial class DataPageView : UserControl
{
    public DataPageView() => InitializeComponent();

    private SessionListViewModel? Sessions => (DataContext as DataPageViewModel)?.Sessions;

    private async void OpenExternal(object sender, RoutedEventArgs e) =>
        await OfflineRestoreWindow.OpenAsync(Window.GetWindow(this), activeId: Sessions?.BusyRecordingId);

    private async void OpenCandidate(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RecordingCandidate item })
            await OfflineRestoreWindow.OpenAsync(Window.GetWindow(this), item.DirectoryPath, activeId: Sessions?.BusyRecordingId);
    }

    private async void OpenSelected(object sender, RoutedEventArgs e)
    {
        if (DataContext is DataPageViewModel { IsSelectedUsable: true, IsSelectedActive: false } page &&
            page.Sessions.SelectedRaw is { Directory: { } directory } item)
            await OfflineRestoreWindow.OpenAsync(Window.GetWindow(this), directory, item.Id, page.Sessions.BusyRecordingId);
    }

    private HistoryPlaybackViewModel? Playback => (DataContext as DataPageViewModel)?.Playback;

    private void OnSeekDragStarted(object sender, DragStartedEventArgs e) => Playback?.OnSeekDragStarted();

    private void OnSeekDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is Slider slider) Playback?.OnSeekDragCompleted(slider.Value);
    }
}
