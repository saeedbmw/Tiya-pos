using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class ShiftServiceAuthorizationTests
{
    [Fact]
    public void OpenShift_rejects_forged_session_identity_without_writes()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-seller", "seller");
            var forged = seller with { Username = "other-user" };
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.OpenShift(forged, 1000));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_sessions;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='shift';"));
        });
    }

    [Fact]
    public void OpenShift_rejects_revoked_user_session_without_writes()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-seller", "seller");
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='shift-seller';");
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.OpenShift(seller, 1000));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_sessions;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='shift';"));
        });
    }

    [Fact]
    public void AddCashMovement_rejects_revoked_session_without_cash_or_audit_writes()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-seller", "seller");
            var shiftId = SeedOpenShift(database, seller);
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='shift-seller';");
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() =>
                service.AddCashMovement(seller, shiftId, "cash_in", 500, "تست"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_cash_movements;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.cash_movement';"));
        });
    }

    [Fact]
    public void CloseShift_rejects_revoked_session_without_closing_shift_or_auditing()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-seller", "seller");
            var shiftId = SeedOpenShift(database, seller);
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='shift-seller';");
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.CloseShift(seller, shiftId, 0));

            Assert.Equal("open", ScalarText(database, "SELECT status FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.closed';"));
        });
    }

    [Fact]
    public void ListRecentShifts_rejects_forged_and_revoked_manager_sessions()
    {
        WithDatabase(database =>
        {
            var manager = SeedUser(database, "shift-manager", "manager");
            var service = new ShiftService(database);
            var forged = manager with { Username = "different-manager" };
            Assert.Throws<UnauthorizedAccessException>(() => service.ListRecentShifts(forged));

            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='shift-manager';");
            Assert.Throws<UnauthorizedAccessException>(() => service.ListRecentShifts(manager));
        });
    }

    [Fact]
    public void GetSnapshot_denies_seller_access_to_another_users_shift_but_allows_manager()
    {
        WithDatabase(database =>
        {
            var firstSeller = SeedUser(database, "shift-seller-one", "seller");
            var secondSeller = SeedUser(database, "shift-seller-two", "seller");
            var manager = SeedUser(database, "shift-manager", "manager");
            var shiftId = SeedOpenShift(database, secondSeller);
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.GetSnapshot(shiftId, firstSeller));
            Assert.NotNull(service.GetSnapshot(shiftId, secondSeller));
            Assert.NotNull(service.GetSnapshot(shiftId, manager));
        });
    }

    private static UserSession SeedUser(PosDatabase database, string username, string role)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES($u,$d,'test-only',$r,1); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$u", username);
        cmd.Parameters.AddWithValue("$d", username);
        cmd.Parameters.AddWithValue("$r", role);
        var id = Convert.ToInt64(cmd.ExecuteScalar());
        return new UserSession(id, username, username, role);
    }

    private static long SeedOpenShift(PosDatabase database, UserSession user)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman,status) VALUES($id,$name,0,'open'); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$id", user.UserId);
        cmd.Parameters.AddWithValue("$name", user.Username);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static long Scalar(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string? ScalarText(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar());
    }

    private static void Execute(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-shift-auth-{Guid.NewGuid():N}.db");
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
                DataSource = path, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var poolConnection = new SqliteConnection(connectionString))
                SqliteConnection.ClearPool(poolConnection);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = path + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}
