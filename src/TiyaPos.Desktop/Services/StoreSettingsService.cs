using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace TiyaPos.Services;

public sealed record StoreSettings(
    string StoreName,
    string ReceiptTitle,
    string CurrencyDisplay,
    int LowStockThreshold,
    bool CashEnabled,
    bool CardEnabled,
    bool DebtEnabled,
    int SchemaVersion = 2,
    long Revision = 0,
    string ReceiptPrinterName = "",
    int ReceiptPaperWidthMm = 80,
    bool BackupScheduleEnabled = true,
    string BackupFrequency = "daily",
    string BackupDirectory = "");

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
        return settings with { Revision = reader.GetInt64(1) };
    }

    private static string RequireManager(SqliteConnection db, SqliteTransaction tx, UserSession actor)
    {
        if (actor is null || !actor.IsManager)
            throw new UnauthorizedAccessException("فقط مدیر فعال مجاز به تغییر تنظیمات فروشگاه است.");

        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT username FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role='manager' AND is_active=1";
        cmd.Parameters.AddWithValue("$id", actor.UserId);
        cmd.Parameters.AddWithValue("$username", actor.Username);
        var username = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(username))
            throw new UnauthorizedAccessException("نشست مدیر معتبر یا فعال نیست.");
        return username;
    }

    public void Save(StoreSettings settings, UserSession actor, long expectedRevision)
    {
        if (string.IsNullOrWhiteSpace(settings.StoreName) || settings.StoreName.Trim().Length > 80)
            throw new ArgumentException("نام فروشگاه باید بین ۱ تا ۸۰ نویسه باشد.");
        if (string.IsNullOrWhiteSpace(settings.ReceiptTitle) || settings.ReceiptTitle.Trim().Length > 120)
            throw new ArgumentException("عنوان فاکتور باید بین ۱ تا ۱۲۰ نویسه باشد.");
        if (settings.CurrencyDisplay != "تومان") throw new ArgumentException("واحد نمایش نسخه اول فقط تومان است.");
        if (settings.LowStockThreshold is < 0 or > 100000) throw new ArgumentOutOfRangeException(nameof(settings.LowStockThreshold));
        if (!settings.CashEnabled && !settings.CardEnabled && !settings.DebtEnabled)
            throw new ArgumentException("حداقل یک روش پرداخت باید فعال باشد.");
        if (settings.ReceiptPrinterName is null || settings.ReceiptPrinterName.Trim().Length > 256)
            throw new ArgumentException("نام چاپگر رسید نباید بیشتر از ۲۵۶ نویسه باشد.", nameof(settings));
        _ = ReceiptPrintingService.NormalizePaperWidth(settings.ReceiptPaperWidthMm);
        if (settings.BackupFrequency is not ("daily" or "weekly" or "monthly")) throw new ArgumentException("بازه پشتیبان‌گیری نامعتبر است.", nameof(settings));
        if (settings.BackupDirectory is null || settings.BackupDirectory.Trim().Length > 1024) throw new ArgumentException("مسیر پوشه پشتیبان نامعتبر است.", nameof(settings));

        if (expectedRevision < 0 || expectedRevision == long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(expectedRevision));

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx, actor);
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
        var normalized = settings with
        {
            StoreName = settings.StoreName.Trim(),
            ReceiptTitle = settings.ReceiptTitle.Trim(),
            ReceiptPrinterName = settings.ReceiptPrinterName.Trim(),
            BackupDirectory = settings.BackupDirectory.Trim(),
            SchemaVersion = 2,
            Revision = revision
        };
        var json = JsonSerializer.Serialize(normalized, JsonOptions);
        using (var write = db.CreateCommand())
        {
            write.Transaction = tx;
            write.CommandText = "INSERT INTO store_settings(settings_key,settings_json,revision,updated_by,updated_at) VALUES('store',$json,$revision,$actor,CURRENT_TIMESTAMP) ON CONFLICT(settings_key) DO UPDATE SET settings_json=excluded.settings_json,revision=excluded.revision,updated_by=excluded.updated_by,updated_at=CURRENT_TIMESTAMP WHERE store_settings.revision=$expected";
            write.Parameters.AddWithValue("$json", json);
            write.Parameters.AddWithValue("$revision", revision);
            write.Parameters.AddWithValue("$actor", actorName);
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
            audit.Parameters.AddWithValue("$actor", actorName);
            audit.Parameters.AddWithValue("$details", JsonSerializer.Serialize(new { revision, normalized.StoreName, normalized.ReceiptTitle, normalized.CurrencyDisplay, normalized.LowStockThreshold, normalized.CashEnabled, normalized.CardEnabled, normalized.DebtEnabled, normalized.ReceiptPrinterName, normalized.ReceiptPaperWidthMm, normalized.BackupScheduleEnabled, normalized.BackupFrequency, normalized.BackupDirectory }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public static StoreSettings Defaults => new("بوتیک وحید", "بوتیک وحید", "تومان", 3, true, true, true,
        SchemaVersion: 2, ReceiptPrinterName: "", ReceiptPaperWidthMm: 80);
}
