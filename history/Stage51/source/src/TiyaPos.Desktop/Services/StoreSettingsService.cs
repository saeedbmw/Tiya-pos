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
    int SchemaVersion = 1,
    long Revision = 0);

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

    public void Save(StoreSettings settings, string actor)
    {
        if (string.IsNullOrWhiteSpace(actor)) throw new ArgumentException("شناسه کاربر الزامی است.", nameof(actor));
        if (string.IsNullOrWhiteSpace(settings.StoreName) || settings.StoreName.Trim().Length > 80)
            throw new ArgumentException("نام فروشگاه باید بین ۱ تا ۸۰ نویسه باشد.");
        if (string.IsNullOrWhiteSpace(settings.ReceiptTitle) || settings.ReceiptTitle.Trim().Length > 120)
            throw new ArgumentException("عنوان فاکتور باید بین ۱ تا ۱۲۰ نویسه باشد.");
        if (settings.CurrencyDisplay != "تومان") throw new ArgumentException("واحد نمایش نسخه اول فقط تومان است.");
        if (settings.LowStockThreshold is < 0 or > 100000) throw new ArgumentOutOfRangeException(nameof(settings.LowStockThreshold));
        if (!settings.CashEnabled && !settings.CardEnabled && !settings.DebtEnabled)
            throw new ArgumentException("حداقل یک روش پرداخت باید فعال باشد.");

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        long revision;
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT revision FROM store_settings WHERE settings_key='store'";
            revision = Convert.ToInt64(read.ExecuteScalar() ?? 0L) + 1;
        }
        var normalized = settings with
        {
            StoreName = settings.StoreName.Trim(), ReceiptTitle = settings.ReceiptTitle.Trim(),
            SchemaVersion = 1, Revision = revision
        };
        var json = JsonSerializer.Serialize(normalized, JsonOptions);
        using (var write = db.CreateCommand())
        {
            write.Transaction = tx;
            write.CommandText = "INSERT INTO store_settings(settings_key,settings_json,revision,updated_by,updated_at) VALUES('store',$json,$revision,$actor,CURRENT_TIMESTAMP) ON CONFLICT(settings_key) DO UPDATE SET settings_json=excluded.settings_json,revision=excluded.revision,updated_by=excluded.updated_by,updated_at=CURRENT_TIMESTAMP";
            write.Parameters.AddWithValue("$json", json);
            write.Parameters.AddWithValue("$revision", revision);
            write.Parameters.AddWithValue("$actor", actor);
            write.ExecuteNonQuery();
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'store_settings.updated','store_settings','store',$details)";
            audit.Parameters.AddWithValue("$actor", actor);
            audit.Parameters.AddWithValue("$details", JsonSerializer.Serialize(new { revision, normalized.StoreName, normalized.ReceiptTitle, normalized.CurrencyDisplay, normalized.LowStockThreshold, normalized.CashEnabled, normalized.CardEnabled, normalized.DebtEnabled }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public static StoreSettings Defaults => new("بوتیک وحید", "بوتیک وحید", "تومان", 3, true, true, true);
}
