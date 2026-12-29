using System.Windows;
using TiyaPos.ViewModels;

namespace TiyaPos;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new SalesViewModel(App.Database);
        ProfileLabel.Text = $"بوتیک وحید  •  {App.Features.DisplayName}";
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable) disposable.Dispose();
        base.OnClosed(e);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (!App.CurrentUser.IsManager)
        {
            Title = "TIYA POS | فروشنده";
            InventoryButton.Visibility = Visibility.Collapsed;
            UserManagementButton.Visibility = Visibility.Collapsed;
            ReportsButton.Visibility = Visibility.Collapsed;
            StoreSettingsButton.Visibility = Visibility.Collapsed;
            BackupButton.Visibility = Visibility.Collapsed;
        }
        else Title = "TIYA POS | مدیریت و فروش";
    }



    private void CancelInvoice_Click(object sender, RoutedEventArgs e)
    {
        var prompt = new Window
        {
            Title = "لغو فاکتور",
            Width = 460,
            Height = 300,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            FlowDirection = FlowDirection.RightToLeft,
            FontFamily = new System.Windows.Media.FontFamily("Vazirmatn")
        };
        var invoiceBox = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 6, 0, 12), Height = 34, Padding = new Thickness(8), ToolTip = "شماره فاکتور" };
        var reasonBox = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 6, 0, 14), Height = 78, Padding = new Thickness(8), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto, ToolTip = "شرح دلیل لغو الزامی است" };
        var cancelButton = new System.Windows.Controls.Button { Content = "تأیید لغو فاکتور", Width = 140, Height = 36, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Left };
        cancelButton.Click += (_, _) => prompt.DialogResult = true;
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "شماره فاکتور:" });
        panel.Children.Add(invoiceBox);
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "دلیل لغو (اجباری):" });
        panel.Children.Add(reasonBox);
        panel.Children.Add(cancelButton);
        prompt.Content = panel;
        prompt.Loaded += (_, _) => invoiceBox.Focus();
        if (prompt.ShowDialog() != true) return;
        try
        {
            var invoice = new TiyaPos.Services.SalesService(App.Database)
                .CancelInvoice(invoiceBox.Text, App.CurrentUser, reasonBox.Text);
            MessageBox.Show($"فاکتور {invoice} لغو شد. موجودی اقلام بازگشت داده شد. هماهنگی بازپرداخت وجه خارج از نرم‌افزار انجام می‌شود.",
                "لغو فاکتور", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "لغو فاکتور ناموفق", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void PrintReceiptAgain_Click(object sender, RoutedEventArgs e)
    {
        var prompt = new Window
        {
            Title = "چاپ مجدد رسید",
            Width = 430,
            Height = 175,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            FlowDirection = FlowDirection.RightToLeft,
            FontFamily = new System.Windows.Media.FontFamily("Vazirmatn")
        };
        var invoiceBox = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 8, 0, 12), Height = 36, Padding = new Thickness(8), ToolTip = "شماره فاکتور ثبت‌شده" };
        var printButton = new System.Windows.Controls.Button { Content = "چاپ رسید", Width = 110, Height = 34, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Left };
        printButton.Click += (_, _) => prompt.DialogResult = true;
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "شماره فاکتور ثبت‌شده را وارد کنید:" });
        panel.Children.Add(invoiceBox);
        panel.Children.Add(printButton);
        prompt.Content = panel;
        prompt.Loaded += (_, _) => invoiceBox.Focus();
        if (prompt.ShowDialog() != true) return;
        try
        {
            new TiyaPos.Services.ReceiptPrintingService(App.Database).PrintReceipt(invoiceBox.Text, App.CurrentUser.Username);
            MessageBox.Show("رسید برای چاپگر انتخاب‌شده ارسال شد.", "چاپ رسید", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "چاپ رسید ناموفق", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void StoreSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) { MessageBox.Show("تنظیمات فقط برای مدیر مجاز است."); return; }
        new StoreSettingsWindow(new TiyaPos.Services.StoreSettingsService(App.Database), App.CurrentUser) { Owner = this }.ShowDialog();
    }

    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) { MessageBox.Show("پشتیبان‌گیری و بازیابی فقط برای مدیر مجاز است."); return; }
        new BackupWindow(new TiyaPos.Services.BackupService(App.Database), App.CurrentUser) { Owner = this }.ShowDialog();
    }

    private void Reports_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) { MessageBox.Show("گزارش‌های مالی فقط برای مدیر مجاز است."); return; }
        new ReportsWindow(App.Database, App.CurrentUser) { Owner = this }.ShowDialog();
    }

    private void Shift_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ShiftWindow(new TiyaPos.Services.ShiftService(App.Database), App.CurrentUser) { Owner = this };
        dialog.ShowDialog();
    }

    private void Users_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) { MessageBox.Show("دسترسی مدیر لازم است."); return; }
        new UserManagementWindow(App.Auth, App.CurrentUser) { Owner = this }.ShowDialog();
    }

    private void Inventory_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) { MessageBox.Show("دسترسی مدیر لازم است."); return; }
        var dialog = new InventoryWindow(App.Database) { Owner = this };
        dialog.ShowDialog();
    }

}
