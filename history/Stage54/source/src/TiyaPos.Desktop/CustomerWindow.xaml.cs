using System.Windows;
using System.Windows.Controls;
using TiyaPos.Services;

namespace TiyaPos;

public partial class CustomerWindow : Window
{
    private readonly CustomerService _customers;
    public CustomerRecord? SelectedCustomer { get; private set; }
    public CustomerWindow(CustomerService customers)
    {
        InitializeComponent(); _customers = customers; SearchBox.TextChanged += (_, _) => Refresh(); Refresh();
    }
    private void Refresh()
    {
        var selectedId = SelectedCustomer?.Id;
        CustomersList.ItemsSource = _customers.Search(SearchBox.Text).Select(c => new CustomerItem(c)).ToList();
        if (selectedId is not null) CustomersList.SelectedItem = CustomersList.Items.Cast<CustomerItem>().FirstOrDefault(x => x.Record.Id == selectedId);
    }
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try { var id = _customers.Save(MobileBox.Text, NameBox.Text); SelectedCustomer = _customers.Search(MobileBox.Text).FirstOrDefault(x => x.Id == id); Refresh(); MessageBox.Show("اطلاعات مشتری ذخیره شد."); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void CustomersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomersList.SelectedItem is CustomerItem item) { SelectedCustomer = item.Record; BalanceText.Text = $"مانده بدهی: {item.Record.BalanceToman:N0} تومان  |  بیعانه: {item.Record.DepositToman:N0} تومان"; }
    }
    private bool EnsureCustomer() { if (SelectedCustomer is not null) return true; MessageBox.Show("ابتدا یک مشتری انتخاب کنید."); return false; }
    private void AddDeposit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureCustomer()) return;
        var dialog = new AmountEntryWindow("مبلغ بیعانه دریافتی (تومان)") { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try { _customers.AddDeposit(SelectedCustomer!.Id, dialog.AmountToman, "ثبت از پرونده مشتری"); Refresh(); MessageBox.Show("بیعانه ثبت شد."); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void ReceiveDebt_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureCustomer()) return;
        var dialog = new AmountEntryWindow("مبلغ دریافتی بابت تسویه بدهی (تومان)") { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try { _customers.ReceiveDebtPayment(SelectedCustomer!.Id, dialog.AmountToman, "نقدی"); Refresh(); MessageBox.Show("دریافت بدهی ثبت شد."); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void ApplyDeposit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureCustomer()) return;
        var dialog = new AmountEntryWindow("مبلغ بیعانه‌ای که برای تسویه بدهی مصرف می‌شود (تومان)") { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try { _customers.ApplyDepositToDebt(SelectedCustomer!.Id, dialog.AmountToman); Refresh(); MessageBox.Show("بیعانه با موفقیت برای تسویه بدهی اعمال شد."); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void Statement_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureCustomer()) return;
        var entries = _customers.GetStatement(SelectedCustomer!.Id);
        var lines = entries.Select(x => $"{x.CreatedAt:yyyy/MM/dd HH:mm} | {EntryLabel(x.EntryType)} | {x.AmountToman:N0} تومان | {x.Note}");
        MessageBox.Show(entries.Count == 0 ? "گردش حسابی ثبت نشده است." : string.Join(Environment.NewLine, lines), $"گردش حساب {SelectedCustomer.FullName}", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private static string EntryLabel(string type) => type switch { "debt" => "بدهکار", "payment" => "دریافت", "deposit" => "دریافت بیعانه", "deposit_used" => "مصرف بیعانه", _ => type };
    private void Select_Click(object sender, RoutedEventArgs e) { if (SelectedCustomer is null) { MessageBox.Show("یک مشتری انتخاب کنید."); return; } DialogResult = true; }
    private void Clear_Click(object sender, RoutedEventArgs e) { SelectedCustomer = null; DialogResult = true; }
    private sealed class CustomerItem(CustomerRecord record) { public CustomerRecord Record { get; } = record; public string Display => $"{Record.FullName}  |  {Record.Mobile}  |  بدهی: {Record.BalanceToman:N0} تومان  |  بیعانه: {Record.DepositToman:N0}"; }
}
