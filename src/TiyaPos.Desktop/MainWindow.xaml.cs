using System.Windows;
using TiyaPos.ViewModels;

namespace TiyaPos;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent(); WindowLayoutService.ApplyDashboard(this); System.Windows.Media.Animation.Storyboard.SetTargetProperty(_warningPulse, new PropertyPath(UIElement.OpacityProperty));
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); _warningPulse.Stop(StatusBar); StatusBar.Opacity=1; StatusBar.Visibility = Visibility.Collapsed; };
        SellerName.Text = App.CurrentUser.Username;
        var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        string PersianDigits(string value) => string.Concat(value.Select(ch => ch >= '0' && ch <= '9' ? (char)('۰' + ch - '0') : ch));
        void UpdateClock()
        {
            var pc = new System.Globalization.PersianCalendar();
            var n = DateTime.Now;
            SellerDay.Text = n.DayOfWeek switch
            {
                DayOfWeek.Saturday => "شنبه",
                DayOfWeek.Sunday => "یکشنبه",
                DayOfWeek.Monday => "دوشنبه",
                DayOfWeek.Tuesday => "سه‌شنبه",
                DayOfWeek.Wednesday => "چهارشنبه",
                DayOfWeek.Thursday => "پنجشنبه",
                _ => "جمعه"
            };
            SellerDate.Text = PersianDigits($"{pc.GetYear(n)}/{pc.GetMonth(n):00}/{pc.GetDayOfMonth(n):00}");
            SellerTime.Text = PersianDigits(n.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        }
        clock.Tick += (_, _) => UpdateClock(); UpdateClock(); clock.Start(); Closed += (_, _) => clock.Stop();

        DataContext = new SalesViewModel(App.Database);

    }

    private bool _sidebarCollapsed;
    private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        Tag = _sidebarCollapsed;
        SidebarColumn.Width = new GridLength(_sidebarCollapsed ? 72 : 108);

        foreach (var button in SidebarNavItems.Children.OfType<System.Windows.Controls.Button>())
        {
            button.Width = _sidebarCollapsed ? 50 : double.NaN;
            if (!ReferenceEquals(button, SalesNavButton))
                button.Height = _sidebarCollapsed ? 50 : 58;
        }

        SalesNavButton.Width = _sidebarCollapsed ? 50 : 88;
        SidebarBottomToggle.Width = _sidebarCollapsed ? 50 : 88;
        SidebarBottomLabel.Visibility = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        SidebarTopChevron.Text = _sidebarCollapsed ? "\uE76C" : "\uE76B";
        SidebarBottomChevron.Text = _sidebarCollapsed ? "\uE76B" : "\uE76C";
        SidebarBottomToggle.ToolTip = _sidebarCollapsed ? "باز کردن منو" : "جمع کردن منو";
    }
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private bool _discountFormatting;
    private void OpenInvoicePicker_Click(object sender, RoutedEventArgs e) => InvoicePicker.IsDropDownOpen = true;

    private void DiscountBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if(_discountFormatting || sender is not System.Windows.Controls.TextBox box) return;
        var raw=box.Text;
        if(raw.Any(ch=>!char.IsDigit(ch)&&ch!=','&&ch!='٬'&&ch!=' '&&ch!='\u200F')) return;
        int before=raw.Take(box.CaretIndex).Count(char.IsDigit);
        var digits=new string(raw.Where(char.IsDigit).Select(ch=>(char)('0'+(int)char.GetNumericValue(ch))).ToArray());
        var ascii=digits.TrimStart('0'); if(ascii.Length==0)ascii="0";
        if(!long.TryParse(ascii,out var amount))return;
        var grouped=amount.ToString("N0",System.Globalization.CultureInfo.InvariantCulture);
        var display=string.Concat(grouped.Select(ch=>ch==','?'٬':ch>='0'&&ch<='9'?(char)('۰'+ch-'0'):ch));
        if(display==raw)return;
        int pos=0,count=0; while(pos<display.Length&&count<before){if(char.IsDigit(display[pos]))count++;pos++;}
        _discountFormatting=true;try{box.SetCurrentValue(System.Windows.Controls.TextBox.TextProperty,display);box.CaretIndex=pos;box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();}finally{_discountFormatting=false;}
    }

    private readonly System.Windows.Media.Animation.Storyboard _warningPulse = new() { Children = { new System.Windows.Media.Animation.DoubleAnimation(1,0.35,TimeSpan.FromMilliseconds(500)) { AutoReverse=true, RepeatBehavior=System.Windows.Media.Animation.RepeatBehavior.Forever } } };
    private readonly System.Windows.Threading.DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private void StatusBar_TargetUpdated(object? sender, System.Windows.Data.DataTransferEventArgs e)
    {
        _statusTimer.Stop();
        _warningPulse.Stop(StatusBar); StatusBar.Opacity=1;
        if (!string.IsNullOrWhiteSpace(StatusBar.Text)) { StatusBar.Visibility = Visibility.Visible; _statusTimer.Start();
            var s=StatusBar.Text; bool warning=s.Contains("موجودی")||s.Contains("نامعتبر")||s.Contains("کافی نیست")||s.Contains("پیدا نشد");
            StatusBar.Foreground=new System.Windows.Media.SolidColorBrush(warning ? System.Windows.Media.Color.FromRgb(180,61,72) : System.Windows.Media.Color.FromRgb(63,53,57));
            if(warning){_warningPulse.Begin(StatusBar,true);try{System.Media.SystemSounds.Exclamation.Play();}catch{}}
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable) disposable.Dispose();
        _statusTimer.Stop(); base.OnClosed(e);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (!App.CurrentUser.IsManager)
        {
            Title = "TIYA POS | فروشنده";
            InventoryButton.Visibility = Visibility.Collapsed;
            WooCommerceButton.Visibility = Visibility.Collapsed;
            UserManagementButton.Visibility = Visibility.Collapsed;
            ReportsButton.Visibility = Visibility.Collapsed;
            StoreSettingsButton.Visibility = Visibility.Collapsed;
            BackupButton.Visibility = Visibility.Collapsed;
            InvoicesButton.Visibility = Visibility.Collapsed;
        }
        else Title = "TIYA POS | مدیریت و فروش";
    }




    private bool _normalizingDiscount;
    private void LegacyDiscountBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_normalizingDiscount || sender is not System.Windows.Controls.TextBox box) return;
        string ConvertDigits(string s) => string.Concat(s.Select(c => c >= '0' && c <= '9' ? (char)('۰' + c - '0') : c >= '٠' && c <= '٩' ? (char)('۰' + c - '٠') : c));
        var next = ConvertDigits(box.Text); if (next == box.Text) return;
        var pos = box.SelectionStart; _normalizingDiscount = true; box.Text = next; box.SelectionStart = Math.Min(pos, next.Length); _normalizingDiscount = false;
        box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
    }
    private void BarcodeScan_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void CategoryFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button selected || DataContext is not SalesViewModel vm) return;
        vm.SelectedCategory = selected.Tag?.ToString() ?? "همه";
        foreach (var button in CategoryTabsPanel.Children.OfType<System.Windows.Controls.Button>())
        {
            var active = ReferenceEquals(button, selected);
            button.Background = new System.Windows.Media.SolidColorBrush(active
                ? System.Windows.Media.Color.FromRgb(162, 59, 101)
                : System.Windows.Media.Color.FromRgb(244, 245, 247));
            button.Foreground = new System.Windows.Media.SolidColorBrush(active
                ? System.Windows.Media.Colors.White
                : System.Windows.Media.Color.FromRgb(75, 85, 99));
        }
    }

    private void SearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || DataContext is not SalesViewModel vm) return;
        e.Handled = true;
        if (vm.TryScanBarcode(SearchBox.Text)) { SearchBox.Clear(); try { System.Media.SystemSounds.Asterisk.Play(); } catch { } }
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
            FlowDirection = FlowDirection.LeftToRight,
            FontFamily = new System.Windows.Media.FontFamily("Vazirmatn")
        };
        var invoiceBox = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 6, 0, 12), Height = 34, Padding = new Thickness(8), FlowDirection = FlowDirection.LeftToRight, TextAlignment = System.Windows.TextAlignment.Left, HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left, ToolTip = "شماره فاکتور" };
        var reasonBox = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 6, 0, 14), Height = 78, Padding = new Thickness(8), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FlowDirection = FlowDirection.RightToLeft, TextAlignment = System.Windows.TextAlignment.Right, HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto, ToolTip = "شرح دلیل لغو الزامی است" };
        var cancelButton = new System.Windows.Controls.Button { Content = "تأیید لغو فاکتور", Width = 140, Height = 36, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancelButton, "ConfirmCancellationButton");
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
            Height = 260,
            MinHeight = 260,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            FlowDirection = FlowDirection.LeftToRight,
            FontFamily = new System.Windows.Media.FontFamily("Vazirmatn")
        };
        var invoiceBox = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 8, 0, 12), Height = 36, Padding = new Thickness(8), FlowDirection = FlowDirection.LeftToRight, TextAlignment = System.Windows.TextAlignment.Left, HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left, ToolTip = "شماره فاکتور ثبت‌شده" };
        var printButton = new System.Windows.Controls.Button { Content = "چاپ رسید", Width = 130, Height = 42, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Center };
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

    private void WooCommerce_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) return;
        new WooCommerceCatalogWindow { Owner = this }.ShowDialog();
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

    private void Invoices_Click(object sender, RoutedEventArgs e)
    {
        if (!App.CurrentUser.IsManager) { MessageBox.Show("دسترسی به مرکز فاکتورها فقط برای مدیر مجاز است."); return; }
        new InvoiceManagementWindow(App.Database, App.CurrentUser) { Owner = this }.ShowDialog();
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
public sealed class PlusVisibilityConverter : System.Windows.Data.IValueConverter { public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => Equals(value, "+") ? Visibility.Visible : Visibility.Collapsed; public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => System.Windows.Data.Binding.DoNothing; }
public sealed class EmptyVisibilityConverter : System.Windows.Data.IValueConverter { public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible; public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => System.Windows.Data.Binding.DoNothing; }