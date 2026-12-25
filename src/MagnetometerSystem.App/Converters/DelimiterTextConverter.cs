using System.Globalization;
using System.Windows.Data;

namespace MagnetometerSystem.App.Converters;

/// <summary>
/// 分隔符输入框：制表符显示为“Tab”，填写 Tab 或 \t 时保存为真正的制表符；其他内容原样。
/// 已保存的两字符 \t 仍显示为 \t，只要不重新填写就不会改变。
/// </summary>
public class DelimiterTextConverter : IValueConverter
{
    public const string TabText = "Tab";

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is "\t" ? TabText : value ?? "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text && (text == "\\t" || text.Equals(TabText, StringComparison.OrdinalIgnoreCase)) ? "\t" : value;
}
