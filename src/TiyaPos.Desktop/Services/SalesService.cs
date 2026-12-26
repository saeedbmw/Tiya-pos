using System.Text.Json;
using Microsoft.Data.Sqlite;
using TiyaPos.Models;

namespace TiyaPos.Services;

public sealed class SalesService(PosDatabase database)
{
    public string CommitSale(IReadOnlyCollection<CartLine> lines, long discountToman, string paymentMethod, long receivedToman, string operationKey)
        => CommitSale(lines, discountToman, [new TiyaPos.PaymentAllocation(paymentMethod, receivedToman)], operationKey);

    public string CommitSale(IReadOnlyCollection<CartLine> lines, long discountToman, IReadOnlyList<TiyaPos.PaymentAllocation> payments, string operationKey, long? customerId = null, long? shiftId = null, string createdBy = "local-operator", SaleRecoveryContext? recovery = null)
        => CommitSaleCore(lines, discountToman, payments, operationKey, customerId, shiftId, createdBy, recovery: recovery);

    // Explicit operator-attested fallback. This does not claim provider authentication.
    public string CommitManualCardSale(IReadOnlyCollection<CartLine> lines, long discountToman, IReadOnlyList<TiyaPos.PaymentAllocation> payments, string operationKey, string bankReference, long? customerId, long? shiftId, string createdBy, SaleRecoveryContext? recovery = null)
    {
        ArgumentNullException.ThrowIfNull(payments);
        var cards = payments.Where(x => x.Method == "کارتخوان").ToArray();
        if (cards.Length != 1 || cards[0].AmountToman <= 0) throw new InvalidOperationException("مبلغ کارتخوان دستی باید مثبت باشد.");
        var reference = (bankReference ?? "").Trim().ToUpperInvariant();
        if (reference.Length is < 4 or > 64 || reference.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidOperationException("شماره پیگیری معتبر را از رسید موفق وارد کنید (۴ تا ۶۴ حرف یا رقم).");
        // Prefix separates operator attestations from provider identifiers; unique evidence blocks reuse.
        return CommitSaleCore(lines, discountToman, payments, operationKey, customerId, shiftId, createdBy, manualReference: reference, recovery: recovery);
    }

    // Not exposed to the UI until an authenticated provider adapter and durable evidence store exist.
    internal string CommitVerifiedCardSale(IReadOnlyCollection<CartLine> lines, long discountToman, IReadOnlyList<TiyaPos.PaymentAllocation> payments, string operationKey, VerifiedCardApproval approval, long? customerId, long? shiftId, string createdBy)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(payments);
        var cards = payments.Where(x => x.Method == "کارتخوان").ToArray();
        if (cards.Length != 1) throw new InvalidOperationException("Exactly one card allocation is required.");
        return VerifiedCardSaleGate.Commit(operationKey, cards[0].AmountToman, approval,
            () => CommitSaleCore(lines, discountToman, payments, operationKey, customerId, shiftId, createdBy, approval));
    }

    // Internal simulation seam: no UI or physical printer is connected.
    internal string CommitVerifiedCardSaleWithReceipt(IReadOnlyCollection<CartLine> lines, long discountToman, IReadOnlyList<TiyaPos.PaymentAllocation> payments, string operationKey, VerifiedCardApproval approval, long? customerId, long? shiftId, string createdBy, Action<string> issueReceipt)
    {
        ArgumentNullException.ThrowIfNull(issueReceipt);
        var invoice = CommitVerifiedCardSale(lines, discountToman, payments, operationKey, approval, customerId, shiftId, createdBy);
        // Re-read durable evidence after commit, before handing the invoice to the receipt layer.
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sales s JOIN verified_card_sale_evidence e ON e.sale_id=s.id WHERE s.operation_key=$op AND s.invoice_number=$invoice AND e.operation_key=$op AND e.provider_transaction_id=$provider COLLATE NOCASE AND e.amount_toman=$amount";
        cmd.Parameters.AddWithValue("$op", operationKey);
        cmd.Parameters.AddWithValue("$invoice", invoice);
        cmd.Parameters.AddWithValue("$provider", approval.ProviderTransactionId);
        cmd.Parameters.AddWithValue("$amount", approval.AmountToman);
        if (Convert.ToInt64(cmd.ExecuteScalar()) != 1) throw new InvalidOperationException("Receipt requires committed card evidence.");
        issueReceipt(invoice);
        return invoice;
    }

