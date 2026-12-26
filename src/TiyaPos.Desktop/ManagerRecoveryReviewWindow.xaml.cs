using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TiyaPos.Services;
using TiyaPos.ViewModels;

namespace TiyaPos;

public sealed class ManagerRecoveryReviewWindow : Window
{
    private readonly RecoveryCacheService _recovery;
    private readonly ListBox _items = new() { MinWidth = 340 };
    private readonly TextBox _details = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new System.Windows.Media.FontFamily("Consolas")
    };
    private IReadOnlyList<RecoverySnapshot> _snapshots = [];
    private RecoverySnapshot? _selectedSnapshot;
    private readonly TextBox _reviewNote = new()
    {
        MinHeight = 62, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        ToolTip = "یادداشت مدیر؛ بین ۱۰ تا ۱۰۰۰ نویسه"
    };
    private readonly Button _saveNoteButton = new()
    {
        Content = "ثبت یادداشت حسابرسی", Padding = new Thickness(16,10,16,10),
        Margin = new Thickness(12,0,0,0), VerticalAlignment = VerticalAlignment.Stretch,
        IsEnabled = false
    };
    private readonly TextBox _manualReference = new()
    {
        MinWidth = 190, Height = 36, VerticalContentAlignment = VerticalAlignment.Center,
        ToolTip = "شماره پیگیری روی رسید فیزیکی"
    };
    private readonly CheckBox _approvalConfirm = new()
    {
        Content = "رسید فیزیکی، مبلغ و اقلام را بررسی کردم",
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12,0,12,0)
    };
    private readonly Button _approvePaymentButton = new()
    {
        Content = "تأیید مدیر و آماده‌سازی ثبت نهایی",
        Padding = new Thickness(16,10,16,10), IsEnabled = false
    };

    public ManagerRecoveryReviewWindow(RecoveryCacheService recovery)
    {
        _recovery = recovery;
        Title = "تطبیق عملیات بازیابی‌نشده | فقط مدیر";
        Width = 1050; Height = 680; MinWidth = 780; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FlowDirection = FlowDirection.RightToLeft;
        var root = new DockPanel { Margin = new Thickness(16) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,12) };
        header.Children.Add(new TextBlock
        {
            Text = "عملیات مالی نیمه‌تمام — فقط مشاهده، بدون حذف یا آزادسازی خودکار",
            FontSize = 17, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center
        });
        var refresh = new Button { Content = "به‌روزرسانی", Padding = new Thickness(14,7,14,7), Margin = new Thickness(16,0,0,0) };
        refresh.Click += (_, _) => LoadItems();
        header.Children.Add(refresh);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);

        var reviewPanel = new StackPanel { Margin = new Thickness(0,12,0,0) };
        var approvalRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,8) };
        approvalRow.Children.Add(new TextBlock { Text = "شماره پیگیری رسید:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,8,0) });
        approvalRow.Children.Add(_manualReference);
        approvalRow.Children.Add(_approvalConfirm);
        _approvePaymentButton.Click += (_, _) => ApproveManualPayment();
        approvalRow.Children.Add(_approvePaymentButton);
        reviewPanel.Children.Add(approvalRow);
        var noteRow = new Grid();
        noteRow.ColumnDefinitions.Add(new ColumnDefinition());
        noteRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _saveNoteButton.Click += (_, _) => SaveReviewNote();
        Grid.SetColumn(_saveNoteButton, 1);
        noteRow.Children.Add(_reviewNote);
        noteRow.Children.Add(_saveNoteButton);
        reviewPanel.Children.Add(noteRow);
        DockPanel.SetDock(reviewPanel, Dock.Bottom); root.Children.Add(reviewPanel);

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        Grid.SetColumn(_items, 0); Grid.SetColumn(_details, 1);
        _items.SelectionChanged += (_, _) => ShowSelected();
        split.Children.Add(_items); split.Children.Add(_details);
        root.Children.Add(split);
        Content = root;
        LoadItems();
    }

    private void LoadItems()
    {
        _selectedSnapshot = null;
        _saveNoteButton.IsEnabled = false;
        _approvePaymentButton.IsEnabled = false;
        _approvalConfirm.IsChecked = false;
        _manualReference.Clear();
        _reviewNote.Clear();
        _snapshots = _recovery.ListPending()
            .Where(x => x.OperationType == "sales-cart")
            .ToArray();
        _items.ItemsSource = _snapshots.Select(x =>
            $"{x.UpdatedAt.ToLocalTime():yyyy/MM/dd HH:mm:ss} | {x.CacheKey}").ToArray();
        _details.Text = _snapshots.Count == 0
            ? "هیچ عملیات فروش بازیابی‌نشده‌ای پیدا نشد."
            : "یک مورد را از فهرست انتخاب کنید تا جزئیات آن نمایش داده شود.";
        if (_items.Items.Count > 0) _items.SelectedIndex = 0;
    }

    private void ShowSelected()
    {
        if (_items.SelectedIndex < 0 || _items.SelectedIndex >= _snapshots.Count)
        {
            _selectedSnapshot = null;
            _saveNoteButton.IsEnabled = false;
            _approvePaymentButton.IsEnabled = false;
            _approvalConfirm.IsChecked = false;
            _manualReference.Clear();
            _reviewNote.Clear();
            _details.Text = _snapshots.Count == 0
                ? "هیچ عملیات فروش بازیابی‌نشده‌ای پیدا نشد."
                : "یک مورد را از فهرست انتخاب کنید تا جزئیات آن نمایش داده شود.";
            return;
        }
        var snapshot = _snapshots[_items.SelectedIndex];
        var previousCacheKey = _selectedSnapshot?.CacheKey;
        _selectedSnapshot = snapshot;
        _saveNoteButton.IsEnabled = App.CurrentUser.IsManager;
        _approvePaymentButton.IsEnabled = App.CurrentUser.IsManager;
        _approvalConfirm.IsChecked = false;
        // A draft note belongs to exactly one selected recovery operation. Never carry it
        // across a selection change where it could be accidentally attached to another sale.
        if (!string.Equals(previousCacheKey, snapshot.CacheKey, StringComparison.Ordinal))
            _reviewNote.Clear();
        var output = new StringBuilder();
        output.AppendLine("شناسه ذخیره: " + snapshot.CacheKey);
        output.AppendLine("نوع عملیات: " + snapshot.OperationType);
        output.AppendLine("آخرین ذخیره: " + snapshot.UpdatedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss"));
        output.AppendLine();
        try
        {
            using var json = JsonDocument.Parse(snapshot.PayloadJson);
            var root = json.RootElement;
            if (root.TryGetProperty("Lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
            {
                output.AppendLine("اقلام ذخیره‌شده و موجودی فعلی:");
                long subtotal = 0;
                foreach (var line in lines.EnumerateArray())
                {
                    var variantId = line.GetProperty("VariantId").GetInt64();
                    var quantity = line.GetProperty("Quantity").GetInt32();
                    var price = line.TryGetProperty("UnitPriceToman", out var priceElement) && priceElement.ValueKind == JsonValueKind.Number
                        ? priceElement.GetInt64() : (long?)null;
                    if (price is long unitPrice) subtotal = checked(subtotal + checked(unitPrice * quantity));
                    output.AppendLine($"  {DescribeVariant(variantId)} | تعداد فاکتور: {quantity} | قیمت واحد زمان فروش: {(price?.ToString("N0") ?? "ثبت نشده")} تومان");
                }
                var discount = root.TryGetProperty("DiscountToman", out var discountElement) && discountElement.ValueKind == JsonValueKind.Number
                    ? discountElement.GetInt64() : 0L;
                output.AppendLine($"جمع اقلام: {subtotal:N0} تومان | تخفیف: {discount:N0} تومان | جمع فاکتور: {Math.Max(0, subtotal - discount):N0} تومان");
            }
            output.AppendLine("تخفیف ثبت‌شده (تومان): " + Get(root, "DiscountToman"));
            if (root.TryGetProperty("PendingManualPayments", out var allocations) && allocations.ValueKind == JsonValueKind.Array)
            {
                output.AppendLine("ترکیب پرداخت ذخیره‌شده:");
                foreach (var allocation in allocations.EnumerateArray())
                    output.AppendLine($"  {Get(allocation, "Method")}: {Get(allocation, "AmountToman")} تومان");
            }
            output.AppendLine("شناسه عملیات: " + Get(root, "OperationKey"));
            output.AppendLine("شناسه مشتری: " + Get(root, "CustomerId"));
            output.AppendLine("مبلغ تلاش کارتخوان (تومان): " + Get(root, "PendingManualAmount"));
            output.AppendLine("شماره پیگیری ثبت‌شده: " + Get(root, "PendingManualReference"));
            _manualReference.Text = Get(root, "PendingManualReference") == "ثبت نشده" ? "" : Get(root, "PendingManualReference");
            var hasAmount = root.TryGetProperty("PendingManualAmount", out var amountElement)
                && amountElement.ValueKind == JsonValueKind.Number && amountElement.TryGetInt64(out var pendingAmount) && pendingAmount > 0;
            var hasPayments = root.TryGetProperty("PendingManualPayments", out var paymentArray)
                && paymentArray.ValueKind == JsonValueKind.Array && paymentArray.GetArrayLength() > 0;
            var hasPrices = root.TryGetProperty("Lines", out var priceLines) && priceLines.ValueKind == JsonValueKind.Array
                && priceLines.EnumerateArray().All(line => line.TryGetProperty("UnitPriceToman", out var price) && price.ValueKind == JsonValueKind.Number);
            var existingApproval = new ManualPaymentRecoveryService(App.Database).GetApproval(snapshot);
            if (existingApproval is not null)
            {
                _manualReference.Text = existingApproval.BankReference;
                output.AppendLine();
                output.AppendLine($"تأیید مدیر: {existingApproval.ManagerUsername} | {existingApproval.ApprovedAt.ToLocalTime():yyyy/MM/dd HH:mm:ss}");
                output.AppendLine("شرح تأیید: " + existingApproval.ReviewNote);
                _approvePaymentButton.IsEnabled = false;
            }
            else _approvePaymentButton.IsEnabled = App.CurrentUser.IsManager && hasAmount && hasPayments && hasPrices;
            output.AppendLine();
            output.AppendLine("JSON کامل:");
            output.AppendLine(snapshot.PayloadJson);
        }
        catch (Exception ex)
        {
            _approvePaymentButton.IsEnabled = false;
            output.AppendLine("خواندن جزئیات ممکن نیست؛ داده اصلی حفظ شده است.");
            output.AppendLine(ex.Message);
        }
        _details.Text = output.ToString();
    }

    private void ApproveManualPayment()
    {
        if (!App.CurrentUser.IsManager)
        {
            MessageBox.Show("تأیید پرداخت بازیابی‌شده فقط برای مدیر مجاز است.");
            return;
        }
        if (_selectedSnapshot is null)
        {
            MessageBox.Show("ابتدا یک عملیات بازیابی‌نشده را انتخاب کنید.");
            return;
        }
        if (_approvalConfirm.IsChecked != true)
        {
            MessageBox.Show("برای ثبت تأیید، ابتدا بررسی رسید فیزیکی، مبلغ و اقلام را صریحاً تأیید کنید.");
            return;
        }
        try
        {
            var approval = new ManualPaymentRecoveryService(App.Database)
                .Approve(App.CurrentUser, _selectedSnapshot, _manualReference.Text, _reviewNote.Text);
            MessageBox.Show(
                $"تأیید مدیر ثبت شد.\nمبلغ کارتخوان: {SalesViewModel.Money(approval.CardAmountToman)} تومان\nشماره پیگیری: {approval.BankReference}\n\nفروشنده پس از ورود به همان حساب می‌تواند «ثبت فروش» را بزند. همان ترکیب پرداخت استفاده می‌شود و کارتخوان دوباره کشیده نمی‌شود.\n\nاین اقدام هنوز فروش، پرداخت یا موجودی را ثبت/تغییر نداده است.",
                "تأیید پرداخت بازیابی‌شده", MessageBoxButton.OK, MessageBoxImage.Information);
            _approvePaymentButton.IsEnabled = false;
            _approvalConfirm.IsChecked = false;
            LoadItems();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "تأیید پرداخت ناموفق بود", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveReviewNote()
    {
        if (!App.CurrentUser.IsManager)
        {
            MessageBox.Show("ثبت یادداشت تطبیق فقط برای مدیر مجاز است.");
            return;
        }
        if (_selectedSnapshot is null)
        {
            MessageBox.Show("ابتدا یک عملیات بازیابی‌نشده را انتخاب کنید.");
            return;
        }
        try
        {
            new RecoveryReviewService(App.Database).RecordReviewNote(App.CurrentUser, _selectedSnapshot, _reviewNote.Text);
            MessageBox.Show("یادداشت مدیر در سابقه حسابرسی ثبت شد. اطلاعات بازیابی و وضعیت فروش تغییری نکرد.");
            _reviewNote.Clear();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "ثبت یادداشت ناموفق بود", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string DescribeVariant(long variantId)
    {
        using var db = App.Database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT p.name,v.barcode,v.size,v.color,v.stock_quantity,v.is_active,p.is_active
            FROM variants v JOIN products p ON p.id=v.product_id WHERE v.id=$id
            """;
        cmd.Parameters.AddWithValue("$id", variantId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return $"شناسه تنوع {variantId} | کالا در پایگاه داده پیدا نشد";
        var attributes = string.Join(" / ", new[] {
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(2) ? null : reader.GetString(2)
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var state = reader.GetInt32(5) == 1 && reader.GetInt32(6) == 1 ? "فعال" : "غیرفعال";
        return $"کالا: {reader.GetString(0)} | بارکد: {reader.GetString(1)} | ویژگی: {attributes} | موجودی فعلی: {reader.GetInt32(4)} | {state}";
    }

    private static string Get(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.ToString() : "ثبت نشده";
}
