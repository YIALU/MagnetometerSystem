using System.Windows;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Storage;
using MagnetometerSystem.Infrastructure.Database;

namespace MagnetometerSystem.App.Views.Dialogs;

public partial class SessionPickerDialog : Window
{
    private readonly IDataStorageService _storageService;

    public SessionInfo? SelectedSession { get; private set; }

    public SessionPickerDialog(IDataStorageService storageService)
    {
        _storageService = storageService;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "加载中...";
        try
        {
            var sessions = await _storageService.GetSessionsAsync();
            var usable = sessions.Where(s => !s.IsDeletionPending).ToList();
            SessionsGrid.ItemsSource = usable;
            StatusText.Text = $"共 {usable.Count} 个会话"
                + (usable.Count < sessions.Count ? $"，另有 {sessions.Count - usable.Count} 个正在删除或没有删完，未列出" : "");
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"加载失败: {DatabaseErrorText.Describe(ex)}";
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (SessionsGrid.SelectedItem is not SessionInfo s)
        {
            MessageBox.Show("请选择一个会话", "提示");
            return;
        }
        SelectedSession = s;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Grid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SessionsGrid.SelectedItem is SessionInfo s)
        {
            SelectedSession = s;
            DialogResult = true;
        }
    }
}
