using System.Globalization;
using System.Windows;
using TiyaPos.Services;

namespace TiyaPos;

public partial class ShiftWindow : Window
{
    private readonly ShiftService _service;
    private readonly UserSession _user;
    private long? _shiftId;
    public ShiftWindow(ShiftService service, UserSession user)
    {
        InitializeComponent();
        WindowLayoutService.ApplyFixed(this, 920, 760); _service=service;_user=user;UserText.Text=$"کاربر: {user.DisplayName} ({user.Username})";Refresh();
    }
    private static bool TryAmount(string text,out long amount)=>long.TryParse(text.Replace(",","").Replace("٬","").Trim(),NumberStyles.Integer,CultureInfo.InvariantCulture,out amount)&&amount>=0;
    private void Refresh()
    {
        _shiftId=_service.GetOpenShiftId(_user);var opened=_shiftId.HasValue;
        ShiftStatus.Text=opened?"شیفت باز است؛ فروش‌ها به این شیفت متصل می‌شوند.":"در حال حاضر شیفت بازی ندارید.";
        OpenPanel.Visibility=opened?Visibility.Collapsed:Visibility.Visible;OpenButton.Visibility=opened?Visibility.Collapsed:Visibility.Visible;
        ClosePanel.Visibility=opened?Visibility.Visible:Visibility.Collapsed;CloseButton.Visibility=opened?Visibility.Visible:Visibility.Collapsed;
        if(!opened){OpeningValue.Text=CashValue.Text=CardValue.Text=CreditValue.Text=CashInValue.Text=CashOutValue.Text=ExpectedValue.Text="";return;}
        var s=_service.GetSnapshot(_shiftId!.Value, _user);if(s is null)return;
        OpeningValue.Text=$"موجودی اولیه: {Money(s.OpeningCash)}";CashValue.Text=$"فروش نقدی: {Money(s.CashSales)}";CardValue.Text=$"کارتخوان: {Money(s.CardSales)}";CreditValue.Text=$"نسیه: {Money(s.CreditSales)}";CashInValue.Text=$"ورود وجه: {Money(s.CashIn)}";CashOutValue.Text=$"خروج وجه: {Money(s.CashOut)}";ExpectedValue.Text=Money(s.ExpectedCash)+" تومان";ActualCash.Text=s.ExpectedCash.ToString(CultureInfo.InvariantCulture);
    }
    private void Open_Click(object sender,RoutedEventArgs e){try{if(!TryAmount(OpeningCash.Text,out var amount))throw new InvalidOperationException("موجودی اولیه معتبر نیست.");_service.OpenShift(_user,amount,OpenNote.Text);Refresh();}catch(Exception ex){MessageBox.Show(ex.Message,"شروع شیفت",MessageBoxButton.OK,MessageBoxImage.Warning);}}
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_shiftId is null) return;
            if (!TryAmount(ActualCash.Text, out var amount)) throw new InvalidOperationException("مبلغ شمارش‌شده معتبر نیست.");
            var result = _service.CloseShift(_user, _shiftId.Value, amount, CloseNote.Text);
            var state = result.Difference == 0 ? "صندوق بدون اختلاف تسویه شد." : result.Difference > 0 ? "اضافه صندوق: " + Money(result.Difference) : "کسری صندوق: " + Money(-result.Difference);
            MessageBox.Show($"وجه مورد انتظار: {Money(result.ExpectedCash)} تومان\\nوجه واقعی: {Money(result.ActualCash)} تومان\\n{state}", "نتیجه تسویه", MessageBoxButton.OK, MessageBoxImage.Information);

            // Backup is optional: declining or a backup error must never undo or block shift closure.
            var backupChoice = MessageBox.Show("شیفت با موفقیت بسته شد. آیا اکنون نسخه پشتیبان تهیه شود؟",
                "پشتیبان‌گیری پس از بستن صندوق", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (backupChoice == MessageBoxResult.Yes)
            {
                try
                {
                    var backupSettings = new StoreSettingsService(App.Database).Load();
                    var backupPath = new BackupService(App.Database).CreateOnDemandBackup(_user, backupSettings.BackupDirectory);
                    MessageBox.Show("نسخه پشتیبان آماده است:\\n" + backupPath, "پشتیبان‌گیری", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception backupError)
                {
                    MessageBox.Show("صندوق بسته شده است، اما تهیه نسخه پشتیبان ناموفق بود:\\n" + backupError.Message,
                        "خطای پشتیبان‌گیری", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            Refresh();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "بستن شیفت", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void CashIn_Click(object sender,RoutedEventArgs e)=>CashMovement("cash_in");
    private void CashOut_Click(object sender,RoutedEventArgs e)=>CashMovement("cash_out");
    private void CashMovement(string type){if(_shiftId is null){MessageBox.Show("ابتدا شیفت را باز کنید.");return;}var dialog=new AmountEntryWindow(type=="cash_in"?"ثبت ورود وجه":"ثبت خروج وجه"){Owner=this};if(dialog.ShowDialog()!=true)return;try{_service.AddCashMovement(_user,_shiftId.Value,type,dialog.AmountToman,"ثبت از پنل شیفت");Refresh();}catch(Exception ex){MessageBox.Show(ex.Message);}}
    private static string Money(long v)=>v.ToString("N0",CultureInfo.GetCultureInfo("fa-IR"));
}
