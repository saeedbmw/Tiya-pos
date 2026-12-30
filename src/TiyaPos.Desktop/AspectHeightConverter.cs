using System.Globalization;
using System.Windows.Data;

namespace TiyaPos;

public sealed class AspectHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double width && double.IsFinite(width) && width > 0 ? Math.Round(width * 0.94, 1) : 150d;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
