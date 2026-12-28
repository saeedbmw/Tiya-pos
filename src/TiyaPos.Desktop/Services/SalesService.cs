using Microsoft.Data.Sqlite;
using TiyaPos.Models;

namespace TiyaPos.Services;

public sealed class SalesService(PosDatabase database)
{
    public string CommitSale(IReadOnlyCollection<CartLine> lines, long discountToman, string paymentMethod, long receivedToman, string operationKey)
        => CommitSale(lines, discountToman, [new TiyaPos.PaymentAllocation(paymentMethod, receivedToman)], operationKey);

    public string CommitSale(IReadOnlyCollection<CartLine> lines, long discountToman, IReadOnlyList<TiyaPos.PaymentAllocation> payments, string operationKey, long? customerId = null, long? shiftId = null, string createdBy = "local-operator")
    {
        // Fail closed until card evidence is integrated into the transaction.
        if (payments.Any(x => x.Method == "کارتخوان"))
            throw new InvalidOperationException("پرداخت کارتخوان تا زمان یکپارچه‌سازی شواهد پرداخت در دسترس نیست؛ فروش ثبت نشد.");
        if (lines.Count == 0) throw new InvalidOperationException("سبد خرید خالی است.");
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128) throw new InvalidOperationException("شناسه یکتای عملیات فروش معتبر نیست.");
        if (payments.Count == 0 || payments.Any(x => x.AmountToman < 0 || string.IsNullOrWhiteSpace(x.Method) ||
            (x.ProviderKey is not null && string.IsNullOrWhiteSpace(x.ProviderKey))))
            throw new InvalidOperationException("روش پرداخت معتبر نیست.");
        var paymentIdentities = payments.Select(x => x.ProviderKey is null ? "method:" + x.Method : "provider:" + x.ProviderKey);
        if (paymentIdentities.Distinct(StringComparer.Ordinal).Count() != payments.Count)
            throw new InvalidOperationException("هر روش پرداخت فقط یک‌بار قابل ثبت است.");
        // Validate at the service boundary: CartLine is also used outside the UI.
        // Check multiplication before reading LineTotal, whose arithmetic is unchecked.
        long subtotal = 0;
        foreach (var line in lines)
        {
            if (line is null || line.Variant is null || line.Variant.Id <= 0 ||
                line.Quantity <= 0 || line.UnitPrice < 0)
                throw new InvalidOperationException("اقلام فروش معتبر نیستند.");
            try
            {
                subtotal = checked(subtotal + checked(line.UnitPrice * (long)line.Quantity));
            }
            catch (OverflowException ex)
            {
                throw new InvalidOperationException("مبلغ فاکتور از محدوده مجاز بیشتر است.", ex);
            }
        }
        if (discountToman < 0 || discountToman > subtotal) throw new InvalidOperationException("مبلغ تخفیف معتبر نیست.");
        var total = subtotal - discountToman;
        if (payments.Sum(x => x.AmountToman) != total) throw new InvalidOperationException("مجموع روش‌های پرداخت باید با مبلغ فاکتور برابر باشد.");
        var headerMethod = string.Join("+", payments.Select(HeaderMethod).OrderBy(x => x, StringComparer.Ordinal));
        var receivedAmount = payments.Where(x => !IsCustomerDebt(x)).Sum(x => x.AmountToman);
        var invoice = $"T{DateTime.Now:yyMMddHHmmssfff}";
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
        using (var prior = db.CreateCommand())
        {
            prior.Transaction = tx;
            prior.CommandText = "SELECT id,invoice_number,subtotal_toman,discount_toman,total_toman,payment_method,received_toman,customer_id FROM sales WHERE operation_key=$key";
            prior.Parameters.AddWithValue("$key", operationKey);
            using var reader = prior.ExecuteReader();
            if (reader.Read())
            {
                var priorId = reader.GetInt64(0); var priorInvoice = reader.GetString(1);
                var sameHeader = reader.GetInt64(2) == subtotal && reader.GetInt64(3) == discountToman &&
                    reader.GetInt64(4) == total && reader.GetString(5) == headerMethod &&
                    reader.GetInt64(6) == receivedAmount &&
                    (reader.IsDBNull(7) ? customerId is null : customerId == reader.GetInt64(7));
                reader.Close();
                if (!sameHeader || !ExistingLinesMatch(db, tx, priorId, lines) || !ExistingPaymentsMatch(db, tx, priorId, payments))
                    throw new InvalidOperationException("شناسه عملیات فروش قبلاً با اطلاعات متفاوت استفاده شده است؛ ثبت مجدد متوقف شد.");
                tx.Commit();
                return priorInvoice;
            }
        }
        if (shiftId is null) throw new InvalidOperationException("برای ثبت فروش باید شیفت خود را باز کنید.");
        var activeSettings = new StoreSettingsService(database).Load();
        foreach (var payment in payments)
        {
            if (payment.ProviderKey is not null)
            {
                var provider = activeSettings.CreditPaymentMethods.FirstOrDefault(x =>
                    x.Enabled && string.Equals(x.Key, payment.ProviderKey, StringComparison.Ordinal));
                if (provider is null || !string.Equals(provider.Name, payment.Method, StringComparison.Ordinal))
                    throw new InvalidOperationException($"روش اعتباری «{payment.Method}» فعال نیست یا تنظیمات آن تغییر کرده است.");
                continue;
            }
            var enabled = payment.Method switch
            {
                "نقدی" => activeSettings.CashEnabled,
                "کارتخوان" => activeSettings.CardEnabled,
                "نسیه" => activeSettings.DebtEnabled,
                _ => false
            };
            if (!enabled) throw new InvalidOperationException($"روش پرداخت «{payment.Method}» توسط مدیر غیرفعال شده است.");
        }
        using (var shiftCheck = db.CreateCommand())
        {
            shiftCheck.Transaction = tx;
            shiftCheck.CommandText = "SELECT COUNT(*) FROM shift_sessions s JOIN app_users u ON u.id=s.user_id WHERE s.id=$shift AND s.status='open' AND u.username=$actor COLLATE NOCASE AND u.is_active=1";
            shiftCheck.Parameters.AddWithValue("$shift", shiftId.Value); shiftCheck.Parameters.AddWithValue("$actor", createdBy);
            if (Convert.ToInt32(shiftCheck.ExecuteScalar()) != 1) throw new InvalidOperationException("شیفت باز معتبر برای کاربر جاری وجود ندارد؛ فروش ثبت نشد.");
        }
        using (var sale = db.CreateCommand())
        {
            sale.Transaction = tx; sale.CommandText = "INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,payment_method,received_toman,customer_id,shift_id,created_by) VALUES($key,$invoice,$sub,$discount,$total,$method,$received,$customer,$shift,$actor)";
            sale.Parameters.AddWithValue("$key", operationKey); sale.Parameters.AddWithValue("$invoice", invoice); sale.Parameters.AddWithValue("$sub", subtotal); sale.Parameters.AddWithValue("$discount", discountToman); sale.Parameters.AddWithValue("$total", total);
            sale.Parameters.AddWithValue("$method", headerMethod); sale.Parameters.AddWithValue("$received", receivedAmount); sale.Parameters.AddWithValue("$customer", (object?)customerId ?? DBNull.Value); sale.Parameters.AddWithValue("$shift", (object?)shiftId ?? DBNull.Value); sale.Parameters.AddWithValue("$actor", createdBy); sale.ExecuteNonQuery();
        }
        var saleId = db.LastInsertRowId();
        var customerDebtAmount = payments.Where(IsCustomerDebt).Sum(x => x.AmountToman);
        if (customerDebtAmount > 0 && customerId is null) throw new InvalidOperationException("برای ثبت نسیه مشتری، ابتدا مشتری را انتخاب کنید یا بسازید.");
        if (customerId is not null)
        {
            using var customerCheck = db.CreateCommand(); customerCheck.Transaction = tx;
            customerCheck.CommandText = "SELECT COUNT(*) FROM customers WHERE id=$id AND is_active=1";
            customerCheck.Parameters.AddWithValue("$id", customerId.Value);
            if ((long)customerCheck.ExecuteScalar()! != 1) throw new InvalidOperationException("مشتری انتخاب‌شده معتبر نیست.");
        }
        foreach (var payment in payments)
        {
            using var pay = db.CreateCommand(); pay.Transaction = tx;
            pay.CommandText = "INSERT INTO sale_payments(sale_id,method,amount_toman,status,provider_key,provider_name) VALUES($sale,$method,$amount,$status,$providerKey,$providerName)";
            pay.Parameters.AddWithValue("$sale", saleId);
            pay.Parameters.AddWithValue("$method", StoredMethod(payment));
            pay.Parameters.AddWithValue("$amount", payment.AmountToman);
            var status = payment.ProviderKey is not null ? "ثبت_دستی_بدون_تأیید_سرویس" :
                payment.Method == "کارتخوان" ? "ثبت_دستی_بدون_تأیید_دستگاه" : "ثبت_شده";
            pay.Parameters.AddWithValue("$status", status);
            pay.Parameters.AddWithValue("$providerKey", (object?)payment.ProviderKey ?? DBNull.Value);
            pay.Parameters.AddWithValue("$providerName", payment.ProviderKey is null ? DBNull.Value : payment.Method);
            pay.ExecuteNonQuery();
        }
        if (customerDebtAmount > 0)
        {
            using var debt = db.CreateCommand(); debt.Transaction = tx;
            debt.CommandText = "INSERT INTO customer_ledger(customer_id,sale_id,entry_type,amount_toman,note) VALUES($customer,$sale,'debt',$amount,'بدهی ناشی از فروش')";
            debt.Parameters.AddWithValue("$customer", customerId!.Value); debt.Parameters.AddWithValue("$sale", saleId); debt.Parameters.AddWithValue("$amount", customerDebtAmount); debt.ExecuteNonQuery();
        }
        foreach (var line in lines)
        {
            using var stock = db.CreateCommand(); stock.Transaction = tx; stock.CommandText = "UPDATE variants SET stock_quantity=stock_quantity-$qty WHERE id=$id AND stock_quantity >= $qty AND is_active=1"; stock.Parameters.AddWithValue("$qty", line.Quantity); stock.Parameters.AddWithValue("$id", line.Variant.Id);
            if (stock.ExecuteNonQuery() != 1) throw new InvalidOperationException($"موجودی «{line.Name}» کافی نیست. سبد را به‌روزرسانی کنید.");
            using var detail = db.CreateCommand(); detail.Transaction = tx; detail.CommandText = "INSERT INTO sale_lines(sale_id,variant_id,product_name_snapshot,barcode_snapshot,size_snapshot,color_snapshot,quantity,unit_price_toman,line_total_toman) VALUES($sale,$variant,$name,$barcode,$size,$color,$qty,$price,$line)";
            detail.Parameters.AddWithValue("$sale", saleId); detail.Parameters.AddWithValue("$variant", line.Variant.Id); detail.Parameters.AddWithValue("$name", line.Name); detail.Parameters.AddWithValue("$barcode", line.Variant.Barcode); detail.Parameters.AddWithValue("$size", (object?)line.Variant.Size ?? DBNull.Value); detail.Parameters.AddWithValue("$color", (object?)line.Variant.Color ?? DBNull.Value); detail.Parameters.AddWithValue("$qty", line.Quantity); detail.Parameters.AddWithValue("$price", line.UnitPrice); detail.Parameters.AddWithValue("$line", line.LineTotal); detail.ExecuteNonQuery();
            using var movement = db.CreateCommand(); movement.Transaction = tx; movement.CommandText = "INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,reference_id,note) VALUES($id,'sale',$delta,'sale',$sale,'ثبت فروش')"; movement.Parameters.AddWithValue("$id", line.Variant.Id); movement.Parameters.AddWithValue("$delta", -line.Quantity); movement.Parameters.AddWithValue("$sale", saleId); movement.ExecuteNonQuery();
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx; audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'sale.created','sale',$id,$details)"; audit.Parameters.AddWithValue("$actor", createdBy); audit.Parameters.AddWithValue("$id", saleId.ToString()); audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new { invoice, totalToman = total, payments })); audit.ExecuteNonQuery();
        }
        tx.Commit(); return invoice;
    }

    private static bool IsCustomerDebt(TiyaPos.PaymentAllocation payment) => payment.ProviderKey is null && payment.Method == "نسیه";
    private static string HeaderMethod(TiyaPos.PaymentAllocation payment) => payment.ProviderKey is null ? payment.Method : "اعتباری:" + payment.Method;
    private static string StoredMethod(TiyaPos.PaymentAllocation payment) => payment.ProviderKey is null ? payment.Method : "نسیه";

    private static bool ExistingLinesMatch(SqliteConnection db, SqliteTransaction tx, long saleId, IReadOnlyCollection<CartLine> lines)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT variant_id,quantity,unit_price_toman,line_total_toman FROM sale_lines WHERE sale_id=$sale";
        cmd.Parameters.AddWithValue("$sale", saleId);
        var actual = new List<(long Variant, int Qty, long Price, long Total)>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) actual.Add((r.GetInt64(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3)));
        var expected = lines.Select(x => (Variant: x.Variant.Id, Qty: x.Quantity, Price: x.UnitPrice, Total: x.LineTotal)).ToList();
        return actual.Count == expected.Count && actual.OrderBy(x => x.Variant).ThenBy(x => x.Qty).SequenceEqual(expected.OrderBy(x => x.Variant).ThenBy(x => x.Qty));
    }

    private static bool ExistingPaymentsMatch(SqliteConnection db, SqliteTransaction tx, long saleId, IReadOnlyList<TiyaPos.PaymentAllocation> payments)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT method,amount_toman,provider_key,provider_name FROM sale_payments WHERE sale_id=$sale";
        cmd.Parameters.AddWithValue("$sale", saleId);
        var actual = new List<(string Method, long Amount, string? ProviderKey, string? ProviderName)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) actual.Add((r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        var expected = payments.Select(x => (Method: StoredMethod(x), Amount: x.AmountToman, ProviderKey: x.ProviderKey, ProviderName: x.ProviderKey is null ? null : x.Method)).ToList();
        return actual.Count == expected.Count &&
            actual.OrderBy(x => x.ProviderKey ?? "", StringComparer.Ordinal).ThenBy(x => x.Method, StringComparer.Ordinal)
                .SequenceEqual(expected.OrderBy(x => x.ProviderKey ?? "", StringComparer.Ordinal).ThenBy(x => x.Method, StringComparer.Ordinal));
    }
}
