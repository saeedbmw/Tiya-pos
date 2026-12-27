using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TiyaPos.Services;

namespace TiyaPos;

public sealed record PaymentAllocation(string Method, long AmountToman, string? ProviderKey = null);

public partial class PaymentWindow : Window
{
    private sealed record PaymentEntry(string Method, string? ProviderKey, TextBox AmountBox);
    private readonly long _total;
    private readonly List<PaymentEntry> _entries = [];
    public IReadOnlyList<PaymentAllocation> Allocations { get; private set; } = [];

    public PaymentWindow(long total, StoreSettings settings)
    {
        InitializeComponent();
        _total = total;
        TotalText.Text = $"مبلغ قابل پرداخت: {Money(total)} تومان";
        var options = new List<(string Method, string? ProviderKey)>();
        if (settings.CashEnabled) options.Add(("نقدی", null));
        if (settings.CardEnabled) options.Add(("کارتخوان", null));
        if (settings.DebtEnabled) options.Add(("نسیه", null));
        foreach (var provider in settings.CreditPaymentMethods.Where(x => x.Enabled).OrderBy(x => x.SortOrder))
            options.Add((provider.Name, provider.Key));

        if (options.Count == 0)
        {
            HintText.Text = "هیچ روش پرداخت فعالی وجود ندارد؛ مدیر باید تنظیمات پرداخت را بررسی کند.";
            return;
        }

        for (var index = 0; index < options.Count; index++)
        {
            var option = options[index];
            var displayName = option.ProviderKey is null && option.Method == "نسیه" ? "نسیه مشتری" : option.Method;
            var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            var label = new TextBlock
            {
                Text = option.ProviderKey is null ? $"{displayName} (تومان)" : $"{displayName} (اعتباری، تومان)",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(65, 58, 57))
            };
            var amount = new TextBox
            {
                Height = 36,
                Margin = new Thickness(4),
                Padding = new Thickness(8, 4, 8, 4),
                VerticalContentAlignment = VerticalAlignment.Center,
                Text = index == 0 ? total.ToString(CultureInfo.InvariantCulture) : "0"
            };
            Grid.SetColumn(amount, 1);
            row.Children.Add(label);
            row.Children.Add(amount);
            PaymentOptionsPanel.Children.Add(row);
            _entries.Add(new PaymentEntry(option.Method, option.ProviderKey, amount));
            amount.TextChanged += (_, _) => UpdateAllocated();
        }
        HintText.Text = "مبلغ فاکتور را می‌توانید بین هر تعداد روش فعال تقسیم کنید. ثبت کارتخوان و روش‌های اعتباری در این نسخه دستی است و به معنی تأیید خودکار دستگاه یا سرویس پرداخت نیست.";
        UpdateAllocated();
    }

    private static long Parse(TextBox box) =>
        long.TryParse(box.Text.Replace(",", "").Replace("٬", "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : 0;

    private void UpdateAllocated()
    {
        long sum = 0;
        foreach (var entry in _entries) sum = checked(sum + Parse(entry.AmountBox));
        AllocatedText.Text = $"{Money(sum)} تومان";
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var values = _entries
            .Select(x => new PaymentAllocation(x.Method, Parse(x.AmountBox), x.ProviderKey))
            .Where(x => x.AmountToman > 0).ToList();
        var sum = values.Sum(x => x.AmountToman);
        if (sum != _total)
        {
            MessageBox.Show($"مجموع روش‌های پرداخت باید دقیقاً برابر مبلغ فاکتور باشد.\nاختلاف: {Money(Math.Abs(_total - sum))} تومان",
                "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (values.Count == 0) return;
        Allocations = values;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private static string Money(long value) => value.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));
}