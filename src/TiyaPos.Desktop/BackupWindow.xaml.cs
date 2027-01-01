using Microsoft.Win32;
using System.IO;
using System.Globalization;
using System.Windows;
using TiyaPos.Services;

namespace TiyaPos;

public partial class BackupWindow : Window
{
    private readonly BackupService _service;
    private readonly UserSession _actor;
    public BackupWindow(BackupService service, UserSession actor)
    {
        InitializeComponent(); WindowLayoutService.ApplyFixed(this, 1040, 760); _service = service; _actor = actor; FolderText.Text = "پوشه پشتیبان: " + GetBackupDirectory(); RefreshList();
    }
    private void RefreshList()
    {
        var calendar = new PersianCalendar();
        var rows = _service.ListBackups(_actor, GetBackupDirectory()).Select(x => new BackupRow(Path.GetFileName(x.Path), x.Path,
            $"{calendar.GetYear(x.CreatedAt):0000}/{calendar.GetMonth(x.CreatedAt):00}/{calendar.GetDayOfMonth(x.CreatedAt):00} {x.CreatedAt:HH:mm:ss}",
            Math.Round(x.SizeBytes / 1024d / 1024d, 2), x.IsAutomatic ? "خودکار" : "دستی")).ToList();
        BackupGrid.ItemsSource = rows; StatusText.Text = $"تعداد نسخه‌های موجود: {rows.Count}  |  نگهداری خودکار: ۳۰ نسخه اخیر";
    }
    private void ManualBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "TIYA POS Database Backup (*.db)|*.db", FileName = BackupService.CreateManualBackupFileName(), InitialDirectory = GetBackupDirectory() };
        if (dialog.ShowDialog(this) != true) return;
        try { var path = _service.CreateBackup(dialog.FileName, _actor); MessageBox.Show("نسخه پشتیبان با موفقیت ایجاد شد:\n" + path, "پشتیبان‌گیری", MessageBoxButton.OK, MessageBoxImage.Information); RefreshList(); }
        catch (Exception ex) { MessageBox.Show("تهیه پشتیبان ناموفق بود:\n" + ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        var row = BackupGrid.SelectedItem as BackupRow;
        string? path = row?.Path;
        if (path is null)
        {
            var dialog = new OpenFileDialog { Filter = "TIYA POS Database Backup (*.db)|*.db", InitialDirectory = _service.DefaultBackupDirectory };
            if (dialog.ShowDialog(this) != true) return; path = dialog.FileName;
        }
        var confirm = MessageBox.Show("تمام اطلاعات فعلی با اطلاعات نسخه انتخاب‌شده جایگزین می‌شود. پیش از بازیابی، نسخه اضطراری از پایگاه داده فعلی ساخته خواهد شد.\n\nآیا ادامه می‌دهید؟", "تأیید بازیابی", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        try { _service.Restore(path, _actor); MessageBox.Show("بازیابی و بررسی سلامت پایگاه داده انجام شد. برای بارگذاری کامل اطلاعات، نرم‌افزار را ببندید و دوباره اجرا کنید.", "بازیابی موفق", MessageBoxButton.OK, MessageBoxImage.Information); RefreshList(); }
        catch (Exception ex) { MessageBox.Show("بازیابی انجام نشد:\n" + ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    private string GetBackupDirectory() { var settings = new StoreSettingsService(App.Database).Load(); return string.IsNullOrWhiteSpace(settings.BackupDirectory) ? _service.DefaultBackupDirectory : settings.BackupDirectory; }
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshList();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private sealed record BackupRow(string FileName, string Path, string CreatedAt, double SizeMb, string TypeLabel);
}
