using System.Collections.ObjectModel;
using System.Windows;
using TiyaPos.Models;
using TiyaPos.Services;

namespace TiyaPos;

public partial class ReturnWindow : Window
{
    private readonly ReturnsService _returns;
    private readonly PaymentMethodService _paymentMethods;
    private ReturnableSale? _sale;
    private readonly ObservableCollection<ReturnableLine> _lines = [];
    private readonly ObservableCollection<ExchangeItem> _exchange = [];
    // Reuse the same key for retries within this return workflow; rotate only after a successful operation/new window.
    private readonly string _operationKey = Guid.NewGuid().ToString("N");
    private List<ExchangeItem> _searchResults = [];
    public ReturnWindow(PosDatabase database)
    {
        InitializeComponent();
        _returns = new ReturnsService(database);
        _paymentMethods = new PaymentMethodService(database);
        ExcessSettlementBox.ItemsSource = new[]
        {
            new RefundOption(ReturnCustomerSettlement.CustomerCreditMethodId, ReturnCustomerSettlement.CreditMethod)
        }.Concat(_paymentMethods.GetActive()
            .Where(x => x.MethodGroup is "cash" or "card" or "provider_credit")
            .Select(x => new RefundOption(x.MethodId, x.Title))).ToArray();
        ReturnGrid.ItemsSource = _lines;
        ExchangeBasket.ItemsSource = _exchange;
    }
    private void FindSale_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _sale = _returns.FindSale(InvoiceBox.Text);
            if (_sale is null) { MessageBox.Show("فاکتور با این شماره پیدا نشد."); return; }
            _lines.Clear(); foreach (var line in _returns.GetLines(_sale.SaleId)) _lines.Add(line);
            SaleInfo.Text = $"فاکتور {_sale.InvoiceNumber} | تاریخ: {_sale.CreatedAt:yyyy/MM/dd HH:mm} | مبلغ: {_sale.TotalToman:N0} تومان | مشتری: {_sale.CustomerName}";
            RefreshCalculation();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void SearchExchange_Click(object sender, RoutedEventArgs e)
    {
        try { _searchResults = _returns.FindVariants(ExchangeSearch.Text, ParseQty()).Select(x => new ExchangeItem(x)).ToList(); ExchangeResults.ItemsSource = _searchResults; }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
    }
    private int ParseQty() => int.TryParse(ExchangeQty.Text, out var q) && q > 0 ? q : 1;
    private void AddExchange_Click(object sender, RoutedEventArgs e)
    {
        if (ExchangeResults.SelectedItem is not ExchangeItem item) { MessageBox.Show("یک کالای جایگزین انتخاب کنید."); return; }
        var qty = ParseQty();
        var source = item.Source with { Quantity = qty };
        var existing = -1;
        for (var i = 0; i < _exchange.Count; i++) if (_exchange[i].Source.VariantId == source.VariantId) { existing = i; break; }
        if (existing >= 0) _exchange[existing] = new ExchangeItem(_exchange[existing].Source with { Quantity = _exchange[existing].Source.Quantity + qty });
        else _exchange.Add(new ExchangeItem(source));
        RefreshCalculation();
    }
    private void Commit_Click(object sender, RoutedEventArgs e)
    {
        if (_sale is null) { MessageBox.Show("ابتدا فاکتور اصلی را جستجو کنید."); return; }
        ReturnGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Cell, true); ReturnGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
        var selected = _lines.Where(x => x.ReturnQuantity > 0).Select(x => (x.SaleLineId, x.ReturnQuantity, x.Restock)).ToArray();
        var exchange = _exchange.Select(x => (x.Source.VariantId, x.Source.Quantity)).ToArray();
        var method = (SettlementBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString() ?? "نقدی";
        var excessMethod = ExcessSettlementBox.SelectedItem as RefundOption;
        var excessReference = excessMethod is null || string.IsNullOrWhiteSpace(ExcessReferenceBox.Text) ? null : ExcessReferenceBox.Text.Trim();
        try
        {
            var result = _returns.Commit(_sale.SaleId, selected, exchange, method, _operationKey, App.CurrentUser,
                excessMethod?.MethodId, excessMethod?.Title, excessReference);
            var summary = new List<string>();
            if (result.DebtAppliedToman > 0) summary.Add($"بدهی مشتری {result.DebtAppliedToman:N0} تومان کاهش یافت.");
            if (result.ExcessToman > 0)
                summary.Add(result.ExcessMethod == ReturnCustomerSettlement.CreditMethod
                    ? $"{result.ExcessToman:N0} تومان به اعتبار مشتری افزوده شد."
                    : $"{result.ExcessToman:N0} تومان از طریق «{result.ExcessMethod}» ثبت شد؛ وضعیت تسویه در سوابق قابل پیگیری است.");
            else if (result.DebtAppliedToman == 0)
                summary.Add(result.DifferenceToman switch { > 0 => $"مشتری باید {result.DifferenceToman:N0} تومان پرداخت کند.", < 0 => $"مبلغ {Math.Abs(result.DifferenceToman):N0} تومان باید به مشتری بازگردانده شود.", _ => "تسویه بدون مابه‌التفاوت انجام شد." });
            MessageBox.Show($"عملیات با موفقیت ثبت شد.\nارزش مرجوعی: {result.ReturnedValueToman:N0} تومان\nارزش جایگزین: {result.ExchangeValueToman:N0} تومان\n{string.Join("\n", summary)}", "ثبت مرجوعی / تعویض", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "ثبت ناموفق", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void ReturnGrid_CellEditEnding(object sender, System.Windows.Controls.DataGridCellEditEndingEventArgs e)
    {
        // Let the binding commit ReturnQuantity before recalculating the preview.
        Dispatcher.BeginInvoke(new Action(RefreshCalculation), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void RefreshCalculation()
    {
        var ret = _lines.Sum(x => x.ReturnValueToman); var exchange = _exchange.Sum(x => x.Source.TotalToman); var diff = exchange-ret;
        CalculationText.Text = $"ارزش مرجوعی: {ret:N0} | ارزش جایگزین: {exchange:N0}";
        DifferenceText.Text = diff switch { > 0 => $"مابه‌التفاوت قابل دریافت: {diff:N0} تومان", < 0 => $"مبلغ قابل استرداد: {Math.Abs(diff):N0} تومان", _ => "بدون مابه‌التفاوت" };

        // Ask for an excess-settlement method only when a credit-invoice return
        // exceeds the customer's current outstanding debt after exchange value.
        var excessSettlementRequired = _sale is { IsCreditInvoice: true } &&
                                      ret - exchange > _sale.OutstandingDebtToman;
        ExcessSettlementPanel.Visibility = excessSettlementRequired
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!excessSettlementRequired)
        {
            ExcessSettlementBox.SelectedIndex = -1;
            ExcessReferenceBox.Clear();
        }
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private sealed record RefundOption(string MethodId, string Title);
    private sealed class ExchangeItem(ExchangeLine source)
    {
        public ExchangeLine Source { get; } = source;
        public string Display => $"{Source.ProductName} | {Source.Color} / {Source.Size} | {Source.UnitPriceToman:N0} تومان | تعداد {Source.Quantity}";
    }
}
