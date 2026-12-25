using System.Windows;
using System.Windows.Controls;
using MagnetometerSystem.App.Converters;

namespace MagnetometerSystem.App.Views;

public partial class ConnectionView : UserControl
{
    public ConnectionView()
    {
        InitializeComponent();
    }

    private void UseTabDelimiter_Click(object sender, RoutedEventArgs e)
    {
        AsciiDelimiterBox.SetCurrentValue(TextBox.TextProperty, DelimiterTextConverter.TabText);
        AsciiDelimiterBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }
}
