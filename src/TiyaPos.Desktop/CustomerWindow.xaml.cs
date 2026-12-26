using System.Windows;
using System.Windows.Controls;
using TiyaPos.Services;

namespace TiyaPos;

public partial class CustomerWindow : Window
{
    private readonly CustomerService _customers;
    private readonly UserSession _actor;
    private readonly RecoveryCacheService _recovery;
    private sealed record Pending(long CustomerId,long Amount,string Method,string Key,string Actor);
    private const string CachePrefix = "customer-payment-v59-";
    public CustomerRecord? SelectedCustomer { get; private set; }
    public CustomerWindow(CustomerService customers, UserSession actor, RecoveryCacheService recovery)
    {
        InitializeComponent(); _customers = customers; _actor = actor; _recovery = recovery;
        AddDepositButton.IsEnabled = ReceiveDebtButton.IsEnabled = ApplyDepositButton.IsEnabled = StatementButton.IsEnabled = actor.IsManager; SearchBox.TextChanged += (_, _) => Refresh(); Refresh(); UpdatePendingStatus();
    }
    private void UpdatePendingStatus()
    {
        var pending = _recovery.ListPending().Where(x => x.CacheKey.EndsWith("-" + _actor.Username, StringComparison.Ordinal) && (x.OperationType is "customer-payment-v59" or "customer-deposit-v59" or "customer-apply-deposit-v59")).Select(x => x.OperationType switch { "customer-payment-v59" => "تسویه بدهی", "customer-deposit-v59" => "دریافت بیعانه", _ => "مصرف بیعانه" }).ToList();
        PendingText.Text = pending.Count == 0 ? "عملیات مالی ناتمام ندارید." : "عملیات ناتمام: " + string.Join("، ", pending) + " — برای بررسی، مشتری مربوط را انتخاب کنید.";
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
        catch (Exception ex) { UpdatePendingStatus(); MessageBox.Show(ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void CustomersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomersList.SelectedItem is CustomerItem item) { SelectedCustomer = item.Record; BalanceText.Text = $"مانده بدهی: {item.Record.BalanceToman:N0} تومان  |  بیعانه: {item.Record.DepositToman:N0} تومان"; }
    }
    private bool EnsureCustomer() { if (SelectedCustomer is not null) return true; MessageBox.Show("ابتدا یک مشتری انتخاب کنید."); return false; }
    private void AddDeposit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureCustomer()) return;
        var cacheKey = "customer-deposit-v59-" + _actor.Username;
        try
        {
            var snapshot = _recovery.Get(cacheKey);
            Pending pending;
            if (snapshot is not null)
            {
                if (snapshot.OperationType != "customer-deposit-v59") throw new InvalidOperationException("نوع اطلاعات بازیابی معتبر نیست.");
                pending = _recovery.Deserialize<Pending>(snapshot) ?? throw new InvalidOperationException("اطلاعات بازیابی نامعتبر است.");
                if (pending.Actor != _actor.Username || pending.CustomerId != SelectedCustomer!.Id) throw new InvalidOperationException("بیعانه ناتمام متعلق به مشتری دیگری است؛ ابتدا همان مشتری را انتخاب کنید.");
                if (MessageBox.Show("بیعانه ناتمام با همان مبلغ دوباره بررسی شود؟", "بازیابی", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            }
            else
            {
                var dialog = new AmountEntryWindow("مبلغ بیعانه دریافتی (تومان)") { Owner = this };
                if (dialog.ShowDialog() != true) return;
                pending = new Pending(SelectedCustomer!.Id, dialog.AmountToman, "", Guid.NewGuid().ToString("N"), _actor.Username);
                if (!_recovery.TryReserve(cacheKey, "customer-deposit-v59", pending)) throw new InvalidOperationException("عملیات ناتمام دیگری وجود دارد؛ دوباره تلاش کنید.");
                snapshot = _recovery.Get(cacheKey) ?? throw new InvalidOperationException("نسخه پایدار بیعانه پس از رزرو قابل خواندن نیست.");
            }
            _customers.AddDeposit(pending.CustomerId, pending.Amount, "ثبت از پرونده مشتری", pending.Key, _actor);
            _recovery.ClearIfMatches(snapshot!);
            Refresh(); UpdatePendingStatus(); MessageBox.Show("بیعانه ثبت شد.");
        }
        catch (Exception ex) { UpdatePendingStatus(); MessageBox.Show(ex.Message + " برای بررسی عملیات ناتمام دوباره اقدام کنید.", "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void ReceiveDebt_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureCustomer()) return;
        var cacheKey = CachePrefix + _actor.Username;
        try
        {
            var snapshot = _recovery.Get(cacheKey);
            Pending pending;
            if (snapshot is not null)
            {
                if (snapshot.OperationType != "customer-payment-v59") throw new InvalidOperationException("نوع اطلاعات بازیابی معتبر نیست.");
                pending = _recovery.Deserialize<Pending>(snapshot) ?? throw new InvalidOperationException("اطلاعات بازیابی نامعتبر است.");
                if (pending.Actor != _actor.Username || pending.CustomerId != SelectedCustomer!.Id) throw new InvalidOperationException("یک تسویه ناتمام برای مشتری دیگری وجود دارد؛ ابتدا همان مشتری را انتخاب کنید.");
                if (MessageBox.Show( $"تسویه ناتمام: {pending.Amount:N0} تومان، روش {pending.Method}. فقط در صورت نیاز به ثبت/بررسی دوباره ادامه دهید. ادامه؟", "بازیابی", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            }
            else
            {
                var dialog = new AmountEntryWindow("مبلغ دریافتی بابت تسویه بدهی (تومان)", true) { Owner = this };
                if (dialog.ShowDialog() != true) return;
                var method = dialog.PaymentMethod ?? throw new InvalidOperationException("روش دریافت الزامی است.");
                pending = new Pending(SelectedCustomer!.Id, dialog.AmountToman, method, Guid.NewGuid().ToString("N"), _actor.Username);
                if (!_recovery.TryReserve(cacheKey, "customer-payment-v59", pending)) throw new InvalidOperationException("عملیات ناتمام دیگری وجود دارد؛ دوباره بررسی کنید.");
                snapshot = _recovery.Get(cacheKey) ?? throw new InvalidOperationException("نسخه پایدار تسویه پس از رزرو قابل خواندن نیست.");
            }
            _customers.ReceiveDebtPayment(pending.CustomerId, pending.Amount, pending.Method, null, pending.Key, _actor);
            _recovery.ClearIfMatches(snapshot!);
            Refresh(); UpdatePendingStatus(); MessageBox.Show("دریافت بدهی ثبت شد.");
        }
        catch (Exception ex) { UpdatePendingStatus(); MessageBox.Show(ex.Message + " در صورت وجود عملیات ناتمام، برای بررسی همان مشتری دوباره اقدام کنید.", "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void ApplyDeposit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureCustomer()) return;
        var cacheKey = "customer-apply-deposit-v59-" + _actor.Username;
        try
        {
            var snapshot = _recovery.Get(cacheKey);
            Pending pending;
            if (snapshot is not null)
            {
                if (snapshot.OperationType != "customer-apply-deposit-v59") throw new InvalidOperationException("نوع اطلاعات بازیابی معتبر نیست.");
                pending = _recovery.Deserialize<Pending>(snapshot) ?? throw new InvalidOperationException("اطلاعات بازیابی نامعتبر است.");
                if (pending.Actor != _actor.Username || pending.CustomerId != SelectedCustomer!.Id) throw new InvalidOperationException("مصرف بیعانه ناتمام متعلق به مشتری دیگری است.");
                if (MessageBox.Show("مصرف بیعانه ناتمام با همان مبلغ دوباره بررسی شود؟", "بازیابی", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            }
            else
            {
                var dialog = new AmountEntryWindow("مبلغ بیعانه‌ای که برای تسویه بدهی مصرف می‌شود (تومان)") { Owner = this };
                if (dialog.ShowDialog() != true) return;
                pending = new Pending(SelectedCustomer!.Id, dialog.AmountToman, "deposit", Guid.NewGuid().ToString("N"), _actor.Username);
                if (!_recovery.TryReserve(cacheKey, "customer-apply-deposit-v59", pending)) throw new InvalidOperationException("عملیات ناتمام دیگری وجود دارد.");
                snapshot = _recovery.Get(cacheKey) ?? throw new InvalidOperationException("نسخه پایدار مصرف بیعانه پس از رزرو قابل خواندن نیست.");
            }
            _customers.ApplyDepositToDebt(pending.CustomerId, pending.Amount, pending.Key, _actor);
            _recovery.ClearIfMatches(snapshot!);
            Refresh(); UpdatePendingStatus(); MessageBox.Show("بیعانه با موفقیت برای تسویه بدهی اعمال شد.");
        }
        catch (Exception ex) { UpdatePendingStatus(); MessageBox.Show(ex.Message, "خطا", MessageBoxButton.OK, MessageBoxImage.Warning); }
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
