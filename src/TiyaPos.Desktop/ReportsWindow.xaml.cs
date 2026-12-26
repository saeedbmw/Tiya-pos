using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using TiyaPos.Services;

namespace TiyaPos;

public partial class ReportsWindow : Window
{
    private readonly ReportsService _reports;
    private readonly UserSession _actor;
    public ReportsWindow(PosDatabase database, UserSession actor)
    {
        if (actor is null || !actor.IsManager) throw new UnauthorizedAccessException("گزارش‌ها و سوابق فاکتورهای بازیابی‌شده فقط برای مدیر مجاز است.");
        InitializeComponent(); _reports=new ReportsService(database); _actor=actor;
        var today=DateTime.Today; FromDate.SelectedDate=today.AddDays(-29); ToDate.SelectedDate=today;
        RefreshData();
    }
    private void Refresh_Click(object sender,RoutedEventArgs e)=>RefreshData();
    private void RefreshData()
    {
        try
        {
            var from=DateOnly.FromDateTime(FromDate.SelectedDate??DateTime.Today.AddDays(-29));
            var to=DateOnly.FromDateTime(ToDate.SelectedDate??DateTime.Today);
            var s=_reports.GetSummary(from,to,_actor);
            SalesCountText.Text=s.SalesCount.ToString("N0",CultureInfo.GetCultureInfo("fa-IR"));
            GrossSalesText.Text=Money(s.GrossSales);NetSalesText.Text=Money(s.NetSales);DiscountText.Text=Money(s.Discounts);ReturnsText.Text=Money(s.Returns);
            CashText.Text=Money(s.Cash);CardText.Text=Money(s.Card);CreditText.Text=Money(s.Credit);ExpensesText.Text=Money(s.Expenses);NetProfitText.Text=Money(s.EstimatedNetProfit);CostText.Text=Money(s.EstimatedCost);GrossProfitText.Text=Money(s.EstimatedGrossProfit);InventoryValueText.Text=Money(s.InventoryValue);CustomerDebtText.Text=Money(s.CustomerDebt);SupplierDebtText.Text=Money(s.SupplierDebt);
            TopProductsGrid.ItemsSource=_reports.GetTopProducts(from,to,_actor);RecoveredInvoicesGrid.ItemsSource=_reports.GetRecoveredInvoices(from,to,_actor);LowStockGrid.ItemsSource=_reports.GetLowStock(_actor);ExpensesGrid.ItemsSource=_reports.GetExpenses(from,to,_actor);
        }
        catch(Exception ex){MessageBox.Show(ex.Message,"گزارش‌ها",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
    private void Daily_Click(object sender,RoutedEventArgs e)
    {
        var today=DateTime.Today; FromDate.SelectedDate=today; ToDate.SelectedDate=today; RefreshData();
    }
    private void Weekly_Click(object sender,RoutedEventArgs e)
    {
        var today=DateTime.Today; var start=today.AddDays(-(((int)today.DayOfWeek+6)%7));
        FromDate.SelectedDate=start; ToDate.SelectedDate=today; RefreshData();
    }
    private void Monthly_Click(object sender,RoutedEventArgs e)
    {
        var today=DateTime.Today; FromDate.SelectedDate=new DateTime(today.Year,today.Month,1); ToDate.SelectedDate=today; RefreshData();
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
    private static string Money(long value)=>value.ToString("N0",CultureInfo.GetCultureInfo("fa-IR"))+" تومان";
}
