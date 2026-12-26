using Microsoft.Data.Sqlite;
using TiyaPos.Models;

namespace TiyaPos.Services;

public sealed class SalesService(PosDatabase database)
{
    public string CommitSale(IReadOnlyCollection<CartLine> lines, long discountToman, string paymentMethod, long receivedToman, string operationKey)
        => CommitSale(lines, discountToman, [new TiyaPos.PaymentAllocation(paymentMethod, receivedToman)], operationKey);

    public string CommitSale(IReadOnlyCollection<CartLine> lines, long discountToman, IReadOnlyList<TiyaPos.PaymentAllocation> payments, string operationKey, long? customerId = null, long? shiftId = null, string createdBy = "local-operator")
    {
        if (lines.Count == 0) throw new InvalidOperationException("سبد خرید خالی است.");
        var activeSettings = new StoreSettingsService(database).Load();
        if (payments.Count is < 1 or > 3 || payments.Any(x => x.AmountToman < 0 || x.Method is not ("نقدی" or "کارتخوان" or "نسیه"))) throw new InvalidOperationException("روش پرداخت معتبر نیست.");
        foreach (var payment in payments)
        {
            var enabled = payment.Method switch { "نقدی" => activeSettings.CashEnabled, "کارتخوان" => activeSettings.CardEnabled, "نسیه" => activeSettings.DebtEnabled, _ => false };
            if (!enabled) throw new InvalidOperationException($"روش پرداخت «{payment.Method}» توسط مدیر غیرفعال شده است.");
        }
        var subtotal = lines.Sum(x => x.LineTotal);
        if (discountToman < 0 || discountToman > subtotal) throw new InvalidOperationException("مبلغ تخفیف معتبر نیست.");
        var total = subtotal - discountToman;
        if (payments.Sum(x => x.AmountToman) != total) throw new InvalidOperationException("مجموع روش‌های پرداخت باید با مبلغ فاکتور برابر باشد.");
        if (payments.GroupBy(x => x.Method).Any(g => g.Count() > 1)) throw new InvalidOperationException("هر روش پرداخت فقط یک‌بار قابل ثبت است.");
        var invoice = $"T{DateTime.Now:yyMMddHHmmssfff}";
        if (shiftId is null) throw new InvalidOperationException("برای ثبت فروش باید شیفت باز کاربر مشخص باشد.");
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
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
            sale.Parameters.AddWithValue("$method", string.Join("+", payments.Select(x => x.Method))); sale.Parameters.AddWithValue("$received", payments.Where(x => x.Method != "نسیه").Sum(x => x.AmountToman)); sale.Parameters.AddWithValue("$customer", (object?)customerId ?? DBNull.Value); sale.Parameters.AddWithValue("$shift", (object?)shiftId ?? DBNull.Value); sale.Parameters.AddWithValue("$actor", createdBy); sale.ExecuteNonQuery();
        }
        var saleId = db.LastInsertRowId;
        var creditAmount = payments.Where(x => x.Method == "نسیه").Sum(x => x.AmountToman);
        if (creditAmount > 0 && customerId is null) throw new InvalidOperationException("برای ثبت نسیه، ابتدا مشتری را انتخاب کنید یا بسازید.");
        if (customerId is not null)
        {
            using var customerCheck = db.CreateCommand(); customerCheck.Transaction = tx;
            customerCheck.CommandText = "SELECT COUNT(*) FROM customers WHERE id=$id AND is_active=1";
            customerCheck.Parameters.AddWithValue("$id", customerId.Value);
            if ((long)customerCheck.ExecuteScalar()! != 1) throw new InvalidOperationException("مشتری انتخاب‌شده معتبر نیست.");
        }
        foreach (var payment in payments)
        {
            using var pay = db.CreateCommand(); pay.Transaction = tx; pay.CommandText = "INSERT INTO sale_payments(sale_id,method,amount_toman,status) VALUES($sale,$method,$amount,$status)";
            pay.Parameters.AddWithValue("$sale", saleId); pay.Parameters.AddWithValue("$method", payment.Method); pay.Parameters.AddWithValue("$amount", payment.AmountToman);
            pay.Parameters.AddWithValue("$status", payment.Method == "کارتخوان" ? "ثبت_دستی_بدون_تأیید_دستگاه" : "ثبت_شده"); pay.ExecuteNonQuery();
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
            audit.Transaction = tx; audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'sale.created','sale',$id,$details)"; audit.Parameters.AddWithValue("$actor", createdBy); audit.Parameters.AddWithValue("$id", saleId.ToString()); audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new { invoice, totalToman = total, payments })); audit.ExecuteNonQuery();
        }
        tx.Commit(); return invoice;
    }
}
