using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Threading;
using TiyaPos.Services;

namespace TiyaPos;

public partial class InventoryWindow : Window
{
    public sealed record PurchaseDraftRow(long VariantId,string Label,int Quantity,long UnitCostToman)
    { public long LineTotal => checked(Quantity*UnitCostToman); }
    private readonly ObservableCollection<PurchaseDraftRow> _purchaseLines = new();
    private readonly InventoryService _service;
    private InventoryRow? _selected;
    private readonly RecoveryCacheService _recovery;
    private readonly string _recoveryKey;
    private readonly DispatcherTimer _recoveryTimer;
    private bool _restoring;
    private string _purchaseOperationKey=Guid.NewGuid().ToString("N");
    private string _stocktakeOperationKey=Guid.NewGuid().ToString("N");
    private string _adjustmentOperationKey=Guid.NewGuid().ToString("N");
    private string _supplierPaymentOperationKey=Guid.NewGuid().ToString("N");
    private sealed record InventoryDraft(string? ProductName,string? Category,string? Barcode,string? Size,string? Color,string? SalePrice,string? PurchasePrice,string? OpeningStock,string? MinimumStock,long? SelectedVariantId,string? SupplierName,string? SupplierMobile,string? SupplierNote,long? SupplierId,string? SupplierInvoice,string? PurchaseQuantity,string? PurchaseUnitCost,PurchaseDraftRow[] PurchaseLines,string? AdjustmentDelta,string? AdjustmentReason,int AdjustmentDirectionIndex,int AdjustmentCategoryIndex,string? CountedQuantity,string? StocktakeNote,string? DefectiveQuantity,string? DefectiveReason,string? SupplierPaymentAmount,string? SupplierCashPercent,string? SupplierPaymentMethod,string? SupplierPaymentReference,string? SupplierCheckDueDate,string? SupplierCheckImagePath,string PurchaseOperationKey,string StocktakeOperationKey,string SupplierPaymentOperationKey,string AdjustmentOperationKey);
    public InventoryWindow(PosDatabase database)
    {
        InitializeComponent();
        WindowLayoutService.ApplyFixed(this, 1480, 900); _service=new InventoryService(database,App.CurrentUser); _recovery=new RecoveryCacheService(database); _recoveryKey=$"inventory-draft-user-{App.CurrentUser.UserId}"; PurchaseDraftGrid.ItemsSource=_purchaseLines; LoadSuppliers(); RefreshRows(); RefreshStockAlerts();
        foreach(var box in new[]{ProductName,Category,Barcode,Size,Color,SalePrice,PurchasePrice,OpeningStock,MinimumStock,SupplierName,SupplierMobile,SupplierNote,PurchaseQuantity,PurchaseUnitCost,SupplierInvoice,AdjustmentDelta,AdjustmentReason,CountedQuantity,StocktakeNote,DefectiveQuantity,DefectiveReason,SupplierPaymentAmount,SupplierCashPercent,SupplierPaymentReference,SupplierCheckDueDate,SupplierCheckImagePath}) box.TextChanged += DraftField_Changed;
        _purchaseLines.CollectionChanged += (_,_) => SaveRecovery();
        SupplierCombo.SelectionChanged += (_,_)=>SaveRecovery();
        AdjustmentDirection.SelectionChanged += (_,_)=>SaveRecovery();
        AdjustmentReasonCategory.SelectionChanged += (_,_)=>SaveRecovery();
        _recoveryTimer=new DispatcherTimer { Interval=_recovery.CheckpointInterval }; _recoveryTimer.Tick += (_,_)=>SaveRecovery(); _recoveryTimer.Start();
        RestoreRecovery();
        Closed += (_,_)=>{SaveRecovery();_recoveryTimer.Stop();};
    }
    private void DraftField_Changed(object sender,TextChangedEventArgs e){if(IsLoaded && !_restoring) SaveRecovery();}
    private InventoryDraft CaptureDraft() => new(ProductName.Text,Category.Text,Barcode.Text,Size.Text,Color.Text,SalePrice.Text,PurchasePrice.Text,OpeningStock.Text,MinimumStock.Text,_selected?.VariantId,SupplierName.Text,SupplierMobile.Text,SupplierNote.Text,SupplierCombo.SelectedValue is long sid?sid:null,SupplierInvoice.Text,PurchaseQuantity.Text,PurchaseUnitCost.Text,_purchaseLines.ToArray(),AdjustmentDelta.Text,AdjustmentReason.Text,AdjustmentDirection.SelectedIndex,AdjustmentReasonCategory.SelectedIndex,CountedQuantity.Text,StocktakeNote.Text,DefectiveQuantity.Text,DefectiveReason.Text,SupplierPaymentAmount.Text,SupplierCashPercent.Text,null,SupplierPaymentReference.Text,SupplierCheckDueDate.Text,SupplierCheckImagePath.Text,_purchaseOperationKey,_stocktakeOperationKey,_supplierPaymentOperationKey,_adjustmentOperationKey);
    private void SaveRecovery(){if(_restoring || !IsLoaded)return; try{var draft=CaptureDraft();var hasData=_purchaseLines.Count>0 || new[]{draft.ProductName,draft.Category,draft.Barcode,draft.Size,draft.Color,draft.SalePrice,draft.PurchasePrice,draft.SupplierName,draft.SupplierMobile,draft.SupplierNote,draft.SupplierInvoice,draft.PurchaseUnitCost,draft.AdjustmentDelta,draft.AdjustmentReason,draft.CountedQuantity,draft.StocktakeNote,draft.DefectiveQuantity,draft.DefectiveReason,draft.SupplierPaymentAmount,draft.SupplierCashPercent,draft.SupplierPaymentReference,draft.SupplierCheckDueDate,draft.SupplierCheckImagePath}.Any(x=>!string.IsNullOrWhiteSpace(x));if(hasData)_recovery.Save(_recoveryKey,"inventory-workflow",draft);else _recovery.Clear(_recoveryKey);}catch(Exception ex){StatusText.Text="ذخیره موقت انجام نشد: "+ex.Message;}}
    private static string FormatRecoveryTimestamp(DateTime value) => value == default ? "زمان نامشخص" : value.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);
    private void RestoreRecovery(){var snapshot=_recovery.Get(_recoveryKey);if(snapshot is null)return;var draft=_recovery.Deserialize<InventoryDraft>(snapshot);if(draft is null)return;var answer=MessageBox.Show($"اطلاعات نیمه‌تمام انبار از {FormatRecoveryTimestamp(snapshot.UpdatedAt)} پیدا شد. بازیابی شود؟","بازیابی عملیات انبار",MessageBoxButton.YesNo,MessageBoxImage.Question);if(answer!=MessageBoxResult.Yes){_recovery.Clear(_recoveryKey);return;} _restoring=true;try{
        if(draft.SelectedVariantId is long selectedId){var index=_service.Search("").ToList().FindIndex(x=>x.VariantId==selectedId);if(index>=0)InventoryGrid.SelectedIndex=index;} ProductName.Text=draft.ProductName??"";Category.Text=draft.Category??"";Barcode.Text=draft.Barcode??"";Size.Text=draft.Size??"";Color.Text=draft.Color??"";SalePrice.Text=draft.SalePrice??"";PurchasePrice.Text=draft.PurchasePrice??"";OpeningStock.Text=draft.OpeningStock??"0";MinimumStock.Text=draft.MinimumStock??"0";SupplierName.Text=draft.SupplierName??"";SupplierMobile.Text=draft.SupplierMobile??"";SupplierNote.Text=draft.SupplierNote??"";
        SupplierInvoice.Text=draft.SupplierInvoice??"";PurchaseQuantity.Text=draft.PurchaseQuantity??"1";PurchaseUnitCost.Text=draft.PurchaseUnitCost??"";_purchaseLines.Clear();foreach(var line in draft.PurchaseLines??[])_purchaseLines.Add(line);if(draft.SupplierId is long supplierId)SupplierCombo.SelectedValue=supplierId;
        AdjustmentDelta.Text=draft.AdjustmentDelta??"";AdjustmentReason.Text=draft.AdjustmentReason??"";AdjustmentDirection.SelectedIndex=draft.AdjustmentDirectionIndex is >=0 and <=1?draft.AdjustmentDirectionIndex:0;AdjustmentReasonCategory.SelectedIndex=draft.AdjustmentCategoryIndex is >=0 and <=5?draft.AdjustmentCategoryIndex:3;CountedQuantity.Text=draft.CountedQuantity??"";StocktakeNote.Text=draft.StocktakeNote??"";DefectiveQuantity.Text=draft.DefectiveQuantity??"";DefectiveReason.Text=draft.DefectiveReason??"";SupplierPaymentAmount.Text=draft.SupplierPaymentAmount??"";SupplierCashPercent.Text=draft.SupplierCashPercent??"90";SupplierPaymentReference.Text=draft.SupplierPaymentReference??"";SupplierCheckDueDate.Text=draft.SupplierCheckDueDate??"";SupplierCheckImagePath.Text=draft.SupplierCheckImagePath??"";_purchaseOperationKey=string.IsNullOrWhiteSpace(draft.PurchaseOperationKey)?Guid.NewGuid().ToString("N"):draft.PurchaseOperationKey;_stocktakeOperationKey=string.IsNullOrWhiteSpace(draft.StocktakeOperationKey)?Guid.NewGuid().ToString("N"):draft.StocktakeOperationKey;_supplierPaymentOperationKey=string.IsNullOrWhiteSpace(draft.SupplierPaymentOperationKey)?Guid.NewGuid().ToString("N"):draft.SupplierPaymentOperationKey;_adjustmentOperationKey=string.IsNullOrWhiteSpace(draft.AdjustmentOperationKey)?Guid.NewGuid().ToString("N"):draft.AdjustmentOperationKey;

        StatusText.Text="اطلاعات نیمه‌تمام انبار بازیابی شد؛ پیش از ثبت نهایی مقادیر را بررسی کنید.";
    }finally{_restoring=false;}}
    private void ClearRecovery(){_recovery.Clear(_recoveryKey);}
    private static long Long(TextBox box,string label,bool allowEmpty=false)
    { if(allowEmpty && string.IsNullOrWhiteSpace(box.Text)) return -1; if(!long.TryParse(NormalizeDigits(box.Text),NumberStyles.Integer,CultureInfo.InvariantCulture,out var value)) throw new InvalidOperationException($"{label} باید عدد صحیح باشد."); return value; }
    private static int Int(TextBox box,string label)
    { if(!int.TryParse(NormalizeDigits(box.Text),NumberStyles.Integer,CultureInfo.InvariantCulture,out var value)) throw new InvalidOperationException($"{label} باید عدد صحیح باشد."); return value; }
    private static string NormalizeDigits(string value)
    { var chars=value.Trim().Replace(",","").Replace("٬","").ToCharArray(); for(int i=0;i<chars.Length;i++){if(chars[i]>='۰'&&chars[i]<='۹')chars[i]=(char)('0'+chars[i]-'۰');else if(chars[i]>='٠'&&chars[i]<='٩')chars[i]=(char)('0'+chars[i]-'٠');} return new string(chars); }
    private static DateOnly? ParseCardexDate(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = NormalizeDigits(value).Replace('-', '/');
        var parts = normalized.Split('/');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var day))
            throw new InvalidOperationException($"{label} را به شکل سال/ماه/روز وارد کنید.");

        try
        {
            var date = year >= 1700
                ? new DateTime(year, month, day)
                : new PersianCalendar().ToDateTime(year, month, day, 0, 0, 0, 0);
            return DateOnly.FromDateTime(date);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new InvalidOperationException($"{label} معتبر نیست.");
        }
    }
    private void LoadSuppliers(){SupplierCombo.ItemsSource=_service.Suppliers();}
    private void RefreshRows()
    {
        var selectedId = _selected?.VariantId;
        var rows = _service.Search(SearchBox.Text, ShowInactiveCheck.IsChecked == true);
        InventoryGrid.ItemsSource = rows;
        if (selectedId is long id)
        {
            var selected = rows.FirstOrDefault(x => x.VariantId == id);
            if (selected is not null) InventoryGrid.SelectedItem = selected;
            else { _selected = null; RefreshCardex(); }
        }
        else
        {
            _selected = null;
            RefreshCardex();
        }
    }
    private void RefreshCardex()
    {
        if (_selected is null)
        {
            CardexVariantText.Text = "برای مشاهده گردش، یک تنوع از فهرست انتخاب کنید.";
            CardexGrid.ItemsSource = Array.Empty<StockMovementRow>();
            return;
        }
        CardexVariantText.Text = $"{_selected.VariantLabel} | بارکد: {_selected.Barcode}";
        try
        {
            var fromDate = ParseCardexDate(CardexFromDate.Text, "تاریخ شروع");
            var toDate = ParseCardexDate(CardexToDate.Text, "تاریخ پایان");
            var movements = _service.GetStockCardex(_selected.VariantId, fromDate, toDate);
            CardexGrid.ItemsSource = movements;
            if (movements.Count == 0) CardexVariantText.Text += " | هنوز گردش ثبت‌شده‌ای وجود ندارد.";
        }
        catch (Exception ex)
        {
            CardexGrid.ItemsSource = Array.Empty<StockMovementRow>();
            CardexVariantText.Text = "بارگذاری کاردکس ناموفق بود: " + ex.Message;
        }
    }
    private void RefreshStockAlerts_Click(object sender, RoutedEventArgs e) => RefreshStockAlerts();

    private void RefreshStockAlerts()
    {
        try
        {
            var rows = _service.GetStockAlerts();
            StockAlertsGrid.ItemsSource = rows;
            StatusText.Text = rows.Count == 0
                ? "\u0647\u0634\u062f\u0627\u0631\u0020\u0645\u0648\u062c\u0648\u062f\u06cc\u0020\u06cc\u0627\u0020\u06a9\u0627\u0644\u0627\u06cc\u0020\u0645\u0639\u06cc\u0648\u0628\u06cc\u0020\u062b\u0628\u062a\u0020\u0646\u0634\u062f\u0647\u0020\u0627\u0633\u062a."
                : string.Format(CultureInfo.InvariantCulture, "{0} {1}", rows.Count.ToString("N0"), "\u062a\u0646\u0648\u0639\u0020\u0646\u06cc\u0627\u0632\u0645\u0646\u062f\u0020\u0628\u0631\u0631\u0633\u06cc\u0020\u0627\u0633\u062a.");
        }
        catch (Exception ex)
        {
            StockAlertsGrid.ItemsSource = Array.Empty<InventoryAlertRow>();
            MessageBox.Show(ex.Message, "\u06af\u0632\u0627\u0631\u0634\u0020\u0647\u0634\u062f\u0627\u0631\u0020\u0627\u0646\u0628\u0627\u0631", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private void RefreshCardex_Click(object sender,RoutedEventArgs e) => RefreshCardex();
    private void Refresh_Click(object sender,RoutedEventArgs e){RefreshRows();LoadSuppliers();}
    private void Search_Changed(object sender,TextChangedEventArgs e){if(IsLoaded)RefreshRows();}
    private void Grid_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        _selected = InventoryGrid.SelectedItem as InventoryRow;
        SelectedVariantText.Text = _selected?.VariantLabel + (_selected is null ? "" : " | موجودی: " + _selected.Stock) ?? "ابتدا یک تنوع از فهرست انتخاب کنید.";
        if (_selected is null)
        {
            foreach (var box in new[] { EditProductName, EditCategory, EditBarcode, EditSize, EditColor, EditSalePrice, EditPurchasePrice, EditMinimumStock }) box.Clear();
            ToggleVariantActiveButton.IsEnabled = false;
        }
        else
        {
            EditProductName.Text = _selected.ProductName;
            EditCategory.Text = _selected.Category ?? "";
            EditBarcode.Text = _selected.Barcode;
            EditSize.Text = _selected.Size ?? "";
            EditColor.Text = _selected.Color ?? "";
            EditSalePrice.Text = _selected.SalePrice.ToString(CultureInfo.InvariantCulture);
            EditPurchasePrice.Text = _selected.PurchasePrice?.ToString(CultureInfo.InvariantCulture) ?? "";
            EditMinimumStock.Text = _selected.MinimumStock.ToString(CultureInfo.InvariantCulture);
            ToggleVariantActiveButton.IsEnabled = true;
            ToggleVariantActiveButton.Content = _selected.IsActive ? "غیرفعال‌سازی تنوع" : "فعال‌سازی مجدد تنوع";
        }
        RefreshCardex();
        SaveRecovery();
    }
    private void ShowInactive_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RefreshRows();
    }
    private void UpdateProduct_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selected is null) throw new InvalidOperationException("ابتدا تنوع کالا را انتخاب کنید.");
            _service.UpdateProductDetails(_selected.ProductId, EditProductName.Text, EditCategory.Text);
            StatusText.Text = "نام و دسته‌بندی کالا با ثبت سابقه تغییرات به‌روزرسانی شد.";
            RefreshRows();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "ویرایش کالا", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void UpdateVariant_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selected is null) throw new InvalidOperationException("ابتدا تنوع کالا را انتخاب کنید.");
            var purchase = string.IsNullOrWhiteSpace(EditPurchasePrice.Text) ? (long?)null : Long(EditPurchasePrice, "قیمت خرید");
            _service.UpdateVariantDetails(_selected.VariantId, EditBarcode.Text, EditSize.Text, EditColor.Text,
                Long(EditSalePrice, "قیمت فروش"), purchase, Int(EditMinimumStock, "حداقل موجودی"));
            StatusText.Text = "مشخصات تنوع با ثبت سابقه تغییرات به‌روزرسانی شد.";
            RefreshRows();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "ویرایش تنوع", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void ToggleVariantActive_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selected is null) throw new InvalidOperationException("ابتدا تنوع کالا را انتخاب کنید.");
            var activate = !_selected.IsActive;
            var action = activate ? "فعال‌سازی مجدد" : "غیرفعال‌سازی";
            if (MessageBox.Show($"آیا از {action} تنوع «{_selected.VariantLabel}» مطمئن هستید؟ موجودی و سوابق آن حذف نمی‌شود.",
                action, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _service.SetVariantActive(_selected.VariantId, activate, activate ? "فعال‌سازی مجدد از پنجره انبار" : "غیرفعال‌سازی از پنجره انبار");
            StatusText.Text = activate ? "تنوع دوباره فعال شد؛ موجودی و سوابق حفظ شده‌اند." : "تنوع غیرفعال شد؛ موجودی و سوابق حفظ شده‌اند.";
            RefreshRows();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "وضعیت تنوع", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void AddProduct_Click(object sender,RoutedEventArgs e)
    { try { var pp=string.IsNullOrWhiteSpace(PurchasePrice.Text)?(long?)null:Long(PurchasePrice,"قیمت خرید"); _service.AddProduct(ProductName.Text,Category.Text,Barcode.Text,Size.Text,Color.Text,Long(SalePrice,"قیمت فروش"),pp,Int(OpeningStock,"موجودی اولیه"),Int(MinimumStock,"حداقل موجودی")); StatusText.Text="کالا و تنوع با موفقیت ثبت شد."; foreach(var b in new[]{ProductName,Category,Barcode,Size,Color,SalePrice,PurchasePrice})b.Clear(); OpeningStock.Text="0";RefreshRows();SaveRecovery(); } catch(Exception ex){MessageBox.Show(ex.Message,"ثبت کالا",MessageBoxButton.OK,MessageBoxImage.Warning);} }
    private void AddSupplier_Click(object sender,RoutedEventArgs e)
    { try { _service.AddSupplier(SupplierName.Text,SupplierMobile.Text,SupplierNote.Text); SupplierName.Clear();SupplierMobile.Clear();SupplierNote.Clear();LoadSuppliers();StatusText.Text="تأمین‌کننده ثبت شد.";SaveRecovery(); } catch(Exception ex){MessageBox.Show(ex.Message,"ثبت تأمین‌کننده",MessageBoxButton.OK,MessageBoxImage.Warning);} }
    private void AddPurchaseLine_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            if(_selected is null) throw new InvalidOperationException("ابتدا تنوع موردنظر را از فهرست انتخاب کنید.");
            var qty=Int(PurchaseQuantity,"تعداد خرید"); var cost=Long(PurchaseUnitCost,"قیمت خرید واحد");
            if(qty<=0||cost<0) throw new InvalidOperationException("تعداد باید بیشتر از صفر و قیمت نامنفی باشد.");
            var existing=_purchaseLines.FirstOrDefault(x=>x.VariantId==_selected.VariantId);
            if(existing is not null) { var index=_purchaseLines.IndexOf(existing); _purchaseLines[index]=existing with { Quantity=checked(existing.Quantity+qty), UnitCostToman=cost }; }
            else _purchaseLines.Add(new PurchaseDraftRow(_selected.VariantId,_selected.VariantLabel,qty,cost));
            PurchaseDraftGrid.Items.Refresh(); StatusText.Text=$"{_purchaseLines.Count} قلم در پیش‌نویس رسید خرید قرار دارد.";
        }
        catch(Exception ex){MessageBox.Show(ex.Message,"افزودن قلم خرید",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
    private void RemovePurchaseLine_Click(object sender,RoutedEventArgs e)
    { if(PurchaseDraftGrid.SelectedItem is PurchaseDraftRow row) _purchaseLines.Remove(row); }
    private void ReceivePurchase_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            if(_purchaseLines.Count==0) throw new InvalidOperationException("حداقل یک قلم به رسید خرید اضافه کنید.");
            var lines=_purchaseLines.Select(x=>new PurchaseLineInput(x.VariantId,x.Quantity,x.UnitCostToman)).ToArray();
            var id=_service.ReceivePurchase(SupplierCombo.SelectedValue is long sid?sid:null,SupplierInvoice.Text,lines,"ثبت رسید خرید چندقلمی",_purchaseOperationKey);
            StatusText.Text=$"رسید خرید شماره {id} با {lines.Length} قلم ثبت شد.";
            _restoring=true;
            try
            {
                _purchaseOperationKey=Guid.NewGuid().ToString("N");
                _purchaseLines.Clear();
                SupplierInvoice.Clear(); PurchaseQuantity.Text="1"; PurchaseUnitCost.Clear();
            }
            finally { _restoring=false; }
            PurchaseDraftGrid.Items.Refresh(); RefreshRows();
            if(SupplierCombo.SelectedValue is long supplierId) SupplierBalanceText.Text=$"مانده بدهی: {_service.SupplierBalance(supplierId):N0} تومان";
            SaveRecovery();
        }
        catch(Exception ex){MessageBox.Show(ex.Message,"ثبت رسید خرید",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
    private void AdjustStock_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            if (_selected is null) throw new InvalidOperationException("ابتدا تنوع موردنظر را انتخاب کنید.");
            var quantity = Int(AdjustmentDelta, "تعداد اصلاح");
            var direction = AdjustmentDirection.SelectedIndex switch
            {
                0 => StockAdjustmentDirection.Increase,
                1 => StockAdjustmentDirection.Decrease,
                _ => throw new InvalidOperationException("نوع عملیات افزایش یا کاهش را انتخاب کنید.")
            };
            var category = (AdjustmentReasonCategory.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? string.Empty;
            _service.AdjustStock(_selected.VariantId, quantity, direction, category, AdjustmentReason.Text, _adjustmentOperationKey);
            StatusText.Text = "اصلاح موجودی ثبت شد.";
            _restoring = true;
            try
            {
                _adjustmentOperationKey = Guid.NewGuid().ToString("N");
                AdjustmentDelta.Clear();
                AdjustmentReason.Clear();
                AdjustmentDirection.SelectedIndex = 0;
            }
            finally { _restoring = false; }
            RefreshRows();
            SaveRecovery();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "اصلاح موجودی", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void Supplier_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(!IsLoaded || SupplierCombo.SelectedValue is not long id) return;
        try { SupplierBalanceText.Text=$"مانده بدهی: {_service.SupplierBalance(id):N0} تومان"; }
        catch(Exception ex) { SupplierBalanceText.Text=ex.Message; }
    }
    private void SupplierPayment_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            if(SupplierCombo.SelectedValue is not long id) throw new InvalidOperationException("ابتدا تأمین‌کننده را انتخاب کنید.");
            var cashPercentValue=Int(SupplierCashPercent,"درصد نقدی");
            if(cashPercentValue<0 || cashPercentValue>100) throw new InvalidOperationException("درصد نقدی باید بین صفر تا صد باشد.");
            var paymentId=_service.RecordSupplierPaymentSplit(id,Long(SupplierPaymentAmount,"مبلغ پرداخت"),cashPercentValue,SupplierPaymentReference.Text,SupplierCheckDueDate.Text,SupplierCheckImagePath.Text,null,_supplierPaymentOperationKey);
            StatusText.Text=$"پرداخت تأمین‌کننده با شناسه {paymentId} ثبت شد.";
            _restoring=true;
            try
            {
                _supplierPaymentOperationKey=Guid.NewGuid().ToString("N");
                SupplierPaymentAmount.Clear(); SupplierCashPercent.Text="90"; SupplierPaymentReference.Clear(); SupplierCheckDueDate.Clear(); SupplierCheckImagePath.Clear();
            }
            finally { _restoring=false; }
            SupplierBalanceText.Text=$"مانده بدهی: {_service.SupplierBalance(id):N0} تومان";
            SaveRecovery();
        }
        catch(Exception ex){MessageBox.Show(ex.Message,"پرداخت تأمین‌کننده",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
    private void Stocktake_Click(object sender,RoutedEventArgs e)
    {
        try { if(_selected is null) throw new InvalidOperationException("ابتدا تنوع کالا را انتخاب کنید."); var id=_service.RecordStocktake(_selected.VariantId,Int(CountedQuantity,"موجودی شمارش‌شده"),StocktakeNote.Text,_stocktakeOperationKey); StatusText.Text=$"انبارگردانی با شناسه {id} ثبت شد."; _restoring=true; try { _stocktakeOperationKey=Guid.NewGuid().ToString("N"); CountedQuantity.Clear(); StocktakeNote.Clear(); } finally { _restoring=false; } RefreshRows(); SaveRecovery(); }
        catch(Exception ex){MessageBox.Show(ex.Message,"انبارگردانی",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
    private void MoveDefective_Click(object sender,RoutedEventArgs e)
    {
        try { if(_selected is null) throw new InvalidOperationException("ابتدا تنوع کالا را انتخاب کنید."); _service.MoveToDefective(_selected.VariantId,Int(DefectiveQuantity,"تعداد معیوب"),DefectiveReason.Text); StatusText.Text="کالا به موجودی معیوب منتقل شد."; DefectiveQuantity.Clear(); DefectiveReason.Clear(); RefreshRows(); }
        catch(Exception ex){MessageBox.Show(ex.Message,"انتقال کالای معیوب",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
    private void DisposeDefective_Click(object sender,RoutedEventArgs e)
    {
        try { if(_selected is null) throw new InvalidOperationException("ابتدا تنوع کالا را انتخاب کنید."); _service.DisposeDefective(_selected.VariantId,Int(DefectiveQuantity,"تعداد معیوب"),DefectiveReason.Text); StatusText.Text="خروج قطعی کالای معیوب ثبت شد."; DefectiveQuantity.Clear(); DefectiveReason.Clear(); RefreshRows(); }
        catch(Exception ex){MessageBox.Show(ex.Message,"خروج کالای معیوب",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }

}
