using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace TiyaPos;

public sealed class PersianNumberConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null) return string.Empty;
        if (value is IFormattable formattable && value is not string)
            return ToPersianDigits(formattable.ToString("N0", CultureInfo.InvariantCulture) ?? string.Empty);
        return ToPersianDigits(value.ToString() ?? string.Empty);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;

    public static string ToPersianDigits(string value) =>
        string.Concat(value.Select(ch => ch >= '0' && ch <= '9'
            ? (char)('\u06F0' + ch - '0')
            : ch == ',' ? '\u066C' : ch));
}

public sealed class StockForegroundConverter : IValueConverter
{
    private static readonly Brush Normal = new SolidColorBrush(Color.FromRgb(22, 163, 74));
    private static readonly Brush Warning = new SolidColorBrush(Color.FromRgb(217, 119, 6));
    private static readonly Brush Critical = new SolidColorBrush(Color.FromRgb(220, 38, 38));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (!int.TryParse(System.Convert.ToString(value, CultureInfo.InvariantCulture), out var stock))
            return Normal;
        return stock <= 3 ? Critical : stock <= 6 ? Warning : Normal;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class PersianReportValueConverter : IValueConverter
{
    private static readonly PersianCalendar Calendar = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null) return string.Empty;

        if (value is DateTime date)
            return FormatDate(date);

        if (value is DateTimeOffset offset)
            return FormatDate(offset.LocalDateTime);

        if (value is IFormattable number && value is not string)
            return PersianNumberConverter.ToPersianDigits(number.ToString("N0", CultureInfo.InvariantCulture) ?? string.Empty);

        if (value is string text)
        {
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
                return FormatDate(parsed);
            return PersianNumberConverter.ToPersianDigits(text);
        }

        return value.ToString() ?? string.Empty;
    }

    private static string FormatDate(DateTime date)
    {
        var formatted = $"{Calendar.GetYear(date):0000}/{Calendar.GetMonth(date):00}/{Calendar.GetDayOfMonth(date):00} {date:HH:mm}";
        return PersianNumberConverter.ToPersianDigits(formatted);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
