using System.Globalization;
using System.Text;

namespace TiyaPos.Services;

/// <summary>Parses non-negative toman amounts entered with Persian or Arabic digits.</summary>
public static class PaymentAmountParser
{
    public static bool TryParse(string? text, out long value)
    {
        var input = text ?? string.Empty;
        var normalized = new StringBuilder(input.Length);
        foreach (var character in input.Trim())
        {
            if (character is >= '۰' and <= '۹') normalized.Append((char)('0' + character - '۰'));
            else if (character is >= '٠' and <= '٩') normalized.Append((char)('0' + character - '٠'));
            else if (character is ',' or '٬' || char.IsWhiteSpace(character)) continue;
            else normalized.Append(character);
        }
        if (normalized.Length == 0) { value = 0; return true; }
        return long.TryParse(normalized.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
