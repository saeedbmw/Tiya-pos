using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using TiyaPos.Services;

namespace TiyaPos;

public partial class ReportsWindow : Window
{
    private readonly ReportsService _reports;
    private readonly UserSession _actor;
    public ReportsWindow(PosDatabase database, UserSession actor)
    {
        InitializeComponent();
        WindowLayoutService.ApplyFixed(this, 1320, 820); _reports=new ReportsService(database); _actor=actor;
        var today=DateTime.Today; _from=today.AddDays(-29); _to=today; UpdateDateLabels();
        RefreshData();
    }
    private DateTime _from, _to;
    private static readonly PersianCalendar Pc = new();
    private static string PersianDigits(string value)=>string.Concat(value.Select(ch=>ch >= '0' && ch <= '9' ? (char)('۰' + ch - '0') : ch));
    private static string Persian(DateTime d) => PersianDigits($"{Pc.GetYear(d):0000}/{Pc.GetMonth(d):00}/{Pc.GetDayOfMonth(d):00}");
    private void UpdateDateLabels(){FromDate.Content=Persian(_from);ToDate.Content=Persian(_to);}
    private void PersianDate_Click(object sender,RoutedEventArgs e)
    {
        bool from=ReferenceEquals(sender,FromDate); var current=from?_from:_to;
        int year=Pc.GetYear(current),month=Pc.GetMonth(current);
        var win=new Window{Title="تقویم شمسی",Width=350,Height=410,ResizeMode=ResizeMode.NoResize,Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner,FlowDirection=FlowDirection.LeftToRight};
        var panel=new DockPanel{Margin=new Thickness(12)}; var nav=new Grid{Margin=new Thickness(0,0,0,8)};nav.ColumnDefinitions.Add(new ColumnDefinition());nav.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(140)});nav.ColumnDefinitions.Add(new ColumnDefinition());
        var prev=new Button{Content="‹"};var next=new Button{Content="›"};var title=new TextBlock{HorizontalAlignment=HorizontalAlignment.Center,FontWeight=FontWeights.Bold};Grid.SetColumn(title,1);Grid.SetColumn(next,2);nav.Children.Add(prev);nav.Children.Add(title);nav.Children.Add(next);DockPanel.SetDock(nav,Dock.Top);panel.Children.Add(nav);
        var days=new UniformGrid{Columns=7};panel.Children.Add(days);
        void Render(){days.Children.Clear();title.Text=PersianDigits($"{year:0000}/{month:00}");foreach(var d in new[]{"ش","ی","د","س","چ","پ","ج"})days.Children.Add(new TextBlock{Text=d,HorizontalAlignment=HorizontalAlignment.Center});var first=Pc.ToDateTime(year,month,1,0,0,0,0);int offset=((int)first.DayOfWeek+1)%7;for(int j=0;j<offset;j++)days.Children.Add(new TextBlock());for(int j=1;j<=Pc.GetDaysInMonth(year,month);j++){int day=j;var btn=new Button{Content=PersianDigits(j.ToString()),Margin=new Thickness(2)};btn.Click+=(_,_)=>{var selected=Pc.ToDateTime(year,month,day,0,0,0,0);if(from)_from=selected;else _to=selected;UpdateDateLabels();win.Close();};days.Children.Add(btn);}}
        prev.Click+=(_,_)=>{if(--month==0){month=12;year--;}Render();};next.Click+=(_,_)=>{if(++month==13){month=1;year++;}Render();};win.Content=panel;Render();win.ShowDialog();
    }
    private void Refresh_Click(object sender,RoutedEventArgs e)=>RefreshData();
    private void RefreshData()
    {
        try
        {
            var from=DateOnly.FromDateTime(_from);
            var to=DateOnly.FromDateTime(_to);
            var s=_reports.GetSummary(from,to,_actor);
            SalesCountText.Text=PersianNumber(s.SalesCount);
            GrossSalesText.Text=Money(s.GrossSales);NetSalesText.Text=Money(s.NetSales);DiscountText.Text=Money(s.Discounts);ProviderCreditText.Text=Money(s.ProviderCredit);
            CashText.Text=Money(s.Cash);CardText.Text=Money(s.Card);CreditText.Text=Money(s.Credit);ExpensesText.Text=Money(s.Expenses);NetProfitText.Text=Money(s.EstimatedNetProfit);CostText.Text=Money(s.EstimatedCost);GrossProfitText.Text=Money(s.EstimatedGrossProfit);InventoryValueText.Text=Money(s.InventoryValue);CustomerDebtText.Text=Money(s.CustomerDebt);SupplierDebtText.Text=Money(s.SupplierDebt);
            TopProductsGrid.ItemsSource=_reports.GetTopProducts(from,to,_actor);PaymentBreakdownGrid.ItemsSource=_reports.GetPaymentBreakdown(from,to,_actor);CardTransferGrid.ItemsSource=_reports.GetCardTransferSales(from,to,_actor);LowStockGrid.ItemsSource=_reports.GetLowStock(_actor);ExpensesGrid.ItemsSource=_reports.GetExpenses(from,to,_actor);
        }
        catch(Exception ex){MessageBox.Show(ex.Message,"گزارش‌ها",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
    private void AddExpense_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            if(!long.TryParse(ExpenseAmount.Text.Replace(",","").Replace("٬","").Trim(),NumberStyles.Integer,CultureInfo.InvariantCulture,out var amount))throw new InvalidOperationException("مبلغ هزینه معتبر نیست.");
            var method=(ExpenseMethod.SelectedItem as ComboBoxItem)?.Content?.ToString()??"نقدی";
            _reports.AddExpense(_actor,ExpenseCategory.Text,amount,method,ExpenseDescription.Text);
            ExpenseAmount.Clear();ExpenseDescription.Clear();RefreshData();
        }
        catch(Exception ex){MessageBox.Show(ex.Message,"ثبت هزینه",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
    private static string PersianNumber(long value)=>string.Concat(value.ToString("N0",CultureInfo.InvariantCulture).Select(ch=>ch==','?'٬':ch>='0'&&ch<='9'?(char)('۰'+ch-'0'):ch));
    private static string Money(long value)=>PersianNumber(value)+" تومان";
}