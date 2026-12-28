using System.Globalization;
using System.Windows.Data;
using MagnetometerSystem.Infrastructure.Recording;

namespace MagnetometerSystem.App.Converters;

public sealed class RawAttachmentConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string id, IReadOnlyDictionary<string, RawAttachment> map] && map.TryGetValue(id, out var item)
            ? $"原始报文 · {item.DisplayState}" : "原始报文 · 正在检查";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