    private string CommitSaleCore(IReadOnlyCollection<CartLine> lines, long discountToman, IReadOnlyList<TiyaPos.PaymentAllocation> payments, string operationKey, long? customerId, long? shiftId, string createdBy, VerifiedCardApproval? approval = null, string? manualReference = null, SaleRecoveryContext? recovery = null)
    {
        if (approval is null && manualReference is null && payments.Any(x => x.Method == "کارتخوان"))
            throw new InvalidOperationException("پرداخت کارتخوان تا زمان اتصال و تأیید پاسخ معتبر در دسترس نیست؛ فروش ثبت نشد.");
        if (lines.Count == 0) throw new InvalidOperationException("سبد خرید خالی است.");
        ValidateRecoveryContext(recovery);
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128) throw new InvalidOperationException("شناسه یکتای عملیات فروش معتبر نیست.");
        if (payments.Count is < 1 or > 3 || payments.Any(x => x.AmountToman <= 0 || x.Method is not ("نقدی" or "کارتخوان" or "نسیه"))) throw new InvalidOperationException("روش پرداخت معتبر نیست.");
        long subtotal = 0;
        try
        {
            foreach (var line in lines)
            {
                if (line.Variant is null || line.Variant.Id <= 0 || line.Quantity <= 0 || line.UnitPrice < 0)
                    throw new InvalidOperationException("ردیف کالا یا تعداد و قیمت آن معتبر نیست.");
                var expectedLineTotal = checked(line.UnitPrice * line.Quantity);
                if (line.LineTotal != expectedLineTotal)
                    throw new InvalidOperationException("جمع ردیف کالا با قیمت و تعداد هم‌خوانی ندارد.");
                subtotal = checked(subtotal + expectedLineTotal);
            }
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("مبلغ فاکتور از محدودهٔ مجاز بیشتر است.");
        }
        // One invoice line per identical variant and unit price, even when callers supply
        // repeated cart rows. Preserve distinct prices and let the database enforce stock.
        try
        {
            lines = lines.GroupBy(x => (x.Variant.Id, x.UnitPrice)).Select(group =>
            {
                var first = group.First();
                var quantity = group.Aggregate(0, (sum, line) => checked(sum + line.Quantity));
                return CartLine.ForCommit(first.Variant, quantity);
            }).ToArray();
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("تعداد تجمیع‌شده کالا از محدودهٔ مجاز بیشتر است.");
        }
        if (discountToman < 0 || discountToman > subtotal) throw new InvalidOperationException("مبلغ تخفیف معتبر نیست.");
        var total = subtotal - discountToman;
        long paymentTotal;
        try { paymentTotal = payments.Aggregate(0L, (sum, payment) => checked(sum + payment.AmountToman)); }
        catch (OverflowException) { throw new InvalidOperationException("مجموع پرداخت از محدودهٔ مجاز بیشتر است."); }
        if (paymentTotal != total) throw new InvalidOperationException("مجموع روش‌های پرداخت باید با مبلغ فاکتور برابر باشد.");
        if (payments.GroupBy(x => x.Method).Any(g => g.Count() > 1)) throw new InvalidOperationException("هر روش پرداخت فقط یک‌بار قابل ثبت است.");
        var invoice = $"T{DateTime.Now:yyMMddHHmmssfff}";
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
        if (manualReference is not null && recovery?.RequiresManagerPaymentApproval == true)
            ValidateManualPaymentRecoveryApproval(db, tx, recovery, operationKey, manualReference,
                payments.Single(x => x.Method == "کارتخوان").AmountToman, payments, total, lines, discountToman, customerId);
        // Idempotent retry: if the previous commit succeeded but the caller did not receive
        // the response, return the original invoice only when the submitted sale is identical.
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
                    reader.GetInt64(4) == total && reader.GetString(5) == PaymentMethodKey(payments) &&
                    reader.GetInt64(6) == payments.Where(x => x.Method != "نسیه").Sum(x => x.AmountToman) &&
                    (reader.IsDBNull(7) ? customerId is null : customerId == reader.GetInt64(7));
                reader.Close();
                if (!sameHeader || !ExistingLinesMatch(db, tx, priorId, lines) || !ExistingPaymentsMatch(db, tx, priorId, payments))
                    throw new InvalidOperationException("شناسه عملیات فروش قبلاً با اطلاعات متفاوت استفاده شده است؛ ثبت مجدد متوقف شد.");
                if (recovery?.ActorRole == "seller")
                    ValidateSellerRecoveryActor(db, tx, recovery, createdBy);
                if (approval is not null) ValidateCardEvidence(db, tx, priorId, approval, true);
                if (manualReference is not null) ValidateManualEvidence(db, tx, priorId, operationKey, manualReference, payments.Single(x => x.Method == "کارتخوان").AmountToman, true);
                ValidateExistingRecoveryAudit(db, tx, priorId, recovery);
                tx.Commit();
                return priorInvoice;
            }
        }
        if (recovery?.ActorRole == "seller")
            ValidateSellerRecoveryActor(db, tx, recovery, createdBy);
        if (manualReference is not null && recovery is not null
            && recovery.SourceType == "crash_snapshot" && !recovery.RequiresManagerPaymentApproval
            && HasPendingManualPaymentSnapshot(db, tx, recovery.SourceId))
            ValidateSellerManualPaymentRecovery(db, tx, recovery, operationKey, manualReference,
                payments.Single(x => x.Method == "کارتخوان").AmountToman, payments, total, lines, discountToman, customerId, createdBy);
        if (approval is not null) ValidateCardEvidence(db, tx, null, approval, false);
        if (manualReference is not null) ValidateManualEvidence(db, tx, null, operationKey, manualReference, payments.Single(x => x.Method == "کارتخوان").AmountToman, false);
        // Only a genuinely new operation is checked against current shift/settings state.
        // A retry of an already committed sale must remain replayable after the shift closes.
        if (shiftId is null) throw new InvalidOperationException("برای ثبت فروش باید شیفت خود را باز کنید.");
        var activeSettings = new StoreSettingsService(database).Load();
        foreach (var payment in payments)
        {
            var enabled = payment.Method switch { "نقدی" => activeSettings.CashEnabled, "کارتخوان" => activeSettings.CardEnabled, "نسیه" => activeSettings.DebtEnabled, _ => false };
            if (!enabled) throw new InvalidOperationException($"روش پرداخت «{payment.Method}» توسط مدیر غیرفعال شده است.");
        }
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
            sale.Parameters.AddWithValue("$method", PaymentMethodKey(payments)); sale.Parameters.AddWithValue("$received", payments.Where(x => x.Method != "نسیه").Sum(x => x.AmountToman)); sale.Parameters.AddWithValue("$customer", (object?)customerId ?? DBNull.Value); sale.Parameters.AddWithValue("$shift", (object?)shiftId ?? DBNull.Value); sale.Parameters.AddWithValue("$actor", createdBy); saleId = Convert.ToInt64(sale.ExecuteScalar());
        }
        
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
            pay.Parameters.AddWithValue("$status", payment.Method != "کارتخوان" ? "ثبت_شده" : manualReference is not null ? "ثبت_دستی_بدون_تأیید_دستگاه" : "تأیید_الکترونیکی_کارتخوان"); pay.ExecuteNonQuery();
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
        if (approval is not null) InsertCardEvidence(db, tx, saleId, approval);
        if (recovery is not null) InsertRecoveryAudit(db, tx, saleId, recovery);
        if (manualReference is not null) { using var manual = db.CreateCommand(); manual.Transaction = tx; manual.CommandText = "INSERT INTO manual_card_sale_evidence(sale_id,operation_key,bank_reference,amount_toman,recorded_by) VALUES($sale,$op,$ref,$amount,$actor)"; manual.Parameters.AddWithValue("$sale", saleId); manual.Parameters.AddWithValue("$op", operationKey); manual.Parameters.AddWithValue("$ref", manualReference); manual.Parameters.AddWithValue("$amount", payments.Single(x => x.Method == "کارتخوان").AmountToman); manual.Parameters.AddWithValue("$actor", createdBy); manual.ExecuteNonQuery(); }
        tx.Commit(); return invoice;
    }


    private static void ValidateRecoveryContext(SaleRecoveryContext? recovery)
    {
        if (recovery is null) return;
        if (recovery.ActorUserId <= 0 || string.IsNullOrWhiteSpace(recovery.ActorUsername)
            || recovery.ActorUsername.Length > 64 || recovery.ActorRole is not ("manager" or "seller")
            || recovery.SourceType is not ("saved_cart" or "crash_snapshot")
            || string.IsNullOrWhiteSpace(recovery.SourceId) || recovery.SourceId.Length > 128
            || string.IsNullOrWhiteSpace(recovery.Reason) || recovery.Reason.Trim().Length is < 3 or > 1000
            || (recovery.RequiresManagerPaymentApproval && (recovery.ActorRole != "manager" || recovery.SourceType != "crash_snapshot")))
            throw new InvalidOperationException("اطلاعات ثبت بازیابی فاکتور کامل یا معتبر نیست.");
    }

    private static void ValidateExistingRecoveryAudit(SqliteConnection db, SqliteTransaction tx, long saleId, SaleRecoveryContext? recovery)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT tag,source_type,source_id,actor_user_id,actor_username,actor_role,reason FROM sale_recovery_audit WHERE sale_id=$sale";
        cmd.Parameters.AddWithValue("$sale", saleId);
        using var reader = cmd.ExecuteReader();
        if (recovery is null)
        {
            if (reader.Read()) throw new InvalidOperationException("این عملیات قبلاً به‌عنوان بازیابی ثبت شده است؛ اطلاعات بازیابی اصلی باید برای تلاش مجدد حفظ شود.");
            return;
        }
        if (!reader.Read()
            || reader.GetString(0) != "بازیابی"
            || reader.GetString(1) != recovery.SourceType
            || reader.GetString(2) != recovery.SourceId
            || reader.GetInt64(3) != recovery.ActorUserId
            || !string.Equals(reader.GetString(4), recovery.ActorUsername, StringComparison.OrdinalIgnoreCase)
            || reader.GetString(5) != recovery.ActorRole
            || reader.GetString(6) != recovery.Reason.Trim())
            throw new InvalidOperationException("اطلاعات بازیابی این فاکتور با تلاش قبلی مطابقت ندارد؛ ثبت مجدد متوقف شد.");
    }

    private static void InsertRecoveryAudit(SqliteConnection db, SqliteTransaction tx, long saleId, SaleRecoveryContext recovery)
    {
        using (var actor = db.CreateCommand())
        {
            actor.Transaction = tx;
            actor.CommandText = "SELECT COUNT(*) FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role=$role";
            actor.Parameters.AddWithValue("$id", recovery.ActorUserId);
            actor.Parameters.AddWithValue("$username", recovery.ActorUsername);
            actor.Parameters.AddWithValue("$role", recovery.ActorRole);
            if (Convert.ToInt64(actor.ExecuteScalar()) != 1)
                throw new UnauthorizedAccessException("کاربر بازیابی‌کننده با نشست فعال احراز هویت مطابقت ندارد.");
        }
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO sale_recovery_audit(sale_id,tag,source_type,source_id,actor_user_id,actor_username,actor_role,reason) VALUES($sale,'بازیابی',$source,$sourceId,$actorId,$actor,$role,$reason)";
        cmd.Parameters.AddWithValue("$sale", saleId);
        cmd.Parameters.AddWithValue("$source", recovery.SourceType);
        cmd.Parameters.AddWithValue("$sourceId", recovery.SourceId);
        cmd.Parameters.AddWithValue("$actorId", recovery.ActorUserId);
        cmd.Parameters.AddWithValue("$actor", recovery.ActorUsername);
        cmd.Parameters.AddWithValue("$role", recovery.ActorRole);
        cmd.Parameters.AddWithValue("$reason", recovery.Reason.Trim());
        cmd.ExecuteNonQuery();
    }

    private static void ValidateSellerRecoveryActor(
        SqliteConnection db, SqliteTransaction tx, SaleRecoveryContext recovery, string createdBy)
    {
        if (recovery.ActorRole != "seller" || recovery.ActorUserId <= 0
            || string.IsNullOrWhiteSpace(recovery.ActorUsername)
            || !string.Equals(recovery.ActorUsername, createdBy, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("بازیابی این فاکتور فقط توسط همان فروشنده اصلی مجاز است.");
        using var actor = db.CreateCommand(); actor.Transaction = tx;
        actor.CommandText = "SELECT COUNT(*) FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role='seller' AND is_active=1";
        actor.Parameters.AddWithValue("$id", recovery.ActorUserId);
        actor.Parameters.AddWithValue("$username", recovery.ActorUsername);
        if (Convert.ToInt64(actor.ExecuteScalar()) != 1)
            throw new UnauthorizedAccessException("حساب فعال فروشنده اصلی با نشست فعلی مطابقت ندارد.");
    }

    private static bool HasPendingManualPaymentSnapshot(SqliteConnection db, SqliteTransaction tx, string cacheKey)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT payload_json FROM recovery_cache WHERE cache_key=$key AND operation_type='sales-cart'";
        cmd.Parameters.AddWithValue("$key", cacheKey);
        var raw = cmd.ExecuteScalar();
        if (raw is null || raw is DBNull) return false; // Ordinary crash recovery may start a new payment attempt.
        var payload = Convert.ToString(raw) ?? "";
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(payload);
            var root = json.RootElement;
            var hasAmount = root.TryGetProperty("PendingManualAmount", out var amount)
                && amount.ValueKind == System.Text.Json.JsonValueKind.Number && amount.TryGetInt64(out var value) && value > 0;
            var hasReference = root.TryGetProperty("PendingManualReference", out var reference)
                && reference.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(reference.GetString());
            return hasAmount || hasReference;
        }
        catch (System.Text.Json.JsonException)
        {
            return true; // A malformed durable row must fail closed in the full validator.
        }
    }

    private static void ValidateSellerManualPaymentRecovery(
        SqliteConnection db, SqliteTransaction tx, SaleRecoveryContext recovery,
        string operationKey, string reference, long cardAmount, IReadOnlyList<TiyaPos.PaymentAllocation> payments,
        long totalToman, IReadOnlyCollection<CartLine> lines, long discountToman, long? customerId, string createdBy)
    {
        if (recovery.ActorRole == "seller")
            ValidateSellerRecoveryActor(db, tx, recovery, createdBy);
        else if (recovery.ActorUserId <= 0 || string.IsNullOrWhiteSpace(recovery.ActorUsername)
            || !string.Equals(recovery.ActorUsername, createdBy, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("بازیابی پرداخت دستی باید توسط همان کاربر واردشده انجام شود.");
        if (string.IsNullOrWhiteSpace(recovery.SourceId) || recovery.SourceId.Length > 128)
            throw new UnauthorizedAccessException("شناسه منبع بازیابی معتبر نیست.");

        string snapshotJson;
        using (var snapshot = db.CreateCommand())
        {
            snapshot.Transaction = tx;
            snapshot.CommandText = "SELECT payload_json FROM recovery_cache WHERE cache_key=$key AND operation_type='sales-cart'";
            snapshot.Parameters.AddWithValue("$key", recovery.SourceId);
            snapshotJson = Convert.ToString(snapshot.ExecuteScalar())
                ?? throw new InvalidOperationException("اطلاعات اصلی بازیابی پرداخت پیدا نشد؛ ثبت فروش متوقف است.");
        }

        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(snapshotJson);
            var root = json.RootElement;
            var savedReference = root.TryGetProperty("PendingManualReference", out var savedReferenceElement)
                ? savedReferenceElement.ValueKind == System.Text.Json.JsonValueKind.String
                    ? savedReferenceElement.GetString()
                    : throw new InvalidOperationException("شماره پیگیری ذخیره‌شده در snapshot قالب معتبری ندارد؛ ثبت فروش متوقف شد.")
                : null;
            // A crash may happen after the amount is durably marked but before the seller
            // enters the receipt reference. In that case the seller supplies it from the
            // physical receipt; if one was already saved, it must still match exactly.
            var referenceMatches = string.IsNullOrWhiteSpace(savedReference)
                || string.Equals(savedReference.Trim(), reference, StringComparison.OrdinalIgnoreCase);
            if (root.GetProperty("OperationKey").GetString() != operationKey
                || root.GetProperty("PendingManualAmount").GetInt64() != cardAmount
                || !referenceMatches
                || root.GetProperty("DiscountToman").GetInt64() != discountToman)
                throw new InvalidOperationException("شناسه عملیات، شماره پیگیری، مبلغ پرداخت یا تخفیف با اطلاعات بازیابی‌شده مطابقت ندارد.");
            long? snapshotCustomerId = root.TryGetProperty("CustomerId", out var customer)
                && customer.ValueKind == System.Text.Json.JsonValueKind.Number ? customer.GetInt64() : null;
            if (snapshotCustomerId != customerId)
                throw new InvalidOperationException("مشتری فاکتور با اطلاعات بازیابی‌شده مطابقت ندارد.");

            if (!root.TryGetProperty("PendingManualPayments", out var paymentElement)
                || paymentElement.ValueKind != System.Text.Json.JsonValueKind.Array)
                throw new InvalidOperationException("ترکیب پرداخت اصلی در اطلاعات بازیابی وجود ندارد.");
            var savedPayments = paymentElement.Deserialize<List<TiyaPos.PaymentAllocation>>();
            if (savedPayments is null || !PaymentListsMatch(savedPayments, payments)
                || savedPayments.Sum(x => x.AmountToman) != totalToman)
                throw new InvalidOperationException("ترکیب پرداخت با پرداخت اصلی ذخیره‌شده مطابقت ندارد.");

            var savedLines = root.GetProperty("Lines").EnumerateArray().Select(line =>
            {
                if (!line.TryGetProperty("UnitPriceToman", out var price) || price.ValueKind != System.Text.Json.JsonValueKind.Number)
                    throw new InvalidOperationException("قیمت اصلی یکی از اقلام در اطلاعات بازیابی وجود ندارد.");
                return (VariantId: line.GetProperty("VariantId").GetInt64(),
                    Quantity: line.GetProperty("Quantity").GetInt32(), UnitPrice: price.GetInt64());
            }).GroupBy(x => (x.VariantId, x.UnitPrice))
              .Select(g => (g.Key.VariantId, Quantity: g.Sum(x => x.Quantity), g.Key.UnitPrice))
              .OrderBy(x => x.VariantId).ThenBy(x => x.UnitPrice).ThenBy(x => x.Quantity).ToArray();
            var actualLines = lines.Select(line => (VariantId: line.Variant.Id, Quantity: line.Quantity, UnitPrice: line.UnitPrice))
              .GroupBy(x => (x.VariantId, x.UnitPrice))
              .Select(g => (g.Key.VariantId, Quantity: g.Sum(x => x.Quantity), g.Key.UnitPrice))
              .OrderBy(x => x.VariantId).ThenBy(x => x.UnitPrice).ThenBy(x => x.Quantity).ToArray();
            if (!savedLines.SequenceEqual(actualLines))
                throw new InvalidOperationException("اقلام، تعداد یا قیمت واحد با اطلاعات اصلی بازیابی مطابقت ندارد.");

            if (!root.TryGetProperty("Recovery", out var recoveryElement)
                || recoveryElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || recoveryElement.GetProperty("ActorUserId").GetInt64() != recovery.ActorUserId
                || !string.Equals(recoveryElement.GetProperty("ActorUsername").GetString(), recovery.ActorUsername, StringComparison.OrdinalIgnoreCase)
                || recoveryElement.GetProperty("ActorRole").GetString() != recovery.ActorRole
                || recoveryElement.GetProperty("SourceType").GetString() != recovery.SourceType
                || recoveryElement.GetProperty("SourceId").GetString() != recovery.SourceId
                || recoveryElement.GetProperty("Reason").GetString() != recovery.Reason)
                throw new InvalidOperationException("هویت بازیابی‌کننده یا دلیل بازیابی با snapshot ذخیره‌شده مطابقت ندارد.");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException("اطلاعات بازیابی پرداخت خراب است؛ ثبت فروش متوقف شد.", ex);
        }
        catch (KeyNotFoundException ex)
        {
            throw new InvalidOperationException("اطلاعات ضروری بازیابی پرداخت موجود نیست؛ ثبت فروش متوقف شد.", ex);
        }
    }

    private static bool PaymentListsMatch(
        IReadOnlyList<TiyaPos.PaymentAllocation> left, IReadOnlyList<TiyaPos.PaymentAllocation> right) =>
        left.Count == right.Count && left.OrderBy(x => x.Method, StringComparer.Ordinal)
            .ThenBy(x => x.AmountToman).SequenceEqual(right.OrderBy(x => x.Method, StringComparer.Ordinal)
                .ThenBy(x => x.AmountToman));

    private static void ValidateManualPaymentRecoveryApproval(
        SqliteConnection db, SqliteTransaction tx, SaleRecoveryContext recovery,
        string operationKey, string reference, long cardAmount, IReadOnlyList<TiyaPos.PaymentAllocation> payments,
        long totalToman, IReadOnlyCollection<CartLine> lines, long discountToman, long? customerId)
    {
        if (recovery.ActorRole != "manager" || recovery.ActorUserId <= 0
            || string.IsNullOrWhiteSpace(recovery.ActorUsername) || string.IsNullOrWhiteSpace(recovery.SourceId))
            throw new UnauthorizedAccessException("بازیابی پرداخت دستی فقط با تأیید معتبر مدیر قابل ثبت است.");

        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT payload_sha256,operation_key,bank_reference,card_amount_toman,payments_json,total_toman,
                   manager_user_id,manager_username,review_note
            FROM manual_payment_recovery_approvals WHERE cache_key=$key
            """;
        cmd.Parameters.AddWithValue("$key", recovery.SourceId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("تأیید دائمی مدیر برای این بازیابی پیدا نشد؛ ثبت فروش مسدود است.");
        var approvedHash = reader.GetString(0);
        var approvedOperation = reader.GetString(1);
        var approvedReference = reader.GetString(2);
        var approvedCardAmount = reader.GetInt64(3);
        var approvedPaymentsJson = reader.GetString(4);
        var approvedTotal = reader.GetInt64(5);
        var approvedManagerId = reader.GetInt64(6);
        var approvedManagerUsername = reader.GetString(7);
        var approvedNote = reader.GetString(8);
        reader.Close();

        string snapshotJson;
        using (var snapshot = db.CreateCommand())
        {
            snapshot.Transaction = tx;
            snapshot.CommandText = "SELECT payload_json FROM recovery_cache WHERE cache_key=$key AND operation_type='sales-cart'";
            snapshot.Parameters.AddWithValue("$key", recovery.SourceId);
            snapshotJson = Convert.ToString(snapshot.ExecuteScalar())
                ?? throw new InvalidOperationException("snapshot اصلی بازیابی پیدا نشد؛ ثبت نهایی متوقف است.");
        }
        var snapshotHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(snapshotJson)));
        if (!string.Equals(snapshotHash, approvedHash, StringComparison.Ordinal))
            throw new InvalidOperationException("snapshot پس از تأیید مدیر تغییر کرده است؛ ثبت نهایی متوقف شد.");

        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(snapshotJson);
            var root = json.RootElement;
            if (root.GetProperty("OperationKey").GetString() != operationKey
                || root.GetProperty("PendingManualAmount").GetInt64() != cardAmount
                || root.GetProperty("DiscountToman").GetInt64() != discountToman)
                throw new InvalidOperationException("شناسه عملیات، مبلغ پرداخت یا تخفیف با snapshot تأییدشده مطابقت ندارد.");
            long? snapshotCustomerId = root.TryGetProperty("CustomerId", out var customer)
                && customer.ValueKind == System.Text.Json.JsonValueKind.Number ? customer.GetInt64() : null;
            if (snapshotCustomerId != customerId)
                throw new InvalidOperationException("مشتری فاکتور با snapshot تأییدشده مطابقت ندارد.");

            var snapshotLines = root.GetProperty("Lines").EnumerateArray().Select(line =>
            {
                if (!line.TryGetProperty("UnitPriceToman", out var price) || price.ValueKind != System.Text.Json.JsonValueKind.Number)
                    throw new InvalidOperationException("قیمت زمان فروش در snapshot تأییدشده موجود نیست.");
                return (VariantId: line.GetProperty("VariantId").GetInt64(),
                    Quantity: line.GetProperty("Quantity").GetInt32(), UnitPrice: price.GetInt64());
            }).GroupBy(x => (x.VariantId, x.UnitPrice))
              .Select(group => (group.Key.VariantId, Quantity: group.Sum(x => x.Quantity), group.Key.UnitPrice))
              .OrderBy(x => x.VariantId).ThenBy(x => x.UnitPrice).ThenBy(x => x.Quantity).ToArray();
            var committedLines = lines.Select(line => (VariantId: line.Variant.Id, Quantity: line.Quantity, UnitPrice: line.UnitPrice))
                .GroupBy(x => (x.VariantId, x.UnitPrice))
                .Select(group => (group.Key.VariantId, Quantity: group.Sum(x => x.Quantity), group.Key.UnitPrice))
                .OrderBy(x => x.VariantId).ThenBy(x => x.UnitPrice).ThenBy(x => x.Quantity).ToArray();
            if (!snapshotLines.SequenceEqual(committedLines))
                throw new InvalidOperationException("اقلام، تعداد یا قیمت واحد با snapshot تأییدشده مدیر مطابقت ندارد.");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException("snapshot تأییدشده قابل خواندن نیست؛ ثبت نهایی متوقف شد.", ex);
        }

        var approvedPayments = System.Text.Json.JsonSerializer.Deserialize<List<TiyaPos.PaymentAllocation>>(approvedPaymentsJson);
        var samePayments = approvedPayments is not null
            && approvedPayments.Count == payments.Count
            && approvedPayments.OrderBy(x => x.Method, StringComparer.Ordinal)
                .SequenceEqual(payments.OrderBy(x => x.Method, StringComparer.Ordinal));
        if (approvedOperation != operationKey
            || !string.Equals(approvedReference, reference, StringComparison.OrdinalIgnoreCase)
            || approvedCardAmount != cardAmount || approvedTotal != totalToman
            || approvedManagerId != recovery.ActorUserId
            || !string.Equals(approvedManagerUsername, recovery.ActorUsername, StringComparison.OrdinalIgnoreCase)
            || approvedNote != recovery.Reason.Trim() || !samePayments)
            throw new InvalidOperationException("اطلاعات فروش با تأیید ثبت‌شده مدیر مطابقت ندارد؛ ثبت نهایی متوقف شد.");
    }

    private static void ValidateManualEvidence(SqliteConnection db, SqliteTransaction tx, long? saleId, string operationKey, string reference, long amount, bool retry)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = retry
            ? "SELECT COUNT(*) FROM manual_card_sale_evidence WHERE sale_id=$sale AND operation_key=$op AND bank_reference=$ref COLLATE NOCASE AND amount_toman=$amount"
            : "SELECT (SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key=$op OR bank_reference=$ref COLLATE NOCASE) + (SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key=$op OR provider_transaction_id=$ref COLLATE NOCASE)";
        cmd.Parameters.AddWithValue("$op", operationKey); cmd.Parameters.AddWithValue("$ref", reference);
        if (retry) { cmd.Parameters.AddWithValue("$sale", saleId!.Value); cmd.Parameters.AddWithValue("$amount", amount); }
        var count = Convert.ToInt64(cmd.ExecuteScalar());
        if (retry ? count != 1 : count != 0) throw new InvalidOperationException("Manual card evidence is missing, mismatched, or already used.");

        // A manager-approved recovery reserves its reference until the same operation is finalized.
        // Permit only the exact approval being committed; block every competing sale/recovery.
        using var reserved = db.CreateCommand();
        reserved.Transaction = tx;
        reserved.CommandText = """
            SELECT COUNT(*) FROM manual_payment_recovery_approvals
            WHERE (operation_key=$op OR bank_reference=$ref COLLATE NOCASE)
              AND NOT (operation_key=$op AND bank_reference=$ref COLLATE NOCASE)
            """;
        reserved.Parameters.AddWithValue("$op", operationKey);
        reserved.Parameters.AddWithValue("$ref", reference);
        if (Convert.ToInt64(reserved.ExecuteScalar()) != 0)
            throw new InvalidOperationException("شماره پیگیری یا شناسه عملیات برای یک بازیابی تأییدشده دیگر رزرو شده است؛ ثبت این فروش متوقف شد.");
    }

    private static void ValidateCardEvidence(SqliteConnection db, SqliteTransaction tx, long? saleId, VerifiedCardApproval approval, bool retry)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = retry
            ? "SELECT COUNT(*) FROM verified_card_sale_evidence WHERE sale_id=$sale AND operation_key=$op AND provider_transaction_id=$provider COLLATE NOCASE AND amount_toman=$amount"
            : "SELECT (SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key=$op OR provider_transaction_id=$provider COLLATE NOCASE) + (SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key=$op OR bank_reference=$provider COLLATE NOCASE)";
        cmd.Parameters.AddWithValue("$op", approval.OperationKey);
        cmd.Parameters.AddWithValue("$provider", approval.ProviderTransactionId);
        if (retry) { cmd.Parameters.AddWithValue("$sale", saleId!.Value); cmd.Parameters.AddWithValue("$amount", approval.AmountToman); }
        var count = Convert.ToInt64(cmd.ExecuteScalar());
        if (retry ? count != 1 : count != 0)
            throw new InvalidOperationException("Card evidence is missing, mismatched, or already used.");
    }

    private static void InsertCardEvidence(SqliteConnection db, SqliteTransaction tx, long saleId, VerifiedCardApproval approval)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO verified_card_sale_evidence(sale_id,operation_key,provider_transaction_id,amount_toman) VALUES($sale,$op,$provider,$amount)";
        cmd.Parameters.AddWithValue("$sale", saleId);
        cmd.Parameters.AddWithValue("$op", approval.OperationKey);
        cmd.Parameters.AddWithValue("$provider", approval.ProviderTransactionId);
        cmd.Parameters.AddWithValue("$amount", approval.AmountToman);
        cmd.ExecuteNonQuery();
    }

    private static string PaymentMethodKey(IReadOnlyList<TiyaPos.PaymentAllocation> payments)
        => string.Join("+", payments.Select(x => x.Method).OrderBy(x => x, StringComparer.Ordinal));

    private static bool ExistingLinesMatch(SqliteConnection db, SqliteTransaction tx, long saleId, IReadOnlyCollection<CartLine> lines)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT variant_id,quantity,unit_price_toman,line_total_toman FROM sale_lines WHERE sale_id=$sale";
        cmd.Parameters.AddWithValue("$sale", saleId);
        var actual = new List<(long Variant, int Qty, long Price, long Total)>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) actual.Add((r.GetInt64(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3)));
        var expected = lines.Select(x => (Variant: x.Variant.Id, Qty: x.Quantity, Price: x.UnitPrice, Total: x.LineTotal)).ToList();
        return actual.Count == expected.Count && actual.OrderBy(x => x.Variant).ThenBy(x => x.Qty).ThenBy(x => x.Price).ThenBy(x => x.Total).SequenceEqual(expected.OrderBy(x => x.Variant).ThenBy(x => x.Qty).ThenBy(x => x.Price).ThenBy(x => x.Total));
    }

    private static bool ExistingPaymentsMatch(SqliteConnection db, SqliteTransaction tx, long saleId, IReadOnlyList<TiyaPos.PaymentAllocation> payments)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT method,amount_toman FROM sale_payments WHERE sale_id=$sale";
        cmd.Parameters.AddWithValue("$sale", saleId);
        var actual = new List<(string Method, long Amount)>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) actual.Add((r.GetString(0), r.GetInt64(1)));
        var expected = payments.Select(x => (Method: x.Method, Amount: x.AmountToman)).ToList();
        return actual.Count == expected.Count && actual.OrderBy(x => x.Method, StringComparer.Ordinal).SequenceEqual(expected.OrderBy(x => x.Method, StringComparer.Ordinal));
    }

}
