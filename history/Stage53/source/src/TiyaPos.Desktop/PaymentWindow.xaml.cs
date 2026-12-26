using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace TiyaPos;

public sealed record PaymentAllocation(string Method, long AmountToman);

public partial class PaymentWindow : Window
{
    private readonly long _total;
    public IReadOnlyList<PaymentAllocation> Allocations { get; private set; } = [];
    public PaymentWindow(long total, TiyaPos.Services.StoreSettings settings)
    {
        InitializeComponent(); _total = total;
        CashAmount.Visibility = CashLabel.Visibility = settings.CashEnabled ? Visibility.Visible : Visibility.Collapsed;
        CardAmount.Visibility = CardLabel.Visibility = settings.CardEnabled ? Visibility.Visible : Visibility.Collapsed;
        CreditAmount.Visibility = CreditLabel.Visibility = settings.DebtEnabled ? Visibility.Visible : Visibility.Collapsed;
        var firstEnabled = settings.CashEnabled ? "cash" : settings.CardEnabled ? "card" : "credit";
        CashAmount.Text = firstEnabled == "cash" ? total.ToString(CultureInfo.InvariantCulture) : "0";
        CardAmount.Text = firstEnabled == "card" ? total.ToString(CultureInfo.InvariantCulture) : "0";
        CreditAmount.Text = firstEnabled == "credit" ? total.ToString(CultureInfo.InvariantCulture) : "0";
        TotalText.Text = $"مبلغ قابل پرداخت: {Money(total)} تومان";
        CashAmount.TextChanged += (_, _) => UpdateAllocated();
        CardAmount.TextChanged += (_, _) => UpdateAllocated();
        CreditAmount.TextChanged += (_, _) => UpdateAllocated();
        HintText.Text = "مبالغ را می‌توانید بین حداکثر سه روش تقسیم کنید. ثبت کارتخوان در این نسخه ثبت دستی است و به معنی تأیید خودکار تراکنش دستگاه نیست.";
        UpdateAllocated();
    }
    private static long Parse(TextBox box) => long.TryParse(box.Text.Replace(",", "").Replace("٬", "").Trim(), out var value) && value >= 0 ? value : 0;
    private void UpdateAllocated() => AllocatedText.Text = $"{Money(Parse(CashAmount)+Parse(CardAmount)+Parse(CreditAmount))} تومان";
    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var values = new[] { new PaymentAllocation("نقدی", Parse(CashAmount)), new PaymentAllocation("کارتخوان", Parse(CardAmount)), new PaymentAllocation("نسیه", Parse(CreditAmount)) }.Where(x => x.AmountToman > 0).ToList();
        var sum = values.Sum(x => x.AmountToman);
        if (sum != _total) { MessageBox.Show($"مجموع روش‌های پرداخت باید دقیقاً برابر مبلغ فاکتور باشد.\nاختلاف: {Money(Math.Abs(_total-sum))} تومان", "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (values.Count == 0 || values.Count > 3) return;
        Allocations = values; DialogResult = true;
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private static string Money(long value) => value.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));
}
