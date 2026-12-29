using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class AuthServiceTests
{
    private const string ManagerPassword = "Manager-Strong-123!";
    private const string SellerPassword = "Seller-Strong-123!";
    private static readonly UserSession SellerActor = new(99, "seller", "فروشنده", "seller");

    [Fact]
    public void HasAnyUser_tracks_initial_manager_creation()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            Assert.False(service.HasAnyUser());
            service.CreateInitialManager("admin", "مدیر", ManagerPassword);
            Assert.True(service.HasAnyUser());
        });
    }

    [Fact]
    public void CreateInitialManager_trims_username_and_display_name_and_records_audit()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            service.CreateInitialManager("  admin  ", "  مدیر فروشگاه  ", ManagerPassword);

            var login = service.Authenticate(" ADMIN ", ManagerPassword);

            Assert.Equal(LoginStatus.Success, login.Status);
            Assert.Equal("admin", login.Session!.Username);
            Assert.Equal("مدیر فروشگاه", login.Session.DisplayName);
            Assert.True(login.Session.IsManager);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='initial_manager_created' AND actor='admin'"));
        });
    }

    [Fact]
    public void CreateInitialManager_uses_username_when_display_name_is_blank()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            service.CreateInitialManager("admin", "   ", ManagerPassword);

            var login = service.Authenticate("admin", ManagerPassword);

            Assert.Equal("admin", login.Session!.DisplayName);
        });
    }

    [Fact]
    public void CreateInitialManager_rejects_second_manager_without_extra_writes()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            service.CreateInitialManager("admin", "مدیر", ManagerPassword);

            Assert.Throws<InvalidOperationException>(() => service.CreateInitialManager("other", "مدیر دوم", ManagerPassword));

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM app_users"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='initial_manager_created'"));
        });
    }

    [Fact]
    public void CreateInitialManager_rejects_invalid_username_and_short_password()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);

            Assert.Throws<ArgumentException>(() => service.CreateInitialManager("ab", "مدیر", ManagerPassword));
            Assert.Throws<ArgumentException>(() => service.CreateInitialManager("admin", "مدیر", "short"));

            Assert.False(service.HasAnyUser());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log"));
        });
    }

    [Fact]
    public void CreateInitialManager_rolls_back_user_when_audit_insert_fails()
    {
        WithDatabase(database =>
        {
            Execute(database, """
                CREATE TRIGGER reject_initial_manager_audit
                BEFORE INSERT ON audit_log
                WHEN NEW.action='initial_manager_created'
                BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END;
                """);
            var service = new AuthService(database);

            Assert.Throws<SqliteException>(() => service.CreateInitialManager("admin", "مدیر", ManagerPassword));

            Assert.False(service.HasAnyUser());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log"));
        });
    }

    [Fact]
    public void CreateSeller_requires_manager_and_records_seller_identity()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);

            Assert.Throws<UnauthorizedAccessException>(() => service.CreateSeller(SellerActor, "seller", "فروشنده", SellerPassword));
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);

            var login = service.Authenticate("seller", SellerPassword);
            Assert.Equal(LoginStatus.Success, login.Status);
            Assert.Equal("seller", login.Session!.Role);
            Assert.False(login.Session.IsManager);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='seller_created' AND actor='admin'"));
        });
    }

    [Fact]
    public void Authenticate_is_case_insensitive_and_resets_username_whitespace()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            service.CreateInitialManager("admin", "مدیر", ManagerPassword);

            var login = service.Authenticate("  AdMiN  ", ManagerPassword);

            Assert.Equal(LoginStatus.Success, login.Status);
            Assert.Equal("admin", login.Session!.Username);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='login_success'"));
        });
    }

    [Fact]
    public void Authenticate_wrong_password_increments_failure_count_and_audits()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            service.CreateInitialManager("admin", "مدیر", ManagerPassword);

            var login = service.Authenticate("admin", "incorrect-password");

            Assert.Equal(LoginStatus.InvalidCredentials, login.Status);
            Assert.Null(login.Session);
            Assert.Equal(1L, Scalar(database, "SELECT failed_attempts FROM app_users WHERE username='admin'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='login_failed'"));
        });
    }

    [Fact]
    public void Authenticate_locks_account_after_five_failed_attempts()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            service.CreateInitialManager("admin", "مدیر", ManagerPassword);

            LoginResult? last = null;
            for (var i = 0; i < 5; i++) last = service.Authenticate("admin", "incorrect-password");

            Assert.Equal(LoginStatus.Locked, last!.Status);
            Assert.NotNull(last.LockedUntil);
            Assert.InRange((last.LockedUntil!.Value - DateTimeOffset.UtcNow).TotalMinutes, 4.8, 5.1);
            Assert.Equal(0L, Scalar(database, "SELECT failed_attempts FROM app_users WHERE username='admin'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='login_failed' AND details_json LIKE '%قفل پنج دقیقه‌ای%'"));
        });
    }

    [Fact]
    public void Authenticate_blocks_correct_password_during_active_lock_without_changing_lock()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            service.CreateInitialManager("admin", "مدیر", ManagerPassword);
            for (var i = 0; i < 5; i++) service.Authenticate("admin", "incorrect-password");
            var lockUntil = Text(database, "SELECT lock_until FROM app_users WHERE username='admin'");
            var failures = Scalar(database, "SELECT failed_attempts FROM app_users WHERE username='admin'");
            var failedAudits = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='login_failed'");

            var login = service.Authenticate("admin", ManagerPassword);

            Assert.Equal(LoginStatus.Locked, login.Status);
            Assert.Equal(lockUntil, Text(database, "SELECT lock_until FROM app_users WHERE username='admin'"));
            Assert.Equal(failures, Scalar(database, "SELECT failed_attempts FROM app_users WHERE username='admin'"));
            Assert.Equal(failedAudits, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='login_failed'"));
        });
    }

    [Fact]
    public void Authenticate_success_resets_previous_failed_attempts()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            service.CreateInitialManager("admin", "مدیر", ManagerPassword);
            service.Authenticate("admin", "incorrect-password");
            service.Authenticate("admin", "incorrect-password");

            var login = service.Authenticate("admin", ManagerPassword);

            Assert.Equal(LoginStatus.Success, login.Status);
            Assert.Equal(0L, Scalar(database, "SELECT failed_attempts FROM app_users WHERE username='admin'"));
            Assert.Null(TextOrNull(database, "SELECT lock_until FROM app_users WHERE username='admin'"));
        });
    }

    [Fact]
    public void Authenticate_returns_disabled_for_inactive_account()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);
            service.SetUserActive(manager, "seller", false);

            var login = service.Authenticate("seller", SellerPassword);

            Assert.Equal(LoginStatus.Disabled, login.Status);
            Assert.Null(login.Session);
        });
    }

    [Fact]
    public void SetUserActive_prevents_manager_from_disabling_own_session()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);

            Assert.Throws<InvalidOperationException>(() => service.SetUserActive(manager, "ADMIN", false));

            Assert.Equal(1L, Scalar(database, "SELECT is_active FROM app_users WHERE username='admin'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='user_deactivated'"));
        });
    }


    [Fact]
    public void SetUserActive_deactivates_and_reactivates_seller_with_audit()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);

            service.SetUserActive(manager, " SELLER ", false);
            Assert.Equal(LoginStatus.Disabled, service.Authenticate("seller", SellerPassword).Status);
            service.SetUserActive(manager, "seller", true);

            Assert.Equal(LoginStatus.Success, service.Authenticate("seller", SellerPassword).Status);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='user_deactivated'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='user_activated'"));
        });
    }

    [Fact]
    public void SetUserActive_no_op_does_not_create_duplicate_audit()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);
            var before = Scalar(database, "SELECT COUNT(*) FROM audit_log");

            service.SetUserActive(manager, "seller", true);

            Assert.Equal(before, Scalar(database, "SELECT COUNT(*) FROM audit_log"));
        });
    }

    [Fact]
    public void ResetPassword_requires_manager_and_invalidates_old_password()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);

            Assert.Throws<UnauthorizedAccessException>(() => service.ResetPassword(SellerActor, "seller", "New-Strong-123!"));
            service.ResetPassword(manager, "seller", "New-Strong-123!");

            Assert.Equal(LoginStatus.InvalidCredentials, service.Authenticate("seller", SellerPassword).Status);
            Assert.Equal(LoginStatus.Success, service.Authenticate("seller", "New-Strong-123!").Status);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='password_reset' AND actor='admin'"));
        });
    }

    [Fact]
    public void ResetPassword_rejects_inactive_or_missing_user_without_audit()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);
            service.SetUserActive(manager, "seller", false);
            var before = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='password_reset'");

            Assert.Throws<InvalidOperationException>(() => service.ResetPassword(manager, "seller", "New-Strong-123!"));
            Assert.Throws<InvalidOperationException>(() => service.ResetPassword(manager, "missing", "New-Strong-123!"));

            Assert.Equal(before, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='password_reset'"));
        });
    }

    [Fact]
    public void ChangeOwnPassword_requires_current_password_and_records_audit()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);

            Assert.Throws<InvalidOperationException>(() => service.ChangeOwnPassword(manager, "wrong-current", "New-Strong-123!"));
            service.ChangeOwnPassword(manager, ManagerPassword, "New-Strong-123!");

            Assert.Equal(LoginStatus.InvalidCredentials, service.Authenticate("admin", ManagerPassword).Status);
            Assert.Equal(LoginStatus.Success, service.Authenticate("admin", "New-Strong-123!").Status);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='password_changed' AND actor='admin'"));
        });
    }

    [Fact]
    public void ListUsers_requires_manager_and_returns_active_state()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);
            service.SetUserActive(manager, "seller", false);

            Assert.Throws<UnauthorizedAccessException>(() => service.ListUsers(SellerActor));
            var users = service.ListUsers(manager);

            Assert.Equal(2, users.Count);
            Assert.Contains(users, user => user.Username == "admin" && user.Role == "manager" && user.Active);
            Assert.Contains(users, user => user.Username == "seller" && user.Role == "seller" && !user.Active);
        });
    }

    [Fact]
    public void CreateSeller_rejects_forged_and_revoked_manager_sessions_without_writes()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            var forged = new UserSession(manager.UserId, "intruder", "مدیر جعلی", "manager");

            Assert.Throws<UnauthorizedAccessException>(() => service.CreateSeller(forged, "seller", "فروشنده", SellerPassword));
            Execute(database, "UPDATE app_users SET is_active=0 WHERE id=" + manager.UserId);
            Assert.Throws<UnauthorizedAccessException>(() => service.CreateSeller(manager, "seller", "فروشنده", SellerPassword));

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM app_users"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='seller_created'"));
        });
    }

    [Fact]
    public void ResetPassword_rejects_forged_and_revoked_manager_sessions_without_side_effects()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);
            var forged = new UserSession(manager.UserId, "intruder", "مدیر جعلی", "manager");
            var before = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='password_reset'");

            Assert.Throws<UnauthorizedAccessException>(() => service.ResetPassword(forged, "seller", "New-Strong-123!"));
            Execute(database, "UPDATE app_users SET is_active=0 WHERE id=" + manager.UserId);
            Assert.Throws<UnauthorizedAccessException>(() => service.ResetPassword(manager, "seller", "New-Strong-123!"));

            Assert.Equal(LoginStatus.Success, service.Authenticate("seller", SellerPassword).Status);
            Assert.Equal(before, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='password_reset'"));
        });
    }

    [Fact]
    public void SetUserActive_rejects_forged_and_revoked_manager_sessions_without_side_effects()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            service.CreateSeller(manager, "seller", "فروشنده", SellerPassword);
            var forged = new UserSession(manager.UserId, "intruder", "مدیر جعلی", "manager");
            var before = Scalar(database, "SELECT is_active FROM app_users WHERE username='seller'");
            var audits = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action IN ('user_activated','user_deactivated')");

            Assert.Throws<UnauthorizedAccessException>(() => service.SetUserActive(forged, "seller", false));
            Execute(database, "UPDATE app_users SET is_active=0 WHERE id=" + manager.UserId);
            Assert.Throws<UnauthorizedAccessException>(() => service.SetUserActive(manager, "seller", false));

            Assert.Equal(before, Scalar(database, "SELECT is_active FROM app_users WHERE username='seller'"));
            Assert.Equal(audits, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action IN ('user_activated','user_deactivated')"));
        });
    }

    [Fact]
    public void ListUsers_rejects_forged_and_revoked_manager_sessions()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            var forged = new UserSession(manager.UserId, "intruder", "مدیر جعلی", "manager");

            Assert.Throws<UnauthorizedAccessException>(() => service.ListUsers(forged));
            Execute(database, "UPDATE app_users SET is_active=0 WHERE id=" + manager.UserId);
            Assert.Throws<UnauthorizedAccessException>(() => service.ListUsers(manager));
        });
    }

    [Fact]
    public void ChangeOwnPassword_rejects_session_with_mismatched_database_identity_without_writes()
    {
        WithDatabase(database =>
        {
            var service = new AuthService(database);
            var manager = CreateManager(service);
            var forged = new UserSession(manager.UserId, "other-user", "کاربر دیگر", "manager");
            var before = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='password_changed'");

            Assert.Throws<UnauthorizedAccessException>(() => service.ChangeOwnPassword(forged, ManagerPassword, "New-Strong-123!"));

            Assert.Equal(LoginStatus.Success, service.Authenticate("admin", ManagerPassword).Status);
            Assert.Equal(before, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='password_changed'"));
        });
    }

    private static UserSession CreateManager(AuthService service)
    {
        service.CreateInitialManager("admin", "مدیر", ManagerPassword);
        return service.Authenticate("admin", ManagerPassword).Session!;
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-auth-{Guid.NewGuid():N}.db");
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

    private static string? TextOrNull(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToString(value);
    }
}
