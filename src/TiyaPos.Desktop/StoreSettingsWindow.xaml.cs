using System.Windows;
using Microsoft.Win32;
using System.IO;
using System.Drawing.Printing;
using TiyaPos.Services;

namespace TiyaPos;

public partial class StoreSettingsWindow : Window
{
    private readonly StoreSettingsService _service;
    private readonly PaymentMethodService _paymentMethods;
    private readonly UserSession _user;
    private long _loadedRevision;

    public StoreSettingsWindow(StoreSettingsService service, UserSession user)
    {
        InitializeComponent();
        WindowLayoutService.ApplyFixed(this, 1040, 900); Loaded += (_, _) => { if (Content is System.Windows.Controls.Grid g && g.Children.OfType<System.Windows.Controls.StackPanel>().FirstOrDefault() is { } header) header.Children.Add(new System.Windows.Controls.TextBlock { Text = "پایگاه محلی فعال", Foreground = System.Windows.Media.Brushes.SeaGreen, Margin = new Thickness(0,0,0,8) }); };
        _service = service; _paymentMethods = new PaymentMethodService(App.Database); _user = user;
        if (!_user.IsManager) { MessageBox.Show("تنظیمات فقط برای مدیر مجاز است."); Close(); return; }
        foreach (string printer in PrinterSettings.InstalledPrinters) ReceiptPrinterBox.Items.Add(printer);
        LoadSettings();
    }

    private void LoadSettings()
    {
        var s = _service.Load();
        _loadedRevision = s.Revision;
        StoreNameBox.Text = s.StoreName; ReceiptTitleBox.Text = s.ReceiptTitle;
        LowStockBox.Text = s.LowStockThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ReceiptPrinterBox.Text = s.ReceiptPrinterName;
        ReceiptPaperWidthBox.SelectedIndex = s.ReceiptPaperWidthMm == 58 ? 0 : 1;
        BackupScheduleEnabledBox.IsChecked = s.BackupScheduleEnabled;
        BackupFrequencyBox.SelectedIndex = s.BackupFrequency switch { "weekly" => 1, "monthly" => 2, _ => 0 };
        BackupDirectoryBox.Text = s.BackupDirectory;
        PaymentMethodsGrid.ItemsSource = _paymentMethods.GetAll();
        RevisionText.Text = $"نسخه تنظیمات: {s.Revision}  |  ساختار: {s.SchemaVersion}";
    }

    private PaymentMethod? SelectedMethod => PaymentMethodsGrid.SelectedItem as PaymentMethod;

    private void AddPaymentMethod_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var added = _paymentMethods.AddProviderCreditMethod(NewPaymentMethodBox.Text, _user);
            NewPaymentMethodBox.Clear(); LoadSettings();
            PaymentMethodsGrid.SelectedItem = _paymentMethods.GetAll().Single(x => x.MethodId == added.MethodId);
            StatusText.Text = $"روش «{added.Title}» اضافه شد.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void RenamePaymentMethod_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMethod is not { } selected) { StatusText.Text = "ابتدا یک روش پرداخت را انتخاب کنید."; return; }
        try { _paymentMethods.Rename(selected.MethodId, RenamePaymentMethodBox.Text, _user); LoadSettings(); StatusText.Text = "عنوان روش پرداخت تغییر کرد؛ سوابق قبلی محفوظ ماندند."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void TogglePaymentMethod_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMethod is not { } selected) { StatusText.Text = "ابتدا یک روش پرداخت را انتخاب کنید."; return; }
        try { _paymentMethods.SetActive(selected.MethodId, !selected.IsActive, _user); LoadSettings(); StatusText.Text = "وضعیت روش پرداخت تغییر کرد."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void MovePaymentMethodUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void MovePaymentMethodDown_Click(object sender, RoutedEventArgs e) => MoveSelected(1);
    private void MoveSelected(int direction)
    {
        if (SelectedMethod is not { } selected) { StatusText.Text = "ابتدا یک روش پرداخت را انتخاب کنید."; return; }
        try { _paymentMethods.Move(selected.MethodId, direction, _user); LoadSettings(); StatusText.Text = "ترتیب نمایش روش‌ها به‌روزرسانی شد."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LowStockBox.Text, out var threshold)) { StatusText.Text = "آستانه موجودی باید عدد صحیح باشد."; return; }
        try
        {
            // Preserve the existing legacy payment toggles; dynamic methods are managed separately.
            // Replacing these values with hard-coded true would silently re-enable options on every save.
            var current = _service.Load();
            var settings = new StoreSettings(
                StoreNameBox.Text, ReceiptTitleBox.Text, "تومان", threshold,
                current.CashEnabled, current.CardEnabled, current.DebtEnabled, 2, 0, ReceiptPrinterBox.Text.Trim(),
                (ReceiptPaperWidthBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag is string width && int.TryParse(width, out var parsedWidth) ? parsedWidth : 80,
                BackupScheduleEnabledBox.IsChecked == true,
                (BackupFrequencyBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? "daily",
                BackupDirectoryBox.Text.Trim());
            _service.Save(settings, _user, _loadedRevision);
            StatusText.Text = "تنظیمات با موفقیت ذخیره شد.";
            LoadSettings();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void BrowseBackupDirectory_Click(object sender, RoutedEventArgs e)
    {
        var initial = Directory.Exists(BackupDirectoryBox.Text) ? BackupDirectoryBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var dialog = new OpenFolderDialog { Title = "انتخاب پوشه پشتیبان", InitialDirectory = initial };
        if (dialog.ShowDialog(this) == true) BackupDirectoryBox.Text = dialog.FolderName;
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => LoadSettings();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}