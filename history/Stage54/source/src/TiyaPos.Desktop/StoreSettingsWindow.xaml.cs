using System.Windows;
using TiyaPos.Services;

namespace TiyaPos;

public partial class StoreSettingsWindow : Window
{
    private readonly StoreSettingsService _service;
    private readonly UserSession _user;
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
        LowStockBox.Text = s.LowStockThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CashCheck.IsChecked = s.CashEnabled; CardCheck.IsChecked = s.CardEnabled; DebtCheck.IsChecked = s.DebtEnabled;
        RevisionText.Text = $"نسخه تنظیمات: {s.Revision}  |  ساختار: {s.SchemaVersion}";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LowStockBox.Text, out var threshold)) { StatusText.Text = "آستانه موجودی باید عدد صحیح باشد."; return; }
        try
        {
            var settings = new StoreSettings(StoreNameBox.Text, ReceiptTitleBox.Text, "تومان", threshold,
                CashCheck.IsChecked == true, CardCheck.IsChecked == true, DebtCheck.IsChecked == true);
            _service.Save(settings, _user.Username, _loadedRevision);
            StatusText.Text = "تنظیمات با موفقیت ذخیره شد.";
            LoadSettings();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void Reload_Click(object sender, RoutedEventArgs e) => LoadSettings();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
