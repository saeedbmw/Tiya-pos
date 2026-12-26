using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TiyaPos.Models;
using TiyaPos.Services;

namespace TiyaPos.ViewModels;

public sealed class SalesViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly PosDatabase _database;
    private readonly SalesService _sales;
    private readonly OpenCartService _openCarts;
    private readonly RecoveryCacheService _recovery;
    private readonly string _recoveryKey;
    private readonly DispatcherTimer _recoveryTimer;
    private bool _restoringRecovery;
    private string? _openCartId;
    private OpenCartService.OpenCartSummary? _selectedOpenCart;
    private string _searchText = "";
    private long _discount;
    private string _status = "آماده ثبت فروش";
    private string _operationKey = Guid.NewGuid().ToString("N");
    private CustomerRecord? _selectedCustomer;
    private string? _pendingManualReference;
    private long? _pendingManualAmount;
    private bool _manualRecoveryNeedsReview;
    private bool _manualPaymentApproved;
    private List<PaymentAllocation>? _pendingManualPayments;
    private ManualPaymentRecoveryApproval? _manualPaymentApproval;
    private readonly ManualPaymentRecoveryService _manualPaymentRecovery;
    private SaleRecoveryContext? _saleRecoveryContext;
    public CustomerRecord? SelectedCustomer { get => _selectedCustomer; private set { _selectedCustomer = value; OnPropertyChanged(); OnPropertyChanged(nameof(CustomerDisplay)); } }
    public string CustomerDisplay => SelectedCustomer is null ? "بدون مشتری انتخاب‌شده" : $"{SelectedCustomer.FullName} | {SelectedCustomer.Mobile}";
    private readonly CustomerService _customerService;
    private readonly ShiftService _shiftService;
    private long? _activeShiftId;
    public ObservableCollection<ProductGroup> Products { get; } = [];
    public ObservableCollection<CartLine> Cart { get; } = [];
    public ObservableCollection<OpenCartService.OpenCartSummary> OpenCarts { get; } = [];
    public OpenCartService.OpenCartSummary? SelectedOpenCart
    { get => _selectedOpenCart; set { _selectedOpenCart = value; OnPropertyChanged(); } }
    public string SearchText { get => _searchText; set { _searchText = value; OnPropertyChanged(); Search(); } }
    public long Discount { get => _discount; set { if (!_restoringRecovery && (_manualRecoveryNeedsReview || _pendingManualReference is not null) && Math.Max(0, value) != _discount) { Status = "پس از تأیید پرداخت کارتخوان، تغییر تخفیف مجاز نیست؛ ابتدا همان فاکتور را تعیین تکلیف کنید."; OnPropertyChanged(); return; } _discount = Math.Max(0, value); OnPropertyChanged(); OnPropertyChanged(nameof(Total)); OnPropertyChanged(nameof(DiscountDisplay)); SaveRecoverySnapshot(); } }
    public long Subtotal => Cart.Sum(x => x.LineTotal);
    public long Total => Math.Max(0, Subtotal - Discount);
    public string SubtotalDisplay => Money(Subtotal);
    public string TotalDisplay => Money(Total);
    public string DiscountDisplay => Money(Discount);
    public string Status { get => _status; set { _status = value; OnPropertyChanged(); } }
    public ICommand AddProductCommand { get; }
    public ICommand IncreaseCommand { get; }
    public ICommand DecreaseCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand CheckoutCashCommand { get; }
    public ICommand CheckoutCardCommand { get; }
    public ICommand SuspendCartCommand { get; }
    public ICommand ResumeCartCommand { get; }
    public ICommand SelectCustomerCommand { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public SalesViewModel(PosDatabase database)
    {
        _database = database; _sales = new SalesService(database); _openCarts = new OpenCartService(database); _recovery = new RecoveryCacheService(database); _recoveryKey = $"sales-cart-user-{App.CurrentUser.UserId}"; _customerService = new CustomerService(database); _manualPaymentRecovery = new ManualPaymentRecoveryService(database); _shiftService = new ShiftService(database); _activeShiftId = _shiftService.GetOpenShiftId(App.CurrentUser.UserId);
        AddProductCommand = new RelayCommand(p => ChooseVariant((ProductGroup)p!));
        IncreaseCommand = new RelayCommand(p => ChangeQuantity((CartLine)p!, 1));
        DecreaseCommand = new RelayCommand(p => ChangeQuantity((CartLine)p!, -1));
        RemoveCommand = new RelayCommand(p => { if (_manualRecoveryNeedsReview || _pendingManualReference is not null) { Status = "فاکتور دارای پرداخت دستی قبلی قفل است؛ تغییر اقلام مجاز نیست."; return; } Cart.Remove((CartLine)p!); RefreshTotals(); });
        CheckoutCashCommand = new RelayCommand(_ => OpenPaymentDialog());
        SuspendCartCommand = new RelayCommand(_ => SuspendCart(), _ => Cart.Count > 0);
        ResumeCartCommand = new RelayCommand(_ => ResumeSelectedCart());
        SelectCustomerCommand = new RelayCommand(_ => SelectCustomer());
        CheckoutCardCommand = new RelayCommand(_ => OpenPaymentDialog());
        Cart.CollectionChanged += (_, _) => { RefreshTotals(); SaveRecoverySnapshot(); };
        _recoveryTimer = new DispatcherTimer { Interval = _recovery.CheckpointInterval };
        _recoveryTimer.Tick += (_, _) => SaveRecoverySnapshot();
        _recoveryTimer.Start();
        RestoreRecoverySnapshot();
        RefreshOpenCarts(); Search();
    }

    private void Search()
    {
        Products.Clear();
        using var db = _database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.name, v.id, v.product_id, v.barcode, v.size, v.color,
                   v.sale_price_toman, v.stock_quantity
            FROM products p JOIN variants v ON v.product_id=p.id
            WHERE v.is_active=1 AND p.is_active=1
              AND ($q='' OR p.name LIKE $like OR v.barcode LIKE $like OR v.size LIKE $like
                   OR v.color LIKE $like OR (COALESCE(v.color,'') || ' ' || COALESCE(v.size,'')) LIKE $like)
            ORDER BY p.name, v.color, v.size LIMIT 500
            """;
        cmd.Parameters.AddWithValue("$q", SearchText.Trim()); cmd.Parameters.AddWithValue("$like", $"%{SearchText.Trim()}%");
        using var reader = cmd.ExecuteReader();
        var grouped = new Dictionary<long, (string Name, List<ProductVariant> Variants)>();
        while (reader.Read())
        {
            var productId = reader.GetInt64(0);
            if (!grouped.TryGetValue(productId, out var group)) group = (reader.GetString(1), []);
            group.Variants.Add(new ProductVariant(reader.GetInt64(2), reader.GetInt64(3), reader.GetString(1),
                reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7), reader.GetInt32(8)));
            grouped[productId] = group;
        }
        foreach (var item in grouped)
            Products.Add(new ProductGroup(item.Key, item.Value.Name, item.Value.Variants));
    }

    private void ChooseVariant(ProductGroup product)
    {
        if (product.HasSingleVariant)
        {
            Add(product.Variants[0]);
            return;
        }
        var picker = new VariantPickerWindow(product) { Owner = Application.Current.MainWindow };
        if (picker.ShowDialog() == true && picker.SelectedVariant is not null)
            Add(picker.SelectedVariant);
    }

    private void Add(ProductVariant variant)
    {
        if (_manualRecoveryNeedsReview) { Status = "پرداخت قبلی نیازمند تطبیق دستی با موجودی است؛ فروش جدید مسدود است."; return; }
        if (_pendingManualReference is not null) { Status = "پرداخت دستی کارتخوان برای این فاکتور تأیید شده است؛ افزودن کالا تا تعیین تکلیف آن مسدود است."; return; }
        if (variant.StockQuantity < 1) { Status = "این تنوع موجودی ندارد."; return; }
        var existing = Cart.FirstOrDefault(x => x.Variant.Id == variant.Id);
        if (existing is not null) { if (existing.Quantity < variant.StockQuantity) existing.Quantity++; else Status = "بیشتر از موجودی قابل افزودن نیست."; }
        else Cart.Add(new CartLine { Variant = variant });
        Status = $"{variant.Name} به سبد اضافه شد."; RefreshTotals(); SaveRecoverySnapshot();
    }

    private void ChangeQuantity(CartLine line, int delta)
    {
        if (_manualRecoveryNeedsReview || _pendingManualReference is not null) { Status = "فاکتور دارای پرداخت دستی قبلی قفل است؛ تغییر تعداد اقلام تا تعیین تکلیف پرداخت مجاز نیست."; return; }
        if (delta < 0 && line.Quantity == 1) Cart.Remove(line);
        else if (delta > 0 && line.Quantity < line.AvailableStock) line.Quantity += delta;
        else if (delta > 0) Status = "موجودی این تنوع کافی نیست.";
        RefreshTotals(); SaveRecoverySnapshot();
    }

    private void SuspendCart()
    {
        if (_manualRecoveryNeedsReview || _pendingManualReference is not null) { Status = "فاکتور دارای پرداخت دستی قبلی قابل تعلیق نیست؛ ابتدا همان فاکتور را تعیین تکلیف کنید."; return; }
        try
        {
            _openCartId = _openCarts.Save(Cart.ToArray(), Discount, _openCartId);
            Cart.Clear(); Discount = 0; _openCartId = null; _saleRecoveryContext = null; _recovery.Clear(_recoveryKey);
            RefreshOpenCarts(); Status = "فاکتور باز ذخیره شد؛ هر زمان می‌توانید آن را بازیابی کنید.";
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private void RefreshOpenCarts()
    {
        OpenCarts.Clear();
        foreach (var item in _openCarts.ListOpen()) OpenCarts.Add(item);
        SelectedOpenCart = OpenCarts.FirstOrDefault(x => x.Id == _openCartId) ?? OpenCarts.FirstOrDefault();
    }

    private void ResumeSelectedCart()
    {
        if (_manualRecoveryNeedsReview || _pendingManualReference is not null) { Status = "تا تعیین تکلیف پرداخت دستی قبلی، بازیابی فاکتور دیگری مجاز نیست."; return; }
        try
        {
            if (SelectedOpenCart is null) { Status = "فاکتور بازی وجود ندارد."; return; }
            if (Cart.Count > 0)
            {
                if (_openCartId is null) { Status = "ابتدا فاکتور جاری را ذخیره کنید تا اطلاعات آن از بین نرود."; return; }
                if (string.Equals(_openCartId, SelectedOpenCart.Id, StringComparison.Ordinal))
                {
                    Status = "این فاکتور هم‌اکنون در سبد جاری باز است.";
                    return;
                }
                _openCartId = _openCarts.Save(Cart.ToArray(), Discount, _openCartId);
            }
            var reason = PromptRecoveryReason();
            if (reason is null) return;
            var saved = _openCarts.Load(SelectedOpenCart.Id);
            if (saved is null) { RefreshOpenCarts(); Status = "فاکتور انتخاب‌شده دیگر وجود ندارد."; return; }
            _restoringRecovery = true;
            try
            {
                Cart.Clear();
                Discount = 0;
                SelectedCustomer = null;
                foreach (var line in saved.Value.Lines) Cart.Add(line);
                _openCartId = saved.Value.Id;
                _operationKey = Guid.NewGuid().ToString("N");
                _saleRecoveryContext = new SaleRecoveryContext(App.CurrentUser.UserId, App.CurrentUser.Username, App.CurrentUser.Role, "saved_cart", saved.Value.Id, reason);
                Discount = Math.Min(saved.Value.Discount, Subtotal);
            }
            finally { _restoringRecovery = false; }
            if (!SaveRecoverySnapshot())
                throw new InvalidOperationException("اطلاعات بازیابی فاکتور ذخیره نشد؛ پیش از ادامه، وضعیت ذخیره‌سازی را بررسی کنید.");
            RefreshOpenCarts();
            Status = "فاکتور انتخاب‌شده بازیابی شد. نسخه ذخیره‌شده تا ثبت موفق فروش حفظ می‌شود.";
        }
        catch (Exception ex) { Status = $"بازیابی فاکتور ناموفق بود: {ex.Message}"; }
    }

    private void SelectCustomer()
    {
        if (_manualRecoveryNeedsReview || _pendingManualReference is not null) { Status = "تا تعیین تکلیف پرداخت دستی قبلی، تغییر مشتری فاکتور مجاز نیست."; return; }
        var dialog = new CustomerWindow(_customerService, App.CurrentUser, _recovery) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() == true) { SelectedCustomer = dialog.SelectedCustomer; SaveRecoverySnapshot(); Status = SelectedCustomer is null ? "فروش بدون اتصال به مشتری انجام می‌شود." : $"مشتری {SelectedCustomer.FullName} انتخاب شد."; }
    }

    private void OpenPaymentDialog()
    {
        if (Cart.Count == 0) { Status = "سبد بازیابی‌شده کامل نیست؛ برای جلوگیری از ثبت ناقص، فروش مسدود است."; return; }
        // Manager approval reuses the saved payment split and never requests another card swipe.
        if (_manualRecoveryNeedsReview && TryApplyManualPaymentApproval())
        {
            if (_pendingManualPayments is null) { Status = "ترکیب پرداخت تأییدشده موجود نیست؛ ثبت فروش مسدود است."; return; }
            Checkout(_pendingManualPayments);
            return;
        }
        if (_manualRecoveryNeedsReview) { Status = "اطلاعات رسید پرداخت قبلی کامل یا تأیید فروشنده ثبت نشده است؛ فروش مسدود است."; return; }
        if (_pendingManualReference is not null)
        {
            if (_pendingManualPayments is null) { Status = "ترکیب پرداخت اصلی در اطلاعات بازیابی موجود نیست؛ ثبت فروش مسدود است."; return; }
            Checkout(_pendingManualPayments);
            return;
        }
        if (_manualPaymentApproved)
        {
            if (_pendingManualPayments is null) { Status = "ترکیب پرداخت تأییدشده موجود نیست؛ ثبت فروش مسدود است."; return; }
            Checkout(_pendingManualPayments);
            return;
        }
        if (Cart.Count == 0) { Status = "سبد خرید خالی است."; return; }
        var settings = new StoreSettingsService(App.Database).Load();
        var dialog = new PaymentWindow(Total, settings) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true) return;
        Checkout(dialog.Allocations);
    }

    private void Checkout(IReadOnlyList<PaymentAllocation> payments)
    {
        if (_manualRecoveryNeedsReview) { Status = "اطلاعات رسید پرداخت قبلی کامل یا تأیید فروشنده ثبت نشده است؛ ثبت فروش مسدود است."; return; }
        if (_pendingManualReference is not null && (_pendingManualPayments is null || !PaymentAllocationsMatch(payments, _pendingManualPayments)))
        { Status = "ترکیب پرداخت با پرداخت اصلی ذخیره‌شده مطابقت ندارد؛ برای جلوگیری از دریافت دوباره وجه، ثبت متوقف شد."; return; }
        if (_manualPaymentApproved && (_manualPaymentApproval is null || !PaymentAllocationsMatch(payments, _manualPaymentApproval.Payments)))
        { Status = "ترکیب پرداخت با تأیید مدیر مطابقت ندارد؛ ثبت فروش مسدود است."; return; }
        string? committedInvoice = null;
        try
        {
            string? manualReference = null;
            if (_pendingManualReference is not null && !payments.Any(p => string.Equals(p.Method, "کارتخوان", StringComparison.Ordinal)))
                throw new InvalidOperationException("برای این سبد یک پرداخت دستی کارتخوان نیمه‌تمام وجود دارد؛ روش پرداخت را بدون بررسی رسید قبلی تغییر ندهید.");
            if (payments.Any(p => string.Equals(p.Method, "کارتخوان", StringComparison.Ordinal)))
            {
                var cardAmount = payments.Single(p => p.Method == "کارتخوان").AmountToman;
                if (cardAmount <= 0) throw new InvalidOperationException("مبلغ کارتخوان باید مثبت باشد.");
                if (_pendingManualReference is not null)
                {
                    if (_pendingManualAmount != cardAmount)
                        throw new InvalidOperationException("پرداخت دستی نیمه‌تمام با مبلغ انتخاب‌شده مطابقت ندارد. مبلغ قبلی را بازیابی و تطبیق دهید.");
                    // A previous run already recorded the operator's successful-receipt attestation.
                    // Never ask the seller to swipe again during recovery.
                    manualReference = _pendingManualReference;
                }
                else
                {
                    // Persist an in-flight card attempt BEFORE the seller can swipe.
                    // If the app closes after a successful swipe but before the reference is saved,
                    // recovery sees the amount-only marker and blocks checkout for manager reconciliation.
                    _pendingManualAmount = cardAmount;
                    _pendingManualPayments = payments.ToList();
                    if (!SaveRecoverySnapshot())
                    {
                        _pendingManualAmount = null;
                        throw new InvalidOperationException("ثبت وضعیت شروع پرداخت کارتخوان در اطلاعات بازیابی ناموفق بود؛ کارت را نکشید و ابتدا مشکل ذخیره‌سازی را برطرف کنید.");
                    }
                    var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(20) };
                    panel.Children.Add(new System.Windows.Controls.TextBlock { Text = $"مبلغ {Money(cardAmount)} تومان را دستی روی کارتخوان وارد کنید. فقط پس از مشاهده رسید موفق، شماره پیگیری را وارد کنید. پس از تأیید، شماره پیگیری برای بازیابی در صورت قطع برنامه ذخیره می‌شود.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) });
                    var referenceBox = new System.Windows.Controls.TextBox { MinWidth = 300, Margin = new Thickness(0,0,0,12) };
                    panel.Children.Add(referenceBox);
                    var confirmed = new System.Windows.Controls.CheckBox { Content = "رسید موفق را مشاهده کرده‌ام و مبلغ آن صحیح است.", Margin = new Thickness(0,0,0,12) };
                    panel.Children.Add(confirmed);
                    var confirm = new System.Windows.Controls.Button { Content = "تأیید پرداخت دستی", IsDefault = true, Padding = new Thickness(12,6,12,6) };
                    panel.Children.Add(confirm);
                    var dialog = new Window { Title = "پرداخت دستی کارتخوان", Owner = Application.Current.MainWindow, Content = panel, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner };
                    confirm.Click += (_, _) => { if (confirmed.IsChecked == true && !string.IsNullOrWhiteSpace(referenceBox.Text)) dialog.DialogResult = true; };
                    if (dialog.ShowDialog() != true)
                    {
                        // Closing this dialog does NOT prove that the terminal transaction failed.
                        // Keep the durable amount-only marker and require manager reconciliation;
                        // clearing it here could allow a second swipe after a successful first swipe.
                        _manualRecoveryNeedsReview = true;
                        if (!SaveRecoverySnapshot())
                            throw new InvalidOperationException("پنجره پرداخت بسته شد، اما وضعیت تلاش کارتخوان برای بازیابی ذخیره نشد. فروش در همین اجرا قفل شد؛ کارت را دوباره نکشید و فوراً با مدیر تطبیق دهید.");
                        throw new InvalidOperationException("پنجره پرداخت بسته شد و نتیجه تراکنش کارتخوان مشخص نیست. وضعیت پرداخت حفظ شد؛ کارت را دوباره نکشید و ابتدا رسید یا گردش حساب را با مدیر تطبیق دهید.");
                    }
                    manualReference = referenceBox.Text;
                    _pendingManualReference = manualReference.Trim().ToUpperInvariant();
                    _pendingManualAmount = cardAmount;
                    if (!SaveRecoverySnapshot())
                        throw new InvalidOperationException("تأیید پرداخت دستی انجام شد، اما ذخیره امن اطلاعات بازیابی ناموفق بود. ثبت فاکتور متوقف شد؛ برنامه را نبندید و برای جلوگیری از مغایرت، این پرداخت را با مدیر تطبیق دهید.");
                }
            }
            // Re-check durability on every retry, including when a prior checkpoint failed.
            // A pending attestation must never reach the sale transaction without a persisted recovery row.
            if (manualReference is not null && !SaveRecoverySnapshot())
                throw new InvalidOperationException("اطلاعات بازیابی پرداخت دستی هنوز به‌صورت امن ذخیره نشده است؛ ثبت فاکتور متوقف شد. ابتدا مشکل ذخیره‌سازی را برطرف و پرداخت را با مدیر تطبیق دهید.");
            if (_saleRecoveryContext is not null && !SaveRecoverySnapshot())
                throw new InvalidOperationException("دلیل و مشخصات بازیابی هنوز به‌صورت امن ذخیره نشده است؛ ثبت فاکتور متوقف شد.");
            _activeShiftId = _shiftService.GetOpenShiftId(App.CurrentUser.UserId);
            if (_activeShiftId is null) throw new InvalidOperationException("برای ثبت فروش ابتدا باید شیفت خود را از دکمه «شیفت و صندوق» باز کنید.");
            var paidTotal = Total;
            var invoice = manualReference is null
                ? _sales.CommitSale(Cart.ToArray(), Discount, payments, _operationKey, SelectedCustomer?.Id, _activeShiftId, App.CurrentUser.Username, _saleRecoveryContext)
                : _sales.CommitManualCardSale(Cart.ToArray(), Discount, payments, _operationKey, manualReference, SelectedCustomer?.Id, _activeShiftId, App.CurrentUser.Username, _saleRecoveryContext);
            committedInvoice = invoice;
            // The sale is already committed. Never report a cleanup failure as a failed payment.
            var completedCartId = _openCartId;
            _openCartId = null;
            _operationKey = Guid.NewGuid().ToString("N");
            _pendingManualReference = null;
            _pendingManualAmount = null;
            _pendingManualPayments = null;
            _manualPaymentApproval = null;
            _manualPaymentApproved = false;
            _saleRecoveryContext = null;
            _restoringRecovery = true;
            try { Cart.Clear(); Discount = 0; SelectedCustomer = null; }
            finally { _restoringRecovery = false; }
            string? cleanupError = null;
            try
            {
                _recovery.Clear(_recoveryKey);
                if (completedCartId is not null) _openCarts.Delete(completedCartId);
                RefreshOpenCarts();
                Search();
            }
            catch (Exception ex) { cleanupError = ex.Message; }
            Status = cleanupError is null ? $"فاکتور {invoice} با موفقیت ثبت شد." : $"فاکتور {invoice} ثبت شد؛ پاک‌سازی سبد نیاز به بررسی دارد.";
            var warning = cleanupError is null ? "" : $"\nهشدار: فروش ثبت شده است. پاک‌سازی سبد ناموفق بود؛ قبل از استفاده مجدد از سبد ذخیره‌شده بررسی کنید.\n{cleanupError}";
            MessageBox.Show($"فاکتور {invoice} ثبت شد.\nمبلغ: {Money(paidTotal)} تومان\nروش‌ها: {string.Join("، ", payments.Select(x => $"{x.Method}: {Money(x.AmountToman)}"))}{warning}", "ثبت فروش", MessageBoxButton.OK, cleanupError is null ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            if (committedInvoice is null)
            {
                Status = ex.Message;
                MessageBox.Show(ex.Message, "ثبت فروش ناموفق", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                Status = $"فاکتور {committedInvoice} ثبت شد؛ عملیات پس از ثبت نیاز به بررسی دارد.";
                MessageBox.Show($"{Status}\n{ex.Message}", "هشدار پس از ثبت فروش", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private static bool CanRecoverManualPayment(SalesRecoveryPayload payload)
    {
        if (payload.PendingManualAmount is not > 0 || payload.PendingManualPayments is null
            || payload.PendingManualPayments.Count is < 1 or > 3 || payload.Lines.Count == 0
            || payload.Lines.Any(line => line.UnitPriceToman is null or < 0 || line.Quantity <= 0 || line.VariantId <= 0))
            return false;
        try
        {
            var subtotal = payload.Lines.Aggregate(0L, (sum, line) => checked(sum + checked(line.UnitPriceToman!.Value * line.Quantity)));
            if (payload.DiscountToman < 0 || payload.DiscountToman > subtotal) return false;
            var payments = payload.PendingManualPayments;
            if (payments.Any(p => p.AmountToman <= 0 || p.Method is not ("نقدی" or "کارتخوان" or "نسیه"))
                || payments.GroupBy(p => p.Method).Any(g => g.Count() > 1)) return false;
            var cards = payments.Where(p => p.Method == "کارتخوان").ToArray();
            return cards.Length == 1 && cards[0].AmountToman == payload.PendingManualAmount.Value
                && payments.Aggregate(0L, (sum, p) => checked(sum + p.AmountToman)) == subtotal - payload.DiscountToman;
        }
        catch (OverflowException) { return false; }
    }

    private static (string Reference, string Reason)? PromptManualPaymentRecoveryAttestation(long amountToman, string? savedReference)
    {
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = $"این فروش قبلاً تلاش پرداخت کارتخوان داشته است. فقط با مشاهده رسید فیزیکی، مبلغ {Money(amountToman)} تومان و اقلام فاکتور را بررسی کنید. کارتخوان را دوباره نکشید. شماره پیگیری رسید و دلیل بازیابی را وارد کنید.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 500, Margin = new Thickness(0,0,0,12)
        });
        var reference = new System.Windows.Controls.TextBox { MinWidth = 380, Text = savedReference ?? "", Margin = new Thickness(0,0,0,10) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "شماره پیگیری روی رسید فیزیکی:" });
        panel.Children.Add(reference);
        var confirm = new System.Windows.Controls.CheckBox
        {
            Content = "رسید فیزیکی، مبلغ و اقلام این فاکتور را شخصاً بررسی کردم.",
            Margin = new Thickness(0,10,0,10)
        };
        panel.Children.Add(confirm);
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "دلیل بازیابی (حداقل ۳ نویسه):" });
        var reason = new System.Windows.Controls.TextBox { MinWidth = 380, MinHeight = 70, MaxLength = 1000, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(reason);
        var button = new System.Windows.Controls.Button { Content = "تأیید رسید و ادامه ثبت همان فروش", IsDefault = true, Padding = new Thickness(12,7,12,7), Margin = new Thickness(0,12,0,0) };
        panel.Children.Add(button);
        var window = new Window { Title = "تأیید فروشنده برای بازیابی پرداخت", Owner = Application.Current.MainWindow, Content = panel, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        (string Reference, string Reason)? result = null;
        button.Click += (_, _) =>
        {
            var refValue = reference.Text.Trim().ToUpperInvariant();
            var reasonValue = reason.Text.Trim();
            if (confirm.IsChecked != true || !SalesRecoveryManualPaymentPolicy.IsValid(amountToman, refValue) || reasonValue.Length is < 3 or > 1000)
            {
                MessageBox.Show("تأیید رسید، شماره پیگیری معتبر و دلیل بازیابی الزامی است.", "اطلاعات ناقص", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            result = (refValue, reasonValue);
            window.DialogResult = true;
        };
        return window.ShowDialog() == true ? result : null;
    }

    private static string? PromptRecoveryReason()
    {
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "دلیل بازیابی این فاکتور را ثبت کنید. این توضیح همراه نام کاربر و زمان بازیابی در سوابق دائمی فاکتور ذخیره می‌شود.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            MaxWidth = 420
        });
        var reasonBox = new System.Windows.Controls.TextBox
        {
            MinWidth = 380,
            MinHeight = 90,
            MaxLength = 1000,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto
        };
        panel.Children.Add(reasonBox);
        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var cancel = new System.Windows.Controls.Button { Content = "انصراف", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var confirm = new System.Windows.Controls.Button { Content = "ثبت دلیل و ادامه", IsDefault = true, Padding = new Thickness(14, 6, 14, 6) };
        buttons.Children.Add(cancel); buttons.Children.Add(confirm); panel.Children.Add(buttons);
        var dialog = new Window
        {
            Title = "دلیل بازیابی فاکتور",
            Owner = Application.Current.MainWindow,
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };
        confirm.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(reasonBox.Text) || reasonBox.Text.Trim().Length < 3)
            {
                MessageBox.Show("ثبت دلیل معتبر (حداقل ۳ نویسه) الزامی است.", "دلیل بازیابی", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            dialog.DialogResult = true;
        };
        return dialog.ShowDialog() == true ? reasonBox.Text.Trim() : null;
    }

    private sealed record RecoveryLine(long VariantId, int Quantity, long? UnitPriceToman = null);
    private sealed record SalesRecoveryPayload(List<RecoveryLine> Lines, long DiscountToman, string? OperationKey = null, long? CustomerId = null, string? PendingManualReference = null, long? PendingManualAmount = null, SaleRecoveryContext? Recovery = null, List<PaymentAllocation>? PendingManualPayments = null);

    private bool SaveRecoverySnapshot()
    {
        if (_restoringRecovery || _manualPaymentApproved) return true;
        try
        {
            if (Cart.Count == 0)
            {
                // An empty in-memory cart must never erase evidence of a previously attested manual payment.
                if (!SalesRecoverySnapshotPolicy.MustPreserveWhenCartIsEmpty(_pendingManualReference is not null, _pendingManualAmount is not null, _manualRecoveryNeedsReview))
                {
                    _recovery.Clear(_recoveryKey);
                    _saleRecoveryContext = null; // An emptied recovered cart must not tag a later, unrelated sale.
                }
                return true;
            }
            var payload = new SalesRecoveryPayload(Cart.Select(x => new RecoveryLine(x.Variant.Id, x.Quantity, x.UnitPrice)).ToList(), Discount, _operationKey, SelectedCustomer?.Id, _pendingManualReference, _pendingManualAmount, _saleRecoveryContext, _pendingManualPayments);
            _recovery.Save(_recoveryKey, "sales-cart", payload);
            return true;
        }
        catch (Exception ex) { Status = "ذخیره موقت عملیات ناموفق بود: " + ex.Message; return false; }
    }

    private void RestoreRecoverySnapshot()
    {
        var snapshot = _recovery.Get(_recoveryKey);
        if (snapshot is null || snapshot.OperationType != "sales-cart") return;
        try
        {
            var payload = _recovery.Deserialize<SalesRecoveryPayload>(snapshot);
            if (payload is null) { _manualRecoveryNeedsReview = true; Status = "اطلاعات بازیابی قابل خواندن نیست؛ برای جلوگیری از ثبت فروش تکراری، فروش مسدود شد."; return; }
            var hasPendingManualPayment = payload.PendingManualReference is not null || payload.PendingManualAmount is not null;
            _pendingManualPayments = payload.PendingManualPayments;
            if (hasPendingManualPayment)
            {
                var approval = _manualPaymentRecovery.GetApproval(snapshot);
                if (approval is not null)
                {
                    _manualPaymentApproval = approval;
                    _manualPaymentApproved = true;
                    _manualRecoveryNeedsReview = false;
                    _pendingManualReference = approval.BankReference;
                    _pendingManualAmount = approval.CardAmountToman;
                    _pendingManualPayments = approval.Payments.ToList();
                    _saleRecoveryContext = approval.RecoveryContext;
                }
            }
            if (payload.Lines.Count == 0)
            {
                if (hasPendingManualPayment)
                {
                    _pendingManualReference = payload.PendingManualReference;
                    _pendingManualAmount = payload.PendingManualAmount;
                    _manualRecoveryNeedsReview = true;
                    Status = "پرداخت دستی قبلی ثبت شده اما اقلام فاکتور در اطلاعات بازیابی وجود ندارد؛ فروش مسدود و اطلاعات حفظ شد.";
                    MessageBox.Show(Status, "تطبیق پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else _recovery.Clear(_recoveryKey);
                return;
            }
            if (hasPendingManualPayment)
            {
                _pendingManualReference = payload.PendingManualReference?.Trim().ToUpperInvariant();
                _pendingManualAmount = payload.PendingManualAmount;
                if (!_manualPaymentApproved)
                {
                    if (payload.Recovery?.RequiresManagerPaymentApproval == true)
                    {
                        _manualRecoveryNeedsReview = true;
                        Status = "این عملیات قبلاً با مسیر تأیید مدیر ثبت شده است؛ تأیید دائمی مدیر برای آن پیدا نشد و فروش مسدود می‌ماند.";
                        MessageBox.Show(Status, "بازیابی پرداخت دستی", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    if (payload.Recovery is not null &&
                        (payload.Recovery.ActorUserId != App.CurrentUser.UserId
                         || !string.Equals(payload.Recovery.ActorUsername, App.CurrentUser.Username, StringComparison.OrdinalIgnoreCase)
                         || payload.Recovery.ActorRole != App.CurrentUser.Role))
                    {
                        _manualRecoveryNeedsReview = true;
                        Status = "این عملیات بازیابی به کاربر دیگری تعلق دارد؛ فقط همان فروشنده می‌تواند آن را ادامه دهد.";
                        MessageBox.Show(Status, "محدودیت بازیابی", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    if (!CanRecoverManualPayment(payload))
                    {
                        _manualRecoveryNeedsReview = true;
                        Status = "مبلغ، ترکیب پرداخت یا قیمت‌های اصلی در اطلاعات بازیابی کامل و سازگار نیست؛ اطلاعات حفظ شد و ثبت فروش مسدود است.";
                        MessageBox.Show(Status, "بازیابی پرداخت دستی", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    var attestation = PromptManualPaymentRecoveryAttestation(
                        payload.PendingManualAmount!.Value, payload.PendingManualReference);
                    if (attestation is null)
                    {
                        _manualRecoveryNeedsReview = true;
                        Status = "بازیابی پرداخت دستی لغو شد؛ اطلاعات اصلی حفظ شده و تا تأیید رسید توسط فروشنده، ثبت فروش مسدود است.";
                        return;
                    }
                    _pendingManualReference = attestation.Value.Reference;
                    _pendingManualAmount = payload.PendingManualAmount;
                    _pendingManualPayments = payload.PendingManualPayments!.ToList();
                    _manualRecoveryNeedsReview = false;
                    _saleRecoveryContext = new SaleRecoveryContext(
                        App.CurrentUser.UserId, App.CurrentUser.Username, App.CurrentUser.Role,
                        "crash_snapshot", snapshot.CacheKey, attestation.Value.Reason);
                    Status = "فروشنده رسید فیزیکی، مبلغ و اقلام را تأیید کرد؛ همان پرداخت اصلی بدون کشیدن دوباره کارت آماده ثبت است. این پرداخت تأیید الکترونیکی دستگاه نیست.";
                }
                else Status = "مدیر پرداخت قبلی را تأیید کرده است؛ با ثبت فروش همان پرداخت بدون کشیدن دوباره کارت نهایی می‌شود.";
            }
            var answer = MessageBox.Show(
                hasPendingManualPayment
                    ? (_manualPaymentApproved
                        ? "مدیر رسید، مبلغ و اقلام را تأیید کرده است. با ثبت فروش، همان پرداخت نهایی می‌شود و کارتخوان دوباره استفاده نمی‌شود."
                        : "رسید فیزیکی، مبلغ و اقلام توسط فروشنده تأیید شده است. با ثبت فروش همان پرداخت استفاده می‌شود؛ کارتخوان را دوباره نکشید. این پرداخت تأیید الکترونیکی دستگاه نیست.")
                    : "یک سبد فروش نیمه‌تمام از اجرای قبلی پیدا شد. آیا بازیابی شود؟",
                "بازیابی عملیات نیمه‌تمام",
                hasPendingManualPayment ? MessageBoxButton.OK : MessageBoxButton.YesNo,
                hasPendingManualPayment ? MessageBoxImage.Warning : MessageBoxImage.Question);
            if (!hasPendingManualPayment && answer != MessageBoxResult.Yes) { _recovery.Clear(_recoveryKey); return; }
            if (!hasPendingManualPayment && payload.Recovery is not null)
                _saleRecoveryContext = payload.Recovery;
            else if (!hasPendingManualPayment)
            {
                var reason = PromptRecoveryReason();
                if (reason is null) return; // Keep the durable snapshot for a later authenticated recovery attempt.
                _saleRecoveryContext = new SaleRecoveryContext(App.CurrentUser.UserId, App.CurrentUser.Username, App.CurrentUser.Role, "crash_snapshot", snapshot.CacheKey, reason);
            }
            // Reuse the original idempotency key after a crash. If the sale committed
            // before the recovery cache was cleared, retry returns that invoice instead
            // of creating a second sale or decrementing stock again.
            if (!string.IsNullOrWhiteSpace(payload.OperationKey)) _operationKey = payload.OperationKey;
            if (!_manualPaymentApproved)
            {
                _pendingManualReference ??= payload.PendingManualReference?.Trim().ToUpperInvariant();
                _pendingManualAmount = payload.PendingManualAmount;
            }
            var recoveryLines = hasPendingManualPayment
                ? payload.Lines.Select(line => (VariantId: line.VariantId, Quantity: line.Quantity, UnitPriceToman: line.UnitPriceToman)).ToArray()
                : SalesRecoveryLinePolicy.Normalize(payload.Lines.Select(line => (line.VariantId, line.Quantity)))
                    .Select(line => (VariantId: line.VariantId, Quantity: line.Quantity, UnitPriceToman: (long?)null)).ToArray();
            _restoringRecovery = true;
            using var db = _database.OpenConnection();
            foreach (var line in recoveryLines)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT v.id,p.id,p.name,v.barcode,v.size,v.color,v.sale_price_toman,v.stock_quantity FROM variants v JOIN products p ON p.id=v.product_id WHERE v.id=$id AND v.is_active=1 AND p.is_active=1";
                cmd.Parameters.AddWithValue("$id", line.VariantId); using var r = cmd.ExecuteReader();
                if (!r.Read())
                {
                    if (hasPendingManualPayment) throw new InvalidOperationException("یکی از کالاهای فاکتور پرداخت‌شده دیگر فعال نیست؛ برای جلوگیری از مغایرت مالی، بازیابی خودکار متوقف شد.");
                    continue;
                }
                if (hasPendingManualPayment && line.UnitPriceToman is null)
                    throw new InvalidOperationException("قیمت اصلی یکی از اقلام در snapshot پرداخت ذخیره نشده است؛ برای جلوگیری از تغییر مبلغ، تأیید و ثبت این پرداخت ممکن نیست.");
                var restoredPrice = hasPendingManualPayment ? line.UnitPriceToman!.Value : r.GetInt64(6);
                var variant = new ProductVariant(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),restoredPrice,r.GetInt32(7));
                if (hasPendingManualPayment && variant.StockQuantity < line.Quantity)
                    throw new InvalidOperationException($"موجودی کالای «{variant.Name}» برای فاکتور پرداخت‌شده کافی نیست؛ برای جلوگیری از تغییر مبلغ و اقلام، بازیابی خودکار متوقف شد.");
                if (variant.StockQuantity > 0) Cart.Add(new CartLine { Variant = variant, Quantity = hasPendingManualPayment ? line.Quantity : Math.Min(line.Quantity, variant.StockQuantity) });
            }
            Discount = SalesRecoveryDiscountPolicy.Restore(payload.DiscountToman, Subtotal, hasPendingManualPayment);
            SelectedCustomer = payload.CustomerId is long customerId ? _customerService.GetById(customerId) : null;
            _restoringRecovery = false;
            if (Cart.Count == 0)
            {
                if (hasPendingManualPayment)
                {
                    _manualRecoveryNeedsReview = true;
                    Status = "پرداخت دستی قبلی نیازمند رسیدگی است؛ اطلاعات بازیابی حفظ شده و ثبت فروش جدید مسدود است.";
                    MessageBox.Show(Status, "نیاز به رسیدگی پرداخت", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else { _recovery.Clear(_recoveryKey); _saleRecoveryContext = null; Status = "سبد قبلی قابل بازیابی نبود؛ کالاها ممکن است غیرفعال یا ناموجود شده باشند."; }
            }
            else
            {
                Status = _manualPaymentApproved
                    ? $"مدیر پرداخت قبلی را تأیید کرده است؛ فاکتور ({Cart.Count} ردیف) آماده ثبت نهایی بدون کشیدن دوباره کارت است."
                    : _manualRecoveryNeedsReview
                        ? $"فاکتور دارای تلاش پرداخت دستی ({Cart.Count} ردیف) بازیابی شد؛ ثبت فروش تا تکمیل بررسی رسید مسدود است."
                        : _pendingManualReference is not null
                            ? $"فاکتور بازیابی‌شده ({Cart.Count} ردیف) با همان پرداخت دستی آماده ثبت است؛ کارتخوان را دوباره نکشید."
                            : $"سبد نیمه‌تمام بازیابی شد ({Cart.Count} ردیف).";
                SaveRecoverySnapshot();
            }
        }
        catch (Exception ex)
        {
            _restoringRecovery = false;
            // Fail closed: a damaged snapshot may contain a previously attested payment.
            // Keep the durable row and block all new sales until an operator reviews it.
            _manualRecoveryNeedsReview = true;
            Cart.Clear();
            Status = "بازیابی عملیات نیمه‌تمام متوقف شد: " + ex.Message;
            MessageBox.Show(Status + "\nاطلاعات بازیابی حفظ شده و تا بررسی مدیر، ثبت فروش جدید مسدود است.", "تطبیق عملیات", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private bool TryApplyManualPaymentApproval()
    {
        try
        {
            var snapshot = _recovery.Get(_recoveryKey);
            if (snapshot is null || snapshot.OperationType != "sales-cart") return false;
            var approval = _manualPaymentRecovery.GetApproval(snapshot);
            if (approval is null) return false;
            _manualPaymentApproval = approval;
            _manualPaymentApproved = true;
            _manualRecoveryNeedsReview = false;
            _pendingManualReference = approval.BankReference;
            _pendingManualAmount = approval.CardAmountToman;
            _pendingManualPayments = approval.Payments.ToList();
            _saleRecoveryContext = approval.RecoveryContext;
            Status = "مدیر پرداخت قبلی را تأیید کرده است؛ همان پرداخت بدون کشیدن دوباره کارت آماده ثبت نهایی است.";
            return true;
        }
        catch (Exception ex)
        {
            Status = "تأیید مدیر قابل استفاده نیست؛ فروش مسدود باقی ماند: " + ex.Message;
            return false;
        }
    }

    private static bool PaymentAllocationsMatch(IReadOnlyList<PaymentAllocation> actual, IReadOnlyList<PaymentAllocation> expected)
    {
        var left = actual.OrderBy(x => x.Method, StringComparer.Ordinal).ToArray();
        var right = expected.OrderBy(x => x.Method, StringComparer.Ordinal).ToArray();
        return left.Length == right.Length && left.Zip(right).All(pair =>
            pair.First.Method == pair.Second.Method && pair.First.AmountToman == pair.Second.AmountToman);
    }

    private void RefreshTotals() { OnPropertyChanged(nameof(Subtotal)); OnPropertyChanged(nameof(Total)); OnPropertyChanged(nameof(SubtotalDisplay)); OnPropertyChanged(nameof(TotalDisplay)); OnPropertyChanged(nameof(DiscountDisplay)); }
    public static string Money(long value) => value.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));
    public void Dispose() => _recoveryTimer.Stop();
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => execute(parameter);
}
