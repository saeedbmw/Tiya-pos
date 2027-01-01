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
    private string _selectedCategory = "همه";
    private long _discount;
    private string _discountInput = "";
    private bool _discountInputValid = true;
    private string _status = "آماده ثبت فروش";
    private string _operationKey = Guid.NewGuid().ToString("N");
    private string? _invoiceNumber;
    private bool _preserveInvoiceOnEmpty;
    private CustomerRecord? _selectedCustomer;
    public CustomerRecord? SelectedCustomer { get => _selectedCustomer; private set { _selectedCustomer = value; OnPropertyChanged(); OnPropertyChanged(nameof(CustomerDisplay)); SaveRecoverySnapshot(); } }
    public string? InvoiceNumber { get => _invoiceNumber; private set { if (_invoiceNumber == value) return; _invoiceNumber = value; OnPropertyChanged(); OnPropertyChanged(nameof(InvoiceNumberDisplay)); } }
    public string InvoiceNumberDisplay => InvoiceNumber ?? "—";
    public string CustomerDisplay => SelectedCustomer is null ? "بدون مشتری انتخاب‌شده" : $"{SelectedCustomer.FullName} | {SelectedCustomer.Mobile}";
    private readonly CustomerService _customerService;
    private readonly ShiftService _shiftService;
    private long? _activeShiftId;
    public ObservableCollection<ProductGroup> Products { get; } = [];
    public int TotalProductsCount { get; private set; }
    public int LowStockCount { get; private set; }
    public ObservableCollection<CartLine> Cart { get; } = [];
    public ObservableCollection<OpenCartService.OpenCartSummary> OpenCarts { get; } = [];
    public OpenCartService.OpenCartSummary? SelectedOpenCart
    { get => _selectedOpenCart; set { _selectedOpenCart = value; OnPropertyChanged(); } }
    public string SearchText { get => _searchText; set { _searchText = value; OnPropertyChanged(); Search(); } }
    public string SelectedCategory { get => _selectedCategory; set { var next = string.IsNullOrWhiteSpace(value) ? "همه" : value.Trim(); if (_selectedCategory == next) return; _selectedCategory = next; OnPropertyChanged(); Search(); } }
    public long Discount { get => _discount; set { _discount = Math.Max(0, value); _discountInput = _discount.ToString(CultureInfo.InvariantCulture); OnPropertyChanged(); OnPropertyChanged(nameof(DiscountInput)); OnPropertyChanged(nameof(Total)); OnPropertyChanged(nameof(TotalDisplay)); OnPropertyChanged(nameof(DiscountDisplay)); SaveRecoverySnapshot(); } }
    public string DiscountInput { get => _discountInput; set { _discountInput = value ?? ""; OnPropertyChanged(); var digits = new System.Text.StringBuilder(); foreach (var c in _discountInput) { if (c >= '0' && c <= '9') digits.Append(c); else if (c >= '\u06F0' && c <= '\u06F9') digits.Append((char)('0' + c - '\u06F0')); else if (c >= '\u0660' && c <= '\u0669') digits.Append((char)('0' + c - '\u0660')); else if (c != ',' && c != '\u066C' && c != ' ' && c != '\u200F') { _discountInputValid = false; Status = "مبلغ تخفیف نامعتبر است."; return; } } if (digits.Length == 0) { _discountInputValid = true; _discount = 0; OnPropertyChanged(nameof(Discount)); OnPropertyChanged(nameof(Total)); OnPropertyChanged(nameof(TotalDisplay)); OnPropertyChanged(nameof(DiscountDisplay)); SaveRecoverySnapshot(); } else if (long.TryParse(digits.ToString(), out var amount)) { _discountInputValid = true; _discount = amount; OnPropertyChanged(nameof(Discount)); OnPropertyChanged(nameof(Total)); OnPropertyChanged(nameof(TotalDisplay)); OnPropertyChanged(nameof(DiscountDisplay)); SaveRecoverySnapshot(); } else { _discountInputValid = false; Status = "مبلغ تخفیف نامعتبر است."; } } }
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
        _database = database; _sales = new SalesService(database); _openCarts = new OpenCartService(database); _recovery = new RecoveryCacheService(database); _recoveryKey = $"sales-cart-user-{App.CurrentUser.UserId}"; _customerService = new CustomerService(database); _shiftService = new ShiftService(database); _activeShiftId = _shiftService.GetOpenShiftId(App.CurrentUser);
        AddProductCommand = new RelayCommand(p => ChooseVariant((ProductGroup)p!));
        IncreaseCommand = new RelayCommand(p => ChangeQuantity((CartLine)p!, 1));
        DecreaseCommand = new RelayCommand(p => ChangeQuantity((CartLine)p!, -1));
        RemoveCommand = new RelayCommand(p => { Cart.Remove((CartLine)p!); RefreshTotals(); });
        CheckoutCashCommand = new RelayCommand(_ => OpenPaymentDialog());
        SuspendCartCommand = new RelayCommand(_ => SuspendCart(), _ => Cart.Count > 0);
        ResumeCartCommand = new RelayCommand(_ => ResumeSelectedCart());
        SelectCustomerCommand = new RelayCommand(_ => SelectCustomer());
        CheckoutCardCommand = new RelayCommand(_ => OpenPaymentDialog());
        Cart.CollectionChanged += (_, _) =>
        {
            if (Cart.Count == 0 && !_preserveInvoiceOnEmpty && InvoiceNumber is not null)
            {
                new InvoiceNumberService(_database).Release(_operationKey);
                InvoiceNumber = null;
                _operationKey = Guid.NewGuid().ToString("N");
            }
            RefreshTotals(); SaveRecoverySnapshot();
        };
        _recoveryTimer = new DispatcherTimer { Interval = _recovery.CheckpointInterval };
        _recoveryTimer.Tick += (_, _) => SaveRecoverySnapshot();
        _recoveryTimer.Start();
        RestoreRecoverySnapshot();
        RefreshOpenCarts(); Search();
    }

    private void Search()
    {
        Products.Clear();
        using var db = _database.OpenConnection();
        using (var summary = db.CreateCommand())
        {
            summary.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM products WHERE is_active=1),
                    (SELECT COUNT(*) FROM variants v JOIN products p ON p.id=v.product_id
                     WHERE v.is_active=1 AND p.is_active=1 AND v.stock_quantity <= v.min_stock_quantity)
                """;
            using var totals = summary.ExecuteReader();
            if (totals.Read())
            {
                TotalProductsCount = Convert.ToInt32(totals.GetInt64(0));
                LowStockCount = Convert.ToInt32(totals.GetInt64(1));
            }
        }
        OnPropertyChanged(nameof(TotalProductsCount));
        OnPropertyChanged(nameof(LowStockCount));
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.name, v.id, v.product_id, v.barcode, v.size, v.color,
                   v.sale_price_toman, v.stock_quantity
            FROM products p JOIN variants v ON v.product_id=p.id
            WHERE v.is_active=1 AND p.is_active=1
              AND ($category='همه' OR COALESCE(p.category,'')=$category)
              AND ($q='' OR p.name LIKE $like OR v.barcode LIKE $like OR v.size LIKE $like
                   OR v.color LIKE $like OR (COALESCE(v.color,'') || ' ' || COALESCE(v.size,'')) LIKE $like)
            ORDER BY p.name, v.color, v.size LIMIT 500
            """;
        cmd.Parameters.AddWithValue("$category", SelectedCategory);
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

    public bool TryScanBarcode(string barcode)
    {
        barcode = barcode.Trim(); if (barcode.Length == 0) return false;
        using var db = _database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT p.name,v.id,v.product_id,v.barcode,v.size,v.color,v.sale_price_toman,v.stock_quantity FROM variants v JOIN products p ON p.id=v.product_id WHERE v.barcode=$b AND v.is_active=1 AND p.is_active=1 LIMIT 1";
        cmd.Parameters.AddWithValue("$b",barcode); using var r=cmd.ExecuteReader();
        if (!r.Read()) { Status="بارکد پیدا نشد."; return false; }
        var v=new ProductVariant(r.GetInt64(1),r.GetInt64(2),r.GetString(0),r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.GetInt64(6),r.GetInt32(7));
        if(v.StockQuantity<1 || (Cart.FirstOrDefault(x=>x.Variant.Id==v.Id)?.Quantity ?? 0)>=v.StockQuantity){Status="موجودی کافی نیست.";return false;} Add(v); return true;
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
        if (variant.StockQuantity < 1) { Status = "این تنوع موجودی ندارد."; return; }
        if (Cart.Count == 0 && InvoiceNumber is null)
        {
            try { InvoiceNumber = new InvoiceNumberService(_database).Reserve(_operationKey); }
            catch (Exception ex) { Status = "تخصیص شماره فاکتور ناموفق بود: " + ex.Message; return; }
        }
        var existing = Cart.FirstOrDefault(x => x.Variant.Id == variant.Id);
        if (existing is not null) { if (existing.Quantity < variant.StockQuantity) existing.Quantity++; else Status = "بیشتر از موجودی قابل افزودن نیست."; }
        else Cart.Add(new CartLine { Variant = variant });
        Status = $"{variant.Name} به سبد اضافه شد."; RefreshTotals(); SaveRecoverySnapshot();
    }

    private void ChangeQuantity(CartLine line, int delta)
    {
        if (delta < 0 && line.Quantity == 1) Cart.Remove(line);
        else if (delta < 0 && line.Quantity > 1) line.Quantity--;
        else if (delta > 0 && line.Quantity < line.AvailableStock) line.Quantity += delta;
        else if (delta > 0) Status = "موجودی این تنوع کافی نیست.";
        RefreshTotals(); SaveRecoverySnapshot();
    }

    private void SuspendCart()
    {
        try
        {
            _openCartId = _openCarts.Save(Cart.ToArray(), Discount, _openCartId, SelectedCustomer?.Id, InvoiceNumber, _operationKey);
            _preserveInvoiceOnEmpty = true;
            try { Cart.Clear(); } finally { _preserveInvoiceOnEmpty = false; }
            InvoiceNumber = null; _operationKey = Guid.NewGuid().ToString("N");
            Discount = 0; SelectedCustomer = null; _openCartId = null; _recovery.Clear(_recoveryKey);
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
        try
        {
            if (SelectedOpenCart is null) { Status = "فاکتور بازی وجود ندارد."; return; }
            if (Cart.Count > 0)
            {
                if (_openCartId is null) { Status = "ابتدا فاکتور جاری را ذخیره کنید تا اطلاعات آن از بین نرود."; return; }
                _openCartId = _openCarts.Save(Cart.ToArray(), Discount, _openCartId, SelectedCustomer?.Id, InvoiceNumber, _operationKey);
                if (SelectedOpenCart.Id == _openCartId)
                {
                    Status = "همین فاکتور در حال استفاده است و شماره آن حفظ شد.";
                    return;
                }
                _preserveInvoiceOnEmpty = true;
                try { Cart.Clear(); } finally { _preserveInvoiceOnEmpty = false; }
                InvoiceNumber = null;
                _operationKey = Guid.NewGuid().ToString("N");
                Discount = 0;
                SelectedCustomer = null;
                _openCartId = null;
            }
            var saved = _openCarts.LoadWithInvoiceDetails(SelectedOpenCart.Id);
            if (saved is null) { RefreshOpenCarts(); Status = "فاکتور انتخاب‌شده دیگر وجود ندارد."; return; }
            _openCartId = saved.Value.Id;
            _operationKey = ResolveRecoveryOperationKey(saved.Value.OperationKey);
            InvoiceNumber = saved.Value.InvoiceNumber ?? new InvoiceNumberService(_database).Reserve(_operationKey);
            foreach (var line in saved.Value.Lines) Cart.Add(line);
            Discount = Math.Min(saved.Value.Discount, Subtotal);
            SelectedCustomer = saved.Value.CustomerId is long customerId ? _customerService.GetById(customerId) : null;
            RefreshOpenCarts();
            Status = "فاکتور انتخاب‌شده بازیابی شد. نسخه ذخیره‌شده تا ثبت موفق فروش حفظ می‌شود.";
        }
        catch (Exception ex) { Status = $"بازیابی فاکتور ناموفق بود: {ex.Message}"; }
    }

    private void SelectCustomer()
    {
        var dialog = new CustomerWindow(_customerService, App.CurrentUser, _recovery) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() == true) { SelectedCustomer = dialog.SelectedCustomer; Status = SelectedCustomer is null ? "فروش بدون اتصال به مشتری انجام می‌شود." : $"مشتری {SelectedCustomer.FullName} انتخاب شد."; }
    }

    private void OpenPaymentDialog()
    {
        if (!_discountInputValid || Discount > Subtotal) { Status = "مبلغ تخفیف معتبر نیست یا بیشتر از جمع کالاهاست."; return; }
        if (Cart.Count == 0) { Status = "سبد خرید خالی است."; return; }
        var dialog = new PaymentWindow(Total, App.Database) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true) return;
        Checkout(dialog.Allocations);
    }

    private void Checkout(IReadOnlyList<PaymentAllocation> payments)
    {
        try
        {
            _activeShiftId = _shiftService.GetOpenShiftId(App.CurrentUser);
            if (_activeShiftId is null) throw new InvalidOperationException("برای ثبت فروش ابتدا باید شیفت خود را از دکمه «شیفت و صندوق» باز کنید.");
            var paidTotal = Total;
            var invoice = _sales.CommitSale(Cart.ToArray(), Discount, payments, _operationKey, SelectedCustomer?.Id, _activeShiftId, App.CurrentUser.Username);
            if (_openCartId is not null) _openCarts.Delete(_openCartId);
            _openCartId = null; Cart.Clear(); Discount = 0; _recovery.Clear(_recoveryKey); RefreshOpenCarts(); _operationKey = Guid.NewGuid().ToString("N"); Search(); SelectedCustomer = null; Status = $"فاکتور {invoice} با موفقیت ثبت شد.";
            var printAnswer = MessageBox.Show($"فاکتور {invoice} ثبت شد.\nمبلغ: {Money(paidTotal)} تومان\nروش‌ها: {string.Join("، ", payments.Select(x => $"{x.Method}: {Money(x.AmountToman)}"))}\n\nآیا رسید فروش چاپ شود؟", "چاپ رسید", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (printAnswer == MessageBoxResult.Yes)
            {
                try { new ReceiptPrintingService(_database).PrintReceipt(invoice, App.CurrentUser.Username); Status = $"رسید فاکتور {invoice} به چاپگر ارسال شد."; }
                catch (Exception printError) { Status = $"فروش ثبت شد؛ چاپ رسید ناموفق بود: {printError.Message}"; MessageBox.Show(printError.Message, "چاپ رسید ناموفق", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        }
        catch (Exception ex) { Status = ex.Message; MessageBox.Show(ex.Message, "ثبت فروش ناموفق", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    internal sealed record RecoveryLine(long VariantId, int Quantity);
    internal sealed record SalesRecoveryPayload(List<RecoveryLine> Lines, long DiscountToman, string? OperationKey = null, long? CustomerId = null, string? OpenCartId = null, string? InvoiceNumber = null);

    internal static string ResolveRecoveryOperationKey(string? operationKey) =>
        !string.IsNullOrWhiteSpace(operationKey) && operationKey.Length <= 128
            ? operationKey
            : Guid.NewGuid().ToString("N");

    private void SaveRecoverySnapshot()
    {
        if (_restoringRecovery) return;
        try
        {
            if (Cart.Count == 0) { _recovery.Clear(_recoveryKey); return; }
            var payload = new SalesRecoveryPayload(Cart.Select(x => new RecoveryLine(x.Variant.Id, x.Quantity)).ToList(), Discount, _operationKey, SelectedCustomer?.Id, _openCartId, InvoiceNumber);
            _recovery.Save(_recoveryKey, "sales-cart", payload);
        }
        catch (Exception ex) { Status = "ذخیره موقت عملیات ناموفق بود: " + ex.Message; }
    }

    private void RestoreRecoverySnapshot()
    {
        var snapshot = _recovery.Get(_recoveryKey);
        if (snapshot is null || snapshot.OperationType != "sales-cart") return;
        try
        {
            var payload = _recovery.Deserialize<SalesRecoveryPayload>(snapshot);
            if (payload is null || payload.Lines.Count == 0) { if (payload?.OperationKey is not null) new InvoiceNumberService(_database).Release(payload.OperationKey); _recovery.Clear(_recoveryKey); _operationKey = ResolveRecoveryOperationKey(null); return; }
            var committedInvoice = _sales.FindCommittedInvoiceByOperationKey(payload.OperationKey);
            if (committedInvoice is not null)
            {
                _recovery.Clear(_recoveryKey);
                _operationKey = ResolveRecoveryOperationKey(null);
                Status = $"فاکتور {committedInvoice} در اجرای قبلی ثبت شده است؛ از ثبت مجدد آن جلوگیری شد.";
                MessageBox.Show(Status, "بازیابی فروش", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var answer = MessageBox.Show("یک سبد فروش نیمه‌تمام از اجرای قبلی پیدا شد. آیا بازیابی شود؟", "بازیابی عملیات نیمه‌تمام", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) { if (payload.OperationKey is not null) new InvoiceNumberService(_database).Release(payload.OperationKey); _recovery.Clear(_recoveryKey); _operationKey = ResolveRecoveryOperationKey(null); return; }
            _operationKey = ResolveRecoveryOperationKey(payload.OperationKey);
            InvoiceNumber = payload.InvoiceNumber ?? new InvoiceNumberService(_database).Reserve(_operationKey);
            _openCartId = payload.OpenCartId;
            _restoringRecovery = true;
            SelectedCustomer = payload.CustomerId is long customerId ? _customerService.GetById(customerId) : null;
            using var db = _database.OpenConnection();
            foreach (var line in payload.Lines)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT v.id,p.id,p.name,v.barcode,v.size,v.color,v.sale_price_toman,v.stock_quantity FROM variants v JOIN products p ON p.id=v.product_id WHERE v.id=$id AND v.is_active=1 AND p.is_active=1";
                cmd.Parameters.AddWithValue("$id", line.VariantId); using var r = cmd.ExecuteReader();
                if (!r.Read()) continue;
                var variant = new ProductVariant(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.GetInt64(6),r.GetInt32(7));
                if (variant.StockQuantity > 0) Cart.Add(new CartLine { Variant = variant, Quantity = Math.Min(line.Quantity, variant.StockQuantity) });
            }
            Discount = Math.Min(payload.DiscountToman, Subtotal);
            _restoringRecovery = false;
            if (Cart.Count == 0) { new InvoiceNumberService(_database).Release(_operationKey); InvoiceNumber = null; _recovery.Clear(_recoveryKey); _operationKey = ResolveRecoveryOperationKey(null); Status = "سبد قبلی قابل بازیابی نبود؛ کالاها ممکن است غیرفعال یا ناموجود شده باشند."; }
            else { Status = $"سبد نیمه‌تمام بازیابی شد ({Cart.Count} ردیف)."; SaveRecoverySnapshot(); }
        }
        catch (Exception ex) { _restoringRecovery = false; Status = "بازیابی سبد نیمه‌تمام ناموفق بود: " + ex.Message; }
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