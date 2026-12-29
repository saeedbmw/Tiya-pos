using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using TiyaPos.Services;

namespace TiyaPos;

public sealed record PaymentAllocation(string Method, long AmountToman, string? MethodId = null);

public partial class PaymentWindow : Window
{
    private readonly long _total;
    private readonly List<(PaymentMethod Method, TextBox Amount)> _rows = [];
    public IReadOnlyList<PaymentAllocation> Allocations { get; private set; } = [];

    public PaymentWindow(long total, PosDatabase database)
    {
        InitializeComponent();
        _total = total;
        var methods = new PaymentMethodService(database).GetActive();
        if (methods.Count == 0) throw new InvalidOperationException("هیچ روش پرداخت فعالی تعریف نشده است؛ مدیر باید حداقل یک روش را فعال کند.");
        TotalText.Text = $"مبلغ قابل پرداخت: {Money(total)} تومان";
        foreach (var method in methods)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            var label = new TextBlock { Text = method.Title, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var amount = new TextBox { Margin = new Thickness(4), Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center, Text = _rows.Count == 0 ? total.ToString(CultureInfo.InvariantCulture) : "0" };
            Grid.SetColumn(amount, 1); row.Children.Add(label); row.Children.Add(amount);
            PaymentRows.Children.Add(row);
            _rows.Add((method, amount));
            amount.TextChanged += (_, _) => UpdateAllocated();
        }
        HintText.Text = "مبلغ فاکتور را می‌توانید بین هر تعداد روش فعال تقسیم کنید. روش‌های اعتباری ارائه‌دهنده در این نسخه به‌صورت دستی ثبت می‌شوند و ثبت آن‌ها به معنی تأیید یا تسویه خودکار ارائه‌دهنده نیست.";
        UpdateAllocated();
    }

    internal static bool TryParseAmount(string? input, out long amount)
    {
        amount = 0;
        if (string.IsNullOrWhiteSpace(input)) return true;

        var value = input.Trim();
        var hasAsciiSeparator = value.Contains(',');
        var hasArabicSeparator = value.Contains('\u066C');
        if (hasAsciiSeparator && hasArabicSeparator) return false;

        var separator = hasAsciiSeparator ? ',' : hasArabicSeparator ? '\u066C' : '\0';
        var groups = separator == '\0' ? new[] { value } : value.Split(separator);
        if (groups.Length > 1 && (groups[0].Length is < 1 or > 3 ||
            groups.Skip(1).Any(group => group.Length != 3))) return false;

        var digits = new List<char>(value.Length);
        foreach (var group in groups)
        foreach (var source in group)
        {
            var digit = source switch
            {
                >= '\u06F0' and <= '\u06F9' => (char)('0' + source - '\u06F0'),
                >= '\u0660' and <= '\u0669' => (char)('0' + source - '\u0660'),
                _ => source
            };
            if (digit is < '0' or > '9') return false;
            digits.Add(digit);
        }

        return digits.Count > 0 &&
            long.TryParse(new string(digits.ToArray()), NumberStyles.None, CultureInfo.InvariantCulture, out amount);
    }

    internal static bool TrySumAmounts(IEnumerable<long> amounts, out long total)
    {
        total = 0;
        try
        {
            foreach (var amount in amounts) total = checked(total + amount);
            return true;
        }
        catch (OverflowException)
        {
            total = 0;
            return false;
        }
    }

    private void UpdateAllocated()
    {
        var amounts = new List<long>(_rows.Count);
        foreach (var row in _rows)
        {
            if (!TryParseAmount(row.Amount.Text, out var amount))
            {
                AllocatedText.Text = "مبلغ نامعتبر";
                return;
            }
            amounts.Add(amount);
        }
        if (!TrySumAmounts(amounts, out var total))
        {
            AllocatedText.Text = "مجموع مبالغ خارج از محدوده مجاز";
            return;
        }
        AllocatedText.Text = $"{Money(total)} تومان";
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var values = new List<PaymentAllocation>();
        foreach (var row in _rows)
        {
            if (!TryParseAmount(row.Amount.Text, out var amount))
            {
                MessageBox.Show("مبلغ واردشده معتبر نیست. فقط عدد صحیح و جداکننده هزارگان مجاز است.",
                    "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
                row.Amount.Focus();
                return;
            }
            if (amount > 0) values.Add(new PaymentAllocation(row.Method.Title, amount, row.Method.MethodId));
        }
        if (!TrySumAmounts(values.Select(x => x.AmountToman), out var sum))
        {
            MessageBox.Show("مجموع مبالغ از محدوده مجاز بیشتر است.", "کنترل پرداخت",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (sum != _total)
        {
            MessageBox.Show($"مجموع روش‌های پرداخت باید دقیقاً برابر مبلغ فاکتور باشد.\nاختلاف: {Money(Math.Abs(_total - sum))} تومان",
                "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (values.Count == 0 && _total != 0) return;
        Allocations = values;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private static string Money(long value) => value.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));
}
