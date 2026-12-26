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
            RecoveryReviewButton.Visibility = Visibility.Collapsed;
            RecoveredInvoicesButton.Visibility = Visibility.Collapsed;
        }
        else Title = "TIYA POS | مدیریت و فروش";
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

    private void RecoveredInvoices_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) { MessageBox.Show("مشاهده سوابق بازیابی فقط برای مدیر مجاز است."); return; }
        new RecoveryInvoicesWindow(App.Database, App.CurrentUser) { Owner = this }.ShowDialog();
    }

    private void RecoveryReview_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) { MessageBox.Show("تطبیق عملیات بازیابی فقط برای مدیر مجاز است."); return; }
        new ManagerRecoveryReviewWindow(new TiyaPos.Services.RecoveryCacheService(App.Database)) { Owner = this }.ShowDialog();
    }

    private void ReturnExchange_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ReturnWindow(App.Database) { Owner = this };
        dialog.ShowDialog();
    }
}
