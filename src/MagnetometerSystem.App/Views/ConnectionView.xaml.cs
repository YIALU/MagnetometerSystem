using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Converters;

namespace MagnetometerSystem.App.Views;

public partial class ConnectionView : UserControl
{
    public ConnectionView()
    {
        InitializeComponent();
    }

    private void ProtocolLayout_SourceUpdated(object sender, DataTransferEventArgs e)
    {
        if (DataContext is ConnectionViewModel vm) vm.RefreshCorrectionLayout();
    }

    private void UseTabDelimiter_Click(object sender, RoutedEventArgs e)
    {
        AsciiDelimiterBox.SetCurrentValue(TextBox.TextProperty, DelimiterTextConverter.TabText);
        AsciiDelimiterBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }
}
