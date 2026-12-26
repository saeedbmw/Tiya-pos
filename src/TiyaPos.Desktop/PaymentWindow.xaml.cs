using System.Globalization;
using System.Text;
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
        if (total < 0) throw new ArgumentOutOfRangeException(nameof(total));
        InitializeComponent();
        _total = total;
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

    private static bool TryParse(TextBox box, out long value)
    {
        var normalized = new StringBuilder(box.Text.Length);
        foreach (var character in box.Text.Trim())
        {
            if (character is >= '۰' and <= '۹') normalized.Append((char)('0' + character - '۰'));
            else if (character is >= '٠' and <= '٩') normalized.Append((char)('0' + character - '٠'));
            else if (character is ',' or '٬' || char.IsWhiteSpace(character)) continue;
            else normalized.Append(character);
        }
        if (normalized.Length == 0) { value = 0; return true; }
        return long.TryParse(normalized.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private void UpdateAllocated()
    {
        if (!TryParse(CashAmount, out var cash) || !TryParse(CardAmount, out var card) || !TryParse(CreditAmount, out var credit))
        {
            AllocatedText.Text = "مبلغ نامعتبر";
            return;
        }
        try { AllocatedText.Text = $"{Money(checked(checked(cash + card) + credit))} تومان"; }
        catch (OverflowException) { AllocatedText.Text = "مجموع مبالغ بیش از حد مجاز است"; }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParse(CashAmount, out var cash) || !TryParse(CardAmount, out var card) || !TryParse(CreditAmount, out var credit))
        {
            MessageBox.Show("مبلغ هر روش پرداخت باید یک عدد صحیح نامنفی باشد.", "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        long sum = 0;
        foreach (var amount in new[] { cash, card, credit })
        {
            if (amount > _total - sum)
            {
                MessageBox.Show("مجموع روش‌های پرداخت نمی‌تواند از مبلغ فاکتور بیشتر باشد.", "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            sum += amount;
        }
        if (sum != _total)
        {
            MessageBox.Show($"مجموع روش‌های پرداخت باید دقیقاً برابر مبلغ فاکتور باشد.\\nاختلاف: {Money(_total - sum)} تومان", "کنترل پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var values = new[]
        {
            new PaymentAllocation("نقدی", cash),
            new PaymentAllocation("کارتخوان", card),
            new PaymentAllocation("نسیه", credit)
        }.Where(x => x.AmountToman > 0).ToList();
        if (values.Count == 0) return;
        Allocations = values;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private static string Money(long value) => value.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));
}
