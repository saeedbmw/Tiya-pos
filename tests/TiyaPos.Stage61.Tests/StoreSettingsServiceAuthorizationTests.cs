using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class StoreSettingsServiceAuthorizationTests
{
    private const string ManagerPassword = "Manager-Strong-123!";
    private const string SellerPassword = "Seller-Strong-123!";

    [Fact]
    public void Save_persists_backup_schedule_frequency_directory_and_enabled_state()
    {
        WithDatabase(database => {
            var (auth, manager) = CreateManager(database); var service = new StoreSettingsService(database);
            var configured = StoreSettingsService.Defaults with { BackupScheduleEnabled = false, BackupFrequency = "monthly", BackupDirectory = Path.Combine(Path.GetTempPath(), "tiya-backups") };
            service.Save(configured, manager, 0); var loaded = service.Load();
            Assert.False(loaded.BackupScheduleEnabled); Assert.Equal("monthly", loaded.BackupFrequency); Assert.Equal(configured.BackupDirectory, loaded.BackupDirectory);
        });
    }

    [Fact]
    public void Save_rejects_invalid_backup_frequency_without_persisting_settings()
    {
        WithDatabase(database => {
            var (auth, manager) = CreateManager(database); var service = new StoreSettingsService(database);
            Assert.Throws<ArgumentException>(() => service.Save(StoreSettingsService.Defaults with { BackupFrequency = "hourly" }, manager, 0));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM store_settings WHERE settings_key='store'"));
        });
    }

    [Fact]
    public void Save_rejects_seller_session_without_settings_or_audit_changes()
    {
        WithDatabase(database =>
        {
            var (auth, manager) = CreateManager(database);
            auth.CreateSeller(manager, "seller", "فروشنده", SellerPassword);
            var seller = auth.Authenticate("seller", SellerPassword).Session!;
            AssertRejectedWithoutSideEffects(database, manager, seller);
        });
    }

    [Fact]
    public void Save_rejects_seller_session_with_forged_manager_role_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (auth, manager) = CreateManager(database);
            auth.CreateSeller(manager, "seller", "فروشنده", SellerPassword);
            var seller = auth.Authenticate("seller", SellerPassword).Session!;
            var forged = seller with { Role = "manager" };
            AssertRejectedWithoutSideEffects(database, manager, forged);
        });
    }

    [Fact]
    public void Save_rejects_manager_session_with_forged_user_id_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, manager) = CreateManager(database);
            var forged = manager with { UserId = manager.UserId + 1000 };
            AssertRejectedWithoutSideEffects(database, manager, forged);
        });
    }

    [Fact]
    public void Save_rejects_manager_session_with_forged_username_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, manager) = CreateManager(database);
            var forged = manager with { Username = "intruder" };
            AssertRejectedWithoutSideEffects(database, manager, forged);
        });
    }

    [Fact]
    public void Save_rejects_disabled_manager_session_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, manager) = CreateManager(database);
            var service = new StoreSettingsService(database);
            SeedSettings(service, manager);
            Execute(database, $"UPDATE app_users SET is_active=0 WHERE id={manager.UserId}");
            AssertUnchangedAfterRejectedSave(database, service, manager);
        });
    }

    private static void AssertRejectedWithoutSideEffects(PosDatabase database, UserSession validManager, UserSession attemptedActor)
    {
        var service = new StoreSettingsService(database);
        SeedSettings(service, validManager);
        AssertUnchangedAfterRejectedSave(database, service, attemptedActor);
    }

    private static void SeedSettings(StoreSettingsService service, UserSession manager)
    {
        service.Save(StoreSettingsService.Defaults with { StoreName = "نام اولیه فروشگاه" }, manager, 0);
    }

    private static void AssertUnchangedAfterRejectedSave(PosDatabase database, StoreSettingsService service, UserSession attemptedActor)
    {
        var beforeJson = Text(database, "SELECT settings_json FROM store_settings WHERE settings_key='store'");
        var beforeRevision = Scalar(database, "SELECT revision FROM store_settings WHERE settings_key='store'");
        var beforeAudit = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='store_settings.updated'");
        var changed = StoreSettingsService.Defaults with { StoreName = "تغییر غیرمجاز" };

        Assert.Throws<UnauthorizedAccessException>(() => service.Save(changed, attemptedActor, beforeRevision));

        Assert.Equal(beforeJson, Text(database, "SELECT settings_json FROM store_settings WHERE settings_key='store'"));
        Assert.Equal(beforeRevision, Scalar(database, "SELECT revision FROM store_settings WHERE settings_key='store'"));
        Assert.Equal(beforeAudit, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='store_settings.updated'"));
    }

    private static (AuthService Auth, UserSession Manager) CreateManager(PosDatabase database)
    {
        var auth = new AuthService(database);
        auth.CreateInitialManager("admin", "مدیر", ManagerPassword);
        return (auth, auth.Authenticate("admin", ManagerPassword).Session!);
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-settings-auth-{Guid.NewGuid():N}.db");
        try
        {
            var database = new PosDatabase(path);
            database.Initialize();
            action(database);
        }
        finally
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var pool = new SqliteConnection(connectionString))
                SqliteConnection.ClearPool(pool);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = path + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }

    private static void Execute(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string Text(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }
}
