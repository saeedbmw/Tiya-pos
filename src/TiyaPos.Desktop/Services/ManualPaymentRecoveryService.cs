using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record ManualPaymentRecoveryApproval(
    string CacheKey,
    string OperationKey,
    string BankReference,
    long CardAmountToman,
    IReadOnlyList<TiyaPos.PaymentAllocation> Payments,
    long TotalToman,
    long ManagerUserId,
    string ManagerUsername,
    string ReviewNote,
    DateTime ApprovedAt)
{
    public SaleRecoveryContext RecoveryContext => new(
        ManagerUserId, ManagerUsername, "manager", "crash_snapshot", CacheKey, ReviewNote, true);
}

/// <summary>
/// Manager-authenticated approval of a recovered operator-attested card payment.
/// Approval is immutable and does not itself post a sale, payment, or stock movement.
/// </summary>
public sealed class ManualPaymentRecoveryService(PosDatabase database)
{
    public ManualPaymentRecoveryApproval? GetApproval(RecoverySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT payload_sha256,operation_key,bank_reference,card_amount_toman,
                   payments_json,total_toman,manager_user_id,manager_username,review_note,approved_at
            FROM manual_payment_recovery_approvals WHERE cache_key=$key
            """;
        cmd.Parameters.AddWithValue("$key", snapshot.CacheKey);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var hash = Fingerprint(snapshot.PayloadJson);
        if (!string.Equals(r.GetString(0), hash, StringComparison.Ordinal))
            throw new InvalidOperationException("اطلاعات بازیابی پس از تأیید مدیر تغییر کرده است؛ تأیید قبلی قابل استفاده نیست و بررسی مجدد مدیر لازم است.");
        var payments = JsonSerializer.Deserialize<List<TiyaPos.PaymentAllocation>>(r.GetString(4));
        if (payments is null || payments.Count == 0)
            throw new InvalidOperationException("جزئیات پرداخت تأییدشده قابل خواندن نیست؛ ثبت فروش مسدود است.");
        if (!DateTime.TryParse(r.GetString(9), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var approvedAt))
            throw new InvalidOperationException("زمان تأیید مدیر نامعتبر است؛ ثبت فروش مسدود است.");
        return new ManualPaymentRecoveryApproval(snapshot.CacheKey, r.GetString(1), r.GetString(2),
            r.GetInt64(3), payments, r.GetInt64(5), r.GetInt64(6), r.GetString(7),
            r.GetString(8), approvedAt);
    }

    public ManualPaymentRecoveryApproval Approve(
        UserSession actor, RecoverySnapshot expectedSnapshot, string bankReference, string reviewNote)
    {
        if (actor is null || !actor.IsManager || actor.UserId <= 0 || string.IsNullOrWhiteSpace(actor.Username))
            throw new UnauthorizedAccessException("تأیید پرداخت بازیابی‌شده فقط برای مدیر مجاز است.");
        if (expectedSnapshot is null || expectedSnapshot.OperationType != "sales-cart"
            || string.IsNullOrWhiteSpace(expectedSnapshot.CacheKey))
            throw new ArgumentException("فقط snapshot معتبر سبد فروش قابل تأیید است.", nameof(expectedSnapshot));

        var note = (reviewNote ?? "").Trim();
        if (note.Length is < 10 or > 1000)
            throw new ArgumentException("شرح بررسی مدیر باید بین ۱۰ تا ۱۰۰۰ نویسه باشد.", nameof(reviewNote));
        var reference = (bankReference ?? "").Trim().ToUpperInvariant();
        if (reference.Length is < 4 or > 64 || reference.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("شماره پیگیری تأییدشده باید ۴ تا ۶۴ حرف یا رقم انگلیسی یا خط تیره باشد.", nameof(bankReference));

        var payload = ParseAndValidate(expectedSnapshot.PayloadJson, reference);
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();

        using (var current = db.CreateCommand())
        {
            current.Transaction = tx;
            current.CommandText = """
                SELECT COUNT(*) FROM recovery_cache
                WHERE cache_key=$key AND operation_type='sales-cart'
                  AND payload_json=$payload AND updated_at=$updated
                """;
            current.Parameters.AddWithValue("$key", expectedSnapshot.CacheKey);
            current.Parameters.AddWithValue("$payload", expectedSnapshot.PayloadJson);
            current.Parameters.AddWithValue("$updated", expectedSnapshot.UpdatedAtStorage
                ?? expectedSnapshot.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture));
            if (Convert.ToInt64(current.ExecuteScalar()) != 1)
                throw new InvalidOperationException("اطلاعات این عملیات پس از بازشدن پنجره تغییر کرده است؛ فهرست را تازه‌سازی و دوباره بررسی کنید.");
        }

        using (var manager = db.CreateCommand())
        {
            manager.Transaction = tx;
            manager.CommandText = "SELECT COUNT(*) FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role='manager' AND is_active=1";
            manager.Parameters.AddWithValue("$id", actor.UserId);
            manager.Parameters.AddWithValue("$username", actor.Username);
            if (Convert.ToInt64(manager.ExecuteScalar()) != 1)
                throw new UnauthorizedAccessException("نشست مدیر با حساب فعال مدیر در پایگاه داده مطابقت ندارد.");
        }

        using (var priorSale = db.CreateCommand())
        {
            priorSale.Transaction = tx;
            priorSale.CommandText = "SELECT COUNT(*) FROM sales WHERE operation_key=$op";
            priorSale.Parameters.AddWithValue("$op", payload.OperationKey);
            if (Convert.ToInt64(priorSale.ExecuteScalar()) != 0)
                throw new InvalidOperationException("این عملیات قبلاً به فاکتور تبدیل شده است؛ تأیید یا ثبت مجدد مجاز نیست.");
        }

        using (var usedEvidence = db.CreateCommand())
        {
            usedEvidence.Transaction = tx;
            usedEvidence.CommandText = """
                SELECT
                  (SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key=$op OR bank_reference=$ref COLLATE NOCASE)
                  +
                  (SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key=$op OR provider_transaction_id=$ref COLLATE NOCASE)
                """;
            usedEvidence.Parameters.AddWithValue("$op", payload.OperationKey);
            usedEvidence.Parameters.AddWithValue("$ref", reference);
            if (Convert.ToInt64(usedEvidence.ExecuteScalar()) != 0)
                throw new InvalidOperationException("شماره پیگیری یا شناسه عملیات قبلاً در یک فروش دیگر استفاده شده است؛ تأیید متوقف شد.");
        }

        foreach (var line in payload.Lines.GroupBy(x => x.VariantId)
            .Select(group => (VariantId: group.Key, Quantity: group.Sum(x => x.Quantity))))
        {
            using var stock = db.CreateCommand();
            stock.Transaction = tx;
            stock.CommandText = """
                SELECT COUNT(*) FROM variants v JOIN products p ON p.id=v.product_id
                WHERE v.id=$id AND v.is_active=1 AND p.is_active=1 AND v.stock_quantity >= $qty
                """;
            stock.Parameters.AddWithValue("$id", line.VariantId);
            stock.Parameters.AddWithValue("$qty", line.Quantity);
            if (Convert.ToInt64(stock.ExecuteScalar()) != 1)
                throw new InvalidOperationException($"موجودی یا وضعیت کالای شناسه {line.VariantId} برای ثبت این فاکتور کافی نیست؛ تأیید متوقف شد.");
        }

        using (var insert = db.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO manual_payment_recovery_approvals
                  (cache_key,payload_sha256,operation_key,bank_reference,card_amount_toman,
                   payments_json,total_toman,manager_user_id,manager_username,review_note)
                VALUES($key,$hash,$op,$ref,$card,$payments,$total,$managerId,$manager,$note)
                """;
            insert.Parameters.AddWithValue("$key", expectedSnapshot.CacheKey);
            insert.Parameters.AddWithValue("$hash", Fingerprint(expectedSnapshot.PayloadJson));
            insert.Parameters.AddWithValue("$op", payload.OperationKey);
            insert.Parameters.AddWithValue("$ref", reference);
            insert.Parameters.AddWithValue("$card", payload.CardAmount);
            insert.Parameters.AddWithValue("$payments", JsonSerializer.Serialize(payload.Payments));
            insert.Parameters.AddWithValue("$total", payload.Total);
            insert.Parameters.AddWithValue("$managerId", actor.UserId);
            insert.Parameters.AddWithValue("$manager", actor.Username);
            insert.Parameters.AddWithValue("$note", note);
            insert.ExecuteNonQuery();
        }

        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = """
                INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json)
                VALUES($actor,'manual_payment_recovery_approved','recovery_snapshot',$key,$details)
                """;
            audit.Parameters.AddWithValue("$actor", actor.Username);
            audit.Parameters.AddWithValue("$key", expectedSnapshot.CacheKey);
            audit.Parameters.AddWithValue("$details", JsonSerializer.Serialize(new
            {
                operationKey = payload.OperationKey,
                originalReference = payload.OriginalReference,
                approvedReference = reference,
                cardAmountToman = payload.CardAmount,
                totalToman = payload.Total,
                payments = payload.Payments,
                note,
                stockChecked = true,
                effect = "approval_only_no_sale_payment_or_stock_mutation"
            }));
            audit.ExecuteNonQuery();
        }

        tx.Commit();
        return GetApproval(expectedSnapshot)
            ?? throw new InvalidOperationException("تأیید مدیر ثبت شد اما بازیابی آن ممکن نیست؛ فروش همچنان مسدود است.");
    }

    private static string Fingerprint(string payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    private sealed record LineSnapshot(long VariantId, int Quantity, long UnitPriceToman);
    private sealed record ParsedPayload(
        string OperationKey, long CardAmount, string? OriginalReference,
        List<LineSnapshot> Lines, List<TiyaPos.PaymentAllocation> Payments, long Total);

    private static ParsedPayload ParseAndValidate(string json, string approvedReference)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var operationKey = root.GetProperty("OperationKey").GetString();
            if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128)
                throw new InvalidOperationException("شناسه یکتای عملیات فروش در snapshot معتبر نیست.");
            var amount = root.GetProperty("PendingManualAmount").GetInt64();
            if (amount <= 0) throw new InvalidOperationException("مبلغ تلاش کارتخوان ثبت نشده یا نامعتبر است.");
            var originalReference = root.TryGetProperty("PendingManualReference", out var referenceElement)
                && referenceElement.ValueKind == JsonValueKind.String ? referenceElement.GetString() : null;
            if (originalReference is not null && (originalReference.Length is < 4 or > 64
                || originalReference.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
                throw new InvalidOperationException("شماره پیگیری اولیه معتبر نیست؛ مدیر باید اطلاعات رسید را بررسی کند.");

            var linesElement = root.GetProperty("Lines");
            if (linesElement.ValueKind != JsonValueKind.Array || linesElement.GetArrayLength() == 0)
                throw new InvalidOperationException("اقلام snapshot موجود نیستند.");
            var lines = new List<LineSnapshot>();
            long subtotal = 0;
            foreach (var line in linesElement.EnumerateArray())
            {
                if (!line.TryGetProperty("UnitPriceToman", out var priceElement) || priceElement.ValueKind != JsonValueKind.Number)
                    throw new InvalidOperationException("قیمت زمان فروش در snapshot ذخیره نشده است؛ برای جلوگیری از تغییر مبلغ، تأیید ممکن نیست.");
                var variantId = line.GetProperty("VariantId").GetInt64();
                var quantity = line.GetProperty("Quantity").GetInt32();
                var price = priceElement.GetInt64();
                if (variantId <= 0 || quantity <= 0 || price < 0)
                    throw new InvalidOperationException("یکی از ردیف‌های فاکتور اطلاعات نامعتبر دارد.");
                subtotal = checked(subtotal + checked(price * quantity));
                lines.Add(new LineSnapshot(variantId, quantity, price));
            }
            var discount = root.GetProperty("DiscountToman").GetInt64();
            if (discount < 0 || discount > subtotal)
                throw new InvalidOperationException("تخفیف snapshot معتبر نیست.");
            var total = subtotal - discount;

            if (!root.TryGetProperty("PendingManualPayments", out var paymentElement)
                || paymentElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("ترکیب کامل روش‌های پرداخت پیش از کارت‌کشیدن ذخیره نشده است؛ تأیید امن ممکن نیست.");
            var payments = paymentElement.Deserialize<List<TiyaPos.PaymentAllocation>>() ?? [];
            if (payments.Count is < 1 or > 3 || payments.Any(p => p.AmountToman <= 0
                || p.Method is not ("نقدی" or "کارتخوان" or "نسیه"))
                || payments.GroupBy(p => p.Method).Any(g => g.Count() > 1))
                throw new InvalidOperationException("ترکیب روش‌های پرداخت ذخیره‌شده معتبر نیست.");
            var cards = payments.Where(p => p.Method == "کارتخوان").ToArray();
            if (cards.Length != 1 || cards[0].AmountToman != amount || payments.Sum(p => p.AmountToman) != total)
                throw new InvalidOperationException("مبلغ کارتخوان یا مجموع روش‌های پرداخت با مبلغ دقیق فاکتور مطابقت ندارد.");
            if (!string.Equals(approvedReference, approvedReference.Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException("شماره پیگیری تأییدشده نامعتبر است.");
            return new ParsedPayload(operationKey, amount, originalReference, lines, payments, total);
        }
        catch (KeyNotFoundException ex)
        {
            throw new InvalidOperationException("اطلاعات لازم برای تأیید پرداخت در snapshot موجود نیست؛ ثبت فروش مسدود می‌ماند.", ex);
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException("محاسبه مبلغ فاکتور از محدوده مجاز خارج است؛ تأیید متوقف شد.", ex);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("اطلاعات بازیابی خراب است؛ تأیید پرداخت ممکن نیست.", ex);
        }
    }
}
