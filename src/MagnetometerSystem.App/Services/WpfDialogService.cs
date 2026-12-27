using System.Windows;
using Microsoft.Win32;
using MagnetometerSystem.App.Views.Dialogs;
using MagnetometerSystem.Core.Storage;

namespace MagnetometerSystem.App.Services;

/// <summary>用 WPF 消息框、系统文件对话框和程序自带的对话框实现 <see cref="IDialogService"/>。</summary>
public sealed class WpfDialogService : IDialogService
{
    public bool Confirm(string message, string title, bool warning = true) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, warning ? MessageBoxImage.Warning : MessageBoxImage.Question) == MessageBoxResult.Yes;

    public void Notify(string message, string title) => MessageBox.Show(message, title);

    public string? PickFolder(string title)
    {
        var picker = new OpenFolderDialog { Title = title };
        return picker.ShowDialog() == true ? picker.FolderName : null;
    }

    public string? PromptText(string title, string prompt, string defaultValue)
    {
        // 使用简单的 WPF Window 作为输入对话框
        var dialog = new Window
        {
            Title = title,
            Width = 400,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current?.MainWindow,
            ResizeMode = ResizeMode.NoResize
        };

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(15) };
        var label = new System.Windows.Controls.TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 8) };
        var textBox = new System.Windows.Controls.TextBox { Text = defaultValue, Margin = new Thickness(0, 0, 0, 12) };
        var buttonPanel = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var okButton = new System.Windows.Controls.Button
        {
            Content = "确定",
            Width = 75,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        var cancelButton = new System.Windows.Controls.Button
        {
            Content = "取消",
            Width = 75,
            IsCancel = true
        };

        string? result = null;
        okButton.Click += (s, e) => { result = textBox.Text; dialog.DialogResult = true; };
        cancelButton.Click += (s, e) => { dialog.DialogResult = false; };

        buttonPanel.Children.Add(okButton);
        buttonPanel.Children.Add(cancelButton);
        panel.Children.Add(label);
        panel.Children.Add(textBox);
        panel.Children.Add(buttonPanel);
        dialog.Content = panel;

        dialog.ShowDialog();
        return result;
    }

    public string? PickOpenFile(string title, string filter, string defaultExt)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, DefaultExt = defaultExt };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? PickSaveFile(string title, string filter, string defaultExt, string fileName)
    {
        var dialog = new SaveFileDialog { Title = title, Filter = filter, FileName = fileName, DefaultExt = defaultExt };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public SessionInfo? PickSession(IDataStorageService storage)
    {
        var picker = new SessionPickerDialog(storage) { Owner = Application.Current?.MainWindow };
        return picker.ShowDialog() == true ? picker.SelectedSession : null;
    }

    public void ShowHelp(HelpTopic topic)
    {
        Window dialog = topic switch
        {
            HelpTopic.CalibrationCsvFormat => new CsvFormatHelpDialog(),
            HelpTopic.ProfileUsage => new ProfileUsageHelpDialog(),
            _ => throw new ArgumentOutOfRangeException(nameof(topic), topic, null),
        };
        dialog.Owner = Application.Current?.MainWindow;
        dialog.ShowDialog();
    }
}
