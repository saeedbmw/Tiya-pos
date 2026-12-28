using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace TiyaPos.Services;

public sealed record CreditPaymentMethod(string Key, string Name, bool Enabled = true, int SortOrder = 0);

public sealed record StoreSettings(
    string StoreName,
    string ReceiptTitle,
    string CurrencyDisplay,
    int LowStockThreshold,
    bool CashEnabled,
    bool CardEnabled,
    bool DebtEnabled,
    int SchemaVersion = 1,
    long Revision = 0)
{
    public IReadOnlyList<CreditPaymentMethod> CreditPaymentMethods { get; init; } = Array.Empty<CreditPaymentMethod>();
    public string InvoicePaperSize { get; init; } = "A4";
}

/// <summary>Versioned, additive settings storage. Secrets are deliberately excluded.</summary>
public sealed class StoreSettingsService(PosDatabase database)
{
    private readonly PosDatabase _database = database;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public StoreSettings Load()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT settings_json, revision FROM store_settings WHERE settings_key='store'";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return Defaults;
        var settings = JsonSerializer.Deserialize<StoreSettings>(reader.GetString(0), JsonOptions) ?? Defaults;
        var methods = (settings.CreditPaymentMethods ?? Array.Empty<CreditPaymentMethod>())
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray();
        return settings with { Revision = reader.GetInt64(1), CreditPaymentMethods = methods };
    }

    public void Save(StoreSettings settings, string actor, long expectedRevision)
    {
        if (string.IsNullOrWhiteSpace(actor)) throw new ArgumentException("شناسه کاربر الزامی است.", nameof(actor));
        if (string.IsNullOrWhiteSpace(settings.StoreName) || settings.StoreName.Trim().Length > 80)
            throw new ArgumentException("نام فروشگاه باید بین ۱ تا ۸۰ نویسه باشد.");
        if (string.IsNullOrWhiteSpace(settings.ReceiptTitle) || settings.ReceiptTitle.Trim().Length > 120)
            throw new ArgumentException("عنوان فاکتور باید بین ۱ تا ۱۲۰ نویسه باشد.");
        if (settings.CurrencyDisplay != "تومان") throw new ArgumentException("واحد نمایش نسخه اول فقط تومان است.");
        if (settings.InvoicePaperSize is not ("A4" or "A5")) throw new ArgumentException("اندازه کاغذ فاکتور فقط می‌تواند A4 یا A5 باشد.", nameof(settings.InvoicePaperSize));
        if (settings.LowStockThreshold is < 0 or > 100000) throw new ArgumentOutOfRangeException(nameof(settings.LowStockThreshold));

        var methods = (settings.CreditPaymentMethods ?? Array.Empty<CreditPaymentMethod>()).ToArray();
        if (methods.Any(x => x is null || !ValidKey(x.Key) || string.IsNullOrWhiteSpace(x.Name) ||
            x.Name.Trim().Length > 60 || x.Name.Any(char.IsControl) || x.SortOrder < 0))
            throw new ArgumentException("مشخصات یکی از روش‌های اعتباری معتبر نیست.");
        if (methods.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != methods.Length)
            throw new ArgumentException("شناسه روش‌های اعتباری باید یکتا باشد.");
        if (methods.Select(x => x.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != methods.Length)
            throw new ArgumentException("نام روش‌های اعتباری نباید تکراری باشد.");
        var reservedNames = new HashSet<string>(["نقدی", "کارتخوان", "نسیه"], StringComparer.OrdinalIgnoreCase);
        if (methods.Any(x => reservedNames.Contains(x.Name.Trim())))
            throw new ArgumentException("نام روش اعتباری نباید با روش‌های سیستمی نقدی، کارتخوان یا نسیه یکسان باشد.");
        if (!settings.CashEnabled && !settings.CardEnabled && !settings.DebtEnabled && !methods.Any(x => x.Enabled))
            throw new ArgumentException("حداقل یک روش پرداخت باید فعال باشد.");

        if (expectedRevision < 0 || expectedRevision == long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(expectedRevision));

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        long currentRevision;
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT revision FROM store_settings WHERE settings_key='store'";
            currentRevision = Convert.ToInt64(read.ExecuteScalar() ?? 0L);
        }
        if (currentRevision != expectedRevision)
        {
            tx.Rollback();
            throw new InvalidOperationException($"تنظیمات در جای دیگری تغییر کرده‌اند (نسخه فعلی: {currentRevision}، نسخه فرم: {expectedRevision}). ابتدا «بارگذاری مجدد» را بزنید؛ مقادیر فعلی فرم حفظ شده‌اند.");
        }
        var revision = currentRevision + 1;
        var normalizedMethods = methods.OrderBy(x => x.SortOrder).ThenBy(x => x.Key, StringComparer.Ordinal)
            .Select((x, index) => x with { Name = x.Name.Trim(), SortOrder = index }).ToArray();
        var normalized = settings with
        {
            StoreName = settings.StoreName.Trim(), ReceiptTitle = settings.ReceiptTitle.Trim(),
            SchemaVersion = 1, Revision = revision, CreditPaymentMethods = normalizedMethods
        };
        var json = JsonSerializer.Serialize(normalized, JsonOptions);
        using (var write = db.CreateCommand())
        {
            write.Transaction = tx;
            write.CommandText = "INSERT INTO store_settings(settings_key,settings_json,revision,updated_by,updated_at) VALUES('store',$json,$revision,$actor,CURRENT_TIMESTAMP) ON CONFLICT(settings_key) DO UPDATE SET settings_json=excluded.settings_json,revision=excluded.revision,updated_by=excluded.updated_by,updated_at=CURRENT_TIMESTAMP WHERE store_settings.revision=$expected";
            write.Parameters.AddWithValue("$json", json);
            write.Parameters.AddWithValue("$revision", revision);
            write.Parameters.AddWithValue("$actor", actor);
            write.Parameters.AddWithValue("$expected", expectedRevision);
            if (write.ExecuteNonQuery() != 1)
            {
                tx.Rollback();
                throw new InvalidOperationException("تنظیمات هم‌زمان تغییر کرده‌اند؛ ابتدا نسخه جدید را بارگذاری کنید.");
            }
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'store_settings.updated','store_settings','store',$details)";
            audit.Parameters.AddWithValue("$actor", actor);
            audit.Parameters.AddWithValue("$details", JsonSerializer.Serialize(new
            {
                revision, normalized.StoreName, normalized.ReceiptTitle, normalized.CurrencyDisplay, normalized.InvoicePaperSize,
                normalized.LowStockThreshold, normalized.CashEnabled, normalized.CardEnabled,
                normalized.DebtEnabled, creditPaymentMethods = normalized.CreditPaymentMethods
            }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static bool ValidKey(string key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= 64 &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static StoreSettings Defaults => new("بوتیک وحید", "بوتیک وحید", "تومان", 3, true, true, true);
}
