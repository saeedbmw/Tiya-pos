using Microsoft.Data.Sqlite;
using TiyaPos.Models;

namespace TiyaPos.Services;

public sealed class SalesService(PosDatabase database)
{
    public string? FindCommittedInvoiceByOperationKey(string? operationKey)
    {
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128) return null;
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT invoice_number FROM sales WHERE operation_key=$key LIMIT 1";
        cmd.Parameters.AddWithValue("$key", operationKey);
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToString(result);
    }

    public string CommitSale(IReadOnlyCollection<CartLine> lines, long discountToman, string paymentMethod, long receivedToman, string operationKey)
        => CommitSale(lines, discountToman, [new TiyaPos.PaymentAllocation(paymentMethod, receivedToman)], operationKey);

    public string CommitSale(IReadOnlyCollection<CartLine> lines, long discountToman, IReadOnlyList<TiyaPos.PaymentAllocation> payments, string operationKey, long? customerId = null, long? shiftId = null, string createdBy = "local-operator")
    {
        if (lines.Count == 0) throw new InvalidOperationException("سبد خرید خالی است.");
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128) throw new InvalidOperationException("شناسه یکتای عملیات فروش معتبر نیست.");
        if (payments.Any(x => x.AmountToman < 0)) throw new InvalidOperationException("روش پرداخت یا مبلغ تخصیص‌یافته معتبر نیست.");
        var lineTotals = new List<long>(lines.Count);
        foreach (var line in lines)
        {
            if (line.Quantity < 1 || line.UnitPrice < 0)
                throw new InvalidOperationException("تعداد یا قیمت یکی از اقلام فروش معتبر نیست.");
            try { lineTotals.Add(checked(line.UnitPrice * (long)line.Quantity)); }
            catch (OverflowException) { throw new InvalidOperationException("مبلغ یکی از اقلام از محدوده مجاز بیشتر است."); }
        }
        if (!TrySumAmounts(lineTotals, out var subtotal))
            throw new InvalidOperationException("جمع مبلغ اقلام از محدوده مجاز بیشتر است.");

        var paymentRegistry = new PaymentMethodService(database);
        var resolvedPayments = payments.Select(payment => (Payment: payment, Definition: paymentRegistry.Resolve(payment))).ToList();
        if (resolvedPayments.GroupBy(x => x.Definition.MethodId, StringComparer.Ordinal).Any(g => g.Count() > 1))
            throw new InvalidOperationException("هر روش پرداخت فقط یک‌بار در یک فاکتور قابل ثبت است.");
        if (discountToman < 0 || discountToman > subtotal) throw new InvalidOperationException("مبلغ تخفیف معتبر نیست.");
        var total = subtotal - discountToman;
        if (payments.Count == 0 && total != 0) throw new InvalidOperationException("برای فروش دارای مبلغ قابل پرداخت، حداقل یک روش پرداخت الزامی است.");
        if (!TrySumAmounts(payments.Select(x => x.AmountToman), out var paymentTotal) || paymentTotal != total)
            throw new InvalidOperationException("مجموع روش‌های پرداخت معتبر نیست یا با مبلغ فاکتور برابر نیست.");
        if (payments.GroupBy(x => x.Method).Any(g => g.Count() > 1)) throw new InvalidOperationException("هر روش پرداخت فقط یک‌بار قابل ثبت است.");
        if (!TrySumAmounts(resolvedPayments.Where(x => x.Definition.MethodGroup != "store_credit").Select(x => x.Payment.AmountToman), out var receivedAmount) ||
            !TrySumAmounts(resolvedPayments.Where(x => x.Definition.MethodGroup == "store_credit").Select(x => x.Payment.AmountToman), out var creditAmount))
            throw new InvalidOperationException("جمع مبالغ پرداخت از محدوده مجاز بیشتر است.");
        var invoice = $"T{DateTime.Now:yyMMddHHmmssfff}";
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
        // Idempotent retry: if the previous commit succeeded but the caller did not receive
        // the response, return the original invoice only when the submitted sale is identical.
        using (var prior = db.CreateCommand())
        {
            prior.Transaction = tx;
            prior.CommandText = "SELECT id,invoice_number,subtotal_toman,discount_toman,total_toman,payment_method,received_toman,customer_id,shift_id,created_by FROM sales WHERE operation_key=$key";
            prior.Parameters.AddWithValue("$key", operationKey);
            using var reader = prior.ExecuteReader();
            if (reader.Read())
            {
                var priorId = reader.GetInt64(0); var priorInvoice = reader.GetString(1);
                var sameHeader = reader.GetInt64(2) == subtotal && reader.GetInt64(3) == discountToman &&
                    reader.GetInt64(4) == total && reader.GetInt64(6) == receivedAmount &&
                    (reader.IsDBNull(7) ? customerId is null : customerId == reader.GetInt64(7)) &&
                    (reader.IsDBNull(8) ? shiftId is null : shiftId == reader.GetInt64(8)) &&
                    string.Equals(reader.GetString(9), createdBy, StringComparison.OrdinalIgnoreCase);
                reader.Close();
                if (!sameHeader || !ExistingLinesMatch(db, tx, priorId, lines) || !ExistingPaymentsMatch(db, tx, priorId, resolvedPayments))
                    throw new InvalidOperationException("شناسه عملیات فروش قبلاً با اطلاعات متفاوت استفاده شده است؛ ثبت مجدد متوقف شد.");
                tx.Commit();
                return priorInvoice;
            }
        }
        // Only a genuinely new operation is checked against current shift/settings state.
        // A retry of an already committed sale must remain replayable after the shift closes.
        if (shiftId is null) throw new InvalidOperationException("برای ثبت فروش باید شیفت خود را باز کنید.");
        EnsurePaymentMethodsActive(db, tx, resolvedPayments);
        using (var shiftCheck = db.CreateCommand())
        {
            shiftCheck.Transaction = tx;
            shiftCheck.CommandText = "SELECT COUNT(*) FROM shift_sessions s JOIN app_users u ON u.id=s.user_id WHERE s.id=$shift AND s.status='open' AND u.username=$actor COLLATE NOCASE AND u.is_active=1";
            shiftCheck.Parameters.AddWithValue("$shift", shiftId.Value); shiftCheck.Parameters.AddWithValue("$actor", createdBy);
            if (Convert.ToInt32(shiftCheck.ExecuteScalar()) != 1) throw new InvalidOperationException("شیفت باز معتبر برای کاربر جاری وجود ندارد؛ فروش ثبت نشد.");
        }
        long saleId;
        using (var sale = db.CreateCommand())
        {
            sale.Transaction = tx; sale.CommandText = "INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,payment_method,received_toman,customer_id,shift_id,created_by) VALUES($key,$invoice,$sub,$discount,$total,$method,$received,$customer,$shift,$actor); SELECT last_insert_rowid();";
            sale.Parameters.AddWithValue("$key", operationKey); sale.Parameters.AddWithValue("$invoice", invoice); sale.Parameters.AddWithValue("$sub", subtotal); sale.Parameters.AddWithValue("$discount", discountToman); sale.Parameters.AddWithValue("$total", total);
            sale.Parameters.AddWithValue("$method", string.Join("+", resolvedPayments.Select(x => x.Definition.Title))); sale.Parameters.AddWithValue("$received", receivedAmount); sale.Parameters.AddWithValue("$customer", (object?)customerId ?? DBNull.Value); sale.Parameters.AddWithValue("$shift", (object?)shiftId ?? DBNull.Value); sale.Parameters.AddWithValue("$actor", createdBy); saleId = Convert.ToInt64(sale.ExecuteScalar());
        }
        
        if (creditAmount > 0 && customerId is null) throw new InvalidOperationException("برای ثبت نسیه، ابتدا مشتری را انتخاب کنید یا بسازید.");
        if (customerId is not null)
        {
            using var customerCheck = db.CreateCommand(); customerCheck.Transaction = tx;
            customerCheck.CommandText = "SELECT COUNT(*) FROM customers WHERE id=$id AND is_active=1";
            customerCheck.Parameters.AddWithValue("$id", customerId.Value);
            if ((long)customerCheck.ExecuteScalar()! != 1) throw new InvalidOperationException("مشتری انتخاب‌شده معتبر نیست.");
        }
        foreach (var item in resolvedPayments)
        {
            var payment = item.Payment; var definition = item.Definition;
            using var pay = db.CreateCommand(); pay.Transaction = tx;
            pay.CommandText = "INSERT INTO sale_payments(sale_id,method_id,method,amount_toman,status) VALUES($sale,$methodId,$method,$amount,$status)";
            pay.Parameters.AddWithValue("$sale", saleId); pay.Parameters.AddWithValue("$methodId", definition.MethodId);
            pay.Parameters.AddWithValue("$method", definition.Title); pay.Parameters.AddWithValue("$amount", payment.AmountToman);
            var status = definition.MethodGroup switch
            {
                "card" => "ثبت_دستی_بدون_تأیید_دستگاه",
                "provider_credit" => "ثبت_دستی_در_انتظار_تأیید_ارائه‌دهنده",
                _ => "ثبت_شده"
            };
            pay.Parameters.AddWithValue("$status", status); pay.ExecuteNonQuery();
        }
        if (creditAmount > 0)
        {
            using var debt = db.CreateCommand(); debt.Transaction = tx;
            debt.CommandText = "INSERT INTO customer_ledger(customer_id,sale_id,entry_type,amount_toman,note) VALUES($customer,$sale,'debt',$amount,'بدهی ناشی از فروش')";
            debt.Parameters.AddWithValue("$customer", customerId!.Value); debt.Parameters.AddWithValue("$sale", saleId); debt.Parameters.AddWithValue("$amount", creditAmount); debt.ExecuteNonQuery();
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
            audit.Transaction = tx; audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'sale.created','sale',$id,$details)"; audit.Parameters.AddWithValue("$actor", createdBy); audit.Parameters.AddWithValue("$id", saleId.ToString()); audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new { invoice, totalToman = total, payments = resolvedPayments.Select(x => new { x.Definition.MethodId, x.Definition.Title, x.Definition.MethodGroup, AmountToman = x.Payment.AmountToman }) })); audit.ExecuteNonQuery();
        }
        tx.Commit(); return invoice;
    }

    internal static bool TrySumAmounts(IEnumerable<long> amounts, out long total)
    {
        total = 0;
        try
        {
            foreach (var amount in amounts) total = checked(total + amount);
            return true;
        }
        catch (OverflowException)
        {
            total = 0;
            return false;
        }
    }

    internal static void EnsurePaymentMethodsActive(
        SqliteConnection db,
        SqliteTransaction tx,
        IReadOnlyList<(TiyaPos.PaymentAllocation Payment, PaymentMethod Definition)> resolvedPayments)
    {
        foreach (var item in resolvedPayments)
        {
            using var check = db.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT is_active,method_group FROM payment_methods WHERE method_id=$id";
            check.Parameters.AddWithValue("$id", item.Definition.MethodId);
            using var reader = check.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException($"روش پرداخت «{item.Definition.Title}» دیگر در فهرست روش‌ها وجود ندارد.");
            var isActive = reader.GetInt32(0) == 1;
            var methodGroup = reader.GetString(1);
            reader.Close();
            if (!string.Equals(methodGroup, item.Definition.MethodGroup, StringComparison.Ordinal))
                throw new InvalidOperationException($"گروه روش پرداخت «{item.Definition.Title}» تغییر کرده است؛ فروش را دوباره بررسی کنید.");
            if (!isActive)
                throw new InvalidOperationException($"روش پرداخت «{item.Definition.Title}» توسط مدیر غیرفعال شده است.");
        }
    }

    private static bool ExistingLinesMatch(SqliteConnection db, SqliteTransaction tx, long saleId, IReadOnlyCollection<CartLine> lines)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT variant_id,quantity,unit_price_toman,line_total_toman FROM sale_lines WHERE sale_id=$sale";
        cmd.Parameters.AddWithValue("$sale", saleId);
        cmd.CommandText = "SELECT variant_id,product_name_snapshot,barcode_snapshot,size_snapshot,color_snapshot,quantity,unit_price_toman,line_total_toman FROM sale_lines WHERE sale_id=$sale";
        var actual = new List<(long Variant, string Name, string Barcode, string? Size, string? Color, int Qty, long Price, long Total)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) actual.Add((r.GetInt64(0), r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.GetInt32(5), r.GetInt64(6), r.GetInt64(7)));
        var expected = lines.Select(x => (Variant: x.Variant.Id, Name: x.Name, Barcode: x.Variant.Barcode,
            Size: x.Variant.Size, Color: x.Variant.Color, Qty: x.Quantity, Price: x.UnitPrice, Total: x.LineTotal)).ToList();
        static IOrderedEnumerable<(long Variant, string Name, string Barcode, string? Size, string? Color, int Qty, long Price, long Total)> OrderLines(
            IEnumerable<(long Variant, string Name, string Barcode, string? Size, string? Color, int Qty, long Price, long Total)> values)
            => values.OrderBy(x => x.Variant).ThenBy(x => x.Qty).ThenBy(x => x.Price)
                .ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Barcode, StringComparer.Ordinal)
                .ThenBy(x => x.Size, StringComparer.Ordinal).ThenBy(x => x.Color, StringComparer.Ordinal);
        return actual.Count == expected.Count && OrderLines(actual).SequenceEqual(OrderLines(expected));
    }

    private static bool ExistingPaymentsMatch(SqliteConnection db, SqliteTransaction tx, long saleId,
        IReadOnlyList<(TiyaPos.PaymentAllocation Payment, PaymentMethod Definition)> payments)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT method_id,method,amount_toman FROM sale_payments WHERE sale_id=$sale";
        cmd.Parameters.AddWithValue("$sale", saleId);
        var actual = new List<(string? MethodId, string Method, long Amount)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) actual.Add((r.IsDBNull(0) ? null : r.GetString(0), r.GetString(1), r.GetInt64(2)));
        var expected = payments.Select(x => (MethodId: (string?)x.Definition.MethodId, Amount: x.Payment.AmountToman)).ToList();
        var actualKeys = actual.Select(x => (x.MethodId, x.Amount));
        return actual.Count == expected.Count &&
            actualKeys.OrderBy(x => x.MethodId, StringComparer.Ordinal).SequenceEqual(expected.OrderBy(x => x.MethodId, StringComparer.Ordinal));
    }

}
