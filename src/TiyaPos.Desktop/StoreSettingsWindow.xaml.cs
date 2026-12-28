using System.Windows;
using TiyaPos.Services;

namespace TiyaPos;

public partial class StoreSettingsWindow : Window
{
    private readonly StoreSettingsService _service;
    private readonly UserSession _user;
    private readonly List<CreditPaymentMethod> _creditMethods = [];
    private long _loadedRevision;

    public StoreSettingsWindow(StoreSettingsService service, UserSession user)
    {
        InitializeComponent();
        _service = service; _user = user;
        if (!_user.IsManager) { MessageBox.Show("تنظیمات فقط برای مدیر مجاز است."); Close(); return; }
        LoadSettings();
    }

    private void LoadSettings()
    {
        var s = _service.Load();
        _loadedRevision = s.Revision;
        StoreNameBox.Text = s.StoreName; ReceiptTitleBox.Text = s.ReceiptTitle;
        InvoicePaperSizeCombo.SelectedValue = s.InvoicePaperSize;
        LowStockBox.Text = s.LowStockThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CashCheck.IsChecked = s.CashEnabled; CardCheck.IsChecked = s.CardEnabled; DebtCheck.IsChecked = s.DebtEnabled;
        _creditMethods.Clear();
        _creditMethods.AddRange(s.CreditPaymentMethods.OrderBy(x => x.SortOrder));
        RefreshCreditMethods();
        RevisionText.Text = $"نسخه تنظیمات: {s.Revision}  |  ساختار: {s.SchemaVersion}";
    }

    private void RefreshCreditMethods(int selectedIndex = -1)
    {
        for (var i = 0; i < _creditMethods.Count; i++)
            _creditMethods[i] = _creditMethods[i] with { SortOrder = i };
        CreditMethodsList.ItemsSource = null;
        CreditMethodsList.ItemsSource = _creditMethods.Select(x => $"{x.Name}  |  {(x.Enabled ? "فعال" : "غیرفعال")}").ToArray();
        if (_creditMethods.Count > 0)
            CreditMethodsList.SelectedIndex = Math.Clamp(selectedIndex < 0 ? 0 : selectedIndex, 0, _creditMethods.Count - 1);
    }

    private void AddCreditMethod_Click(object sender, RoutedEventArgs e)
    {
        var name = CreditMethodNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 60 || name.Any(char.IsControl))
        { StatusText.Text = "نام روش اعتباری باید بین ۱ تا ۶۰ نویسه باشد."; return; }
        if (_creditMethods.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
        { StatusText.Text = "این روش قبلاً اضافه شده است."; return; }
        var key = "credit-" + Guid.NewGuid().ToString("N");
        _creditMethods.Add(new CreditPaymentMethod(key, name, true, _creditMethods.Count));
        CreditMethodNameBox.Clear();
        RefreshCreditMethods(_creditMethods.Count - 1);
        StatusText.Text = "روش اعتباری اضافه شد؛ برای ثبت نهایی تنظیمات را ذخیره کنید.";
    }

    private int SelectedCreditIndex => CreditMethodsList.SelectedIndex;

    private void RenameCreditMethod_Click(object sender, RoutedEventArgs e)
    {
        var index = SelectedCreditIndex; var name = CreditMethodNameBox.Text.Trim();
        if (index < 0 || index >= _creditMethods.Count) { StatusText.Text = "ابتدا یک روش را انتخاب کنید."; return; }
        if (string.IsNullOrWhiteSpace(name) || name.Length > 60 || name.Any(char.IsControl))
        { StatusText.Text = "نام روش اعتباری معتبر نیست."; return; }
        if (_creditMethods.Where((_, i) => i != index).Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
        { StatusText.Text = "این نام برای روش دیگری استفاده شده است."; return; }
        _creditMethods[index] = _creditMethods[index] with { Name = name };
        CreditMethodNameBox.Clear(); RefreshCreditMethods(index);
        StatusText.Text = "نام روش تغییر کرد؛ برای ثبت نهایی ذخیره کنید.";
    }

    private void ToggleCreditMethod_Click(object sender, RoutedEventArgs e)
    {
        var index = SelectedCreditIndex;
        if (index < 0 || index >= _creditMethods.Count) { StatusText.Text = "ابتدا یک روش را انتخاب کنید."; return; }
        _creditMethods[index] = _creditMethods[index] with { Enabled = !_creditMethods[index].Enabled };
        RefreshCreditMethods(index);
        StatusText.Text = "وضعیت روش تغییر کرد؛ برای ثبت نهایی ذخیره کنید.";
    }

    private void MoveCreditMethodUp_Click(object sender, RoutedEventArgs e) => MoveCreditMethod(-1);
    private void MoveCreditMethodDown_Click(object sender, RoutedEventArgs e) => MoveCreditMethod(1);
    private void MoveCreditMethod(int direction)
    {
        var index = SelectedCreditIndex; var target = index + direction;
        if (index < 0 || target < 0 || target >= _creditMethods.Count) return;
        (_creditMethods[index], _creditMethods[target]) = (_creditMethods[target], _creditMethods[index]);
        RefreshCreditMethods(target);
    }

    private void RemoveCreditMethod_Click(object sender, RoutedEventArgs e)
    {
        var index = SelectedCreditIndex;
        if (index < 0 || index >= _creditMethods.Count) { StatusText.Text = "ابتدا یک روش را انتخاب کنید."; return; }
        _creditMethods.RemoveAt(index); RefreshCreditMethods(Math.Min(index, _creditMethods.Count - 1));
        StatusText.Text = "روش از فهرست فعال/قابل انتخاب حذف شد؛ سوابق پرداخت‌های قبلی حفظ می‌شوند.";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LowStockBox.Text, out var threshold)) { StatusText.Text = "آستانه موجودی باید عدد صحیح باشد."; return; }
        try
        {
            var settings = new StoreSettings(StoreNameBox.Text, ReceiptTitleBox.Text, "تومان", threshold,
                CashCheck.IsChecked == true, CardCheck.IsChecked == true, DebtCheck.IsChecked == true)
            { CreditPaymentMethods = _creditMethods.ToArray(), InvoicePaperSize = InvoicePaperSizeCombo.SelectedValue?.ToString() ?? "A4" };
            _service.Save(settings, _user.Username, _loadedRevision);
            StatusText.Text = "تنظیمات با موفقیت ذخیره شد.";
            LoadSettings();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => LoadSettings();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}