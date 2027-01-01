using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace TiyaPos;

/// <summary>
/// Chooses the reading direction for a text leaf without changing its parent layout.
/// Arabic/Persian and Hebrew text is RTL; Latin text and numeric identifiers remain LTR.
/// </summary>
public sealed class PersianTextAlignmentConverter : IValueConverter
{
    private static readonly PersianTextDirectionConverter Direction = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var direction = Direction.Convert(value, typeof(FlowDirection), parameter, culture);
        if (direction is FlowDirection.RightToLeft)
            return TextAlignment.Right;

        if (value is string text && text.Length > 0 && text.All(character =>
                char.IsDigit(character) || char.IsPunctuation(character) || char.IsWhiteSpace(character) || char.IsSymbol(character)))
            return TextAlignment.Center;

        return TextAlignment.Left;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PersianTextDirectionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string text || text.Length == 0)
            return FlowDirection.LeftToRight;

        foreach (var character in text)
        {
            // Numeric values and IDs should keep their natural LTR reading order.
            if (char.IsDigit(character))
                return FlowDirection.LeftToRight;

            if (!char.IsLetter(character))
                continue;

            return IsRightToLeftLetter(character)
                ? FlowDirection.RightToLeft
                : FlowDirection.LeftToRight;
        }

        return FlowDirection.LeftToRight;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static bool IsRightToLeftLetter(char value)
    {
        return value is >= '\u0590' and <= '\u08FF'
            or >= '\uFB1D' and <= '\uFDFF'
            or >= '\uFE70' and <= '\uFEFF';
    }
}
