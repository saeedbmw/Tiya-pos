using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;

namespace TiyaPos.Services;

public sealed record UserSession(long UserId, string Username, string DisplayName, string Role)
{
    public bool IsManager => Role == "manager";
}

public enum LoginStatus { Success, InvalidCredentials, Locked, Disabled }
public sealed record LoginResult(LoginStatus Status, UserSession? Session = null, DateTimeOffset? LockedUntil = null);

public sealed class AuthService
{
    private const int Iterations = 310_000;
    private readonly PosDatabase _database;
    public AuthService(PosDatabase database) => _database = database;

    public bool HasAnyUser()
    {
        using var db = _database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM app_users)";
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    }

    public void CreateInitialManager(string username, string displayName, string password)
    {
        ValidateCredentials(username, password);
        using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        using var count = db.CreateCommand(); count.Transaction = tx; count.CommandText = "SELECT COUNT(*) FROM app_users";
        if (Convert.ToInt64(count.ExecuteScalar()) != 0) throw new InvalidOperationException("حساب اولیه قبلاً ساخته شده است.");
        InsertUser(db, tx, username, displayName, password, "manager");
        Audit(db, tx, username.Trim(), "initial_manager_created", "app_user", username.Trim(), "راه‌اندازی حساب مدیر اصلی");
        tx.Commit();
    }

    public void CreateSeller(UserSession actor, string username, string displayName, string password)
    {
        using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        RequireManager(actor, db, tx); ValidateCredentials(username, password);
        InsertUser(db, tx, username, displayName, password, "seller");
        Audit(db, tx, actor.Username, "seller_created", "app_user", username, "ایجاد حساب فروشنده"); tx.Commit();
    }

    public void ResetPassword(UserSession actor, string username, string newPassword)
    {
        using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        RequireManager(actor, db, tx); ValidatePassword(newPassword);
        var hash = HashPassword(newPassword);
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE app_users SET password_hash=$h, failed_attempts=0, lock_until=NULL, password_changed_at=CURRENT_TIMESTAMP WHERE username=$u AND is_active=1";
        cmd.Parameters.AddWithValue("$h", hash); cmd.Parameters.AddWithValue("$u", username);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("کاربر فعال پیدا نشد.");
        Audit(db, tx, actor.Username, "password_reset", "app_user", username, "بازنشانی رمز توسط مدیر"); tx.Commit();
    }

    public void ChangeOwnPassword(UserSession actor, string currentPassword, string newPassword)
    {
        ValidatePassword(newPassword);
        using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        using var read = db.CreateCommand(); read.Transaction = tx; read.CommandText = "SELECT username,role,password_hash FROM app_users WHERE id=$id AND is_active=1"; read.Parameters.AddWithValue("$id", actor.UserId);
        using var reader = read.ExecuteReader();
        if (!reader.Read()) throw new UnauthorizedAccessException("نشست کاربر معتبر یا فعال نیست.");
        var storedUsername = reader.GetString(0);
        var storedRole = reader.GetString(1);
        var stored = reader.GetString(2);
        reader.Close();
        if (!string.Equals(storedUsername, actor.Username, StringComparison.Ordinal) ||
            !string.Equals(storedRole, actor.Role, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("هویت نشست با حساب کاربری مطابقت ندارد.");
        if (!VerifyPassword(currentPassword, stored)) throw new InvalidOperationException("رمز فعلی صحیح نیست.");
        using var update = db.CreateCommand(); update.Transaction = tx; update.CommandText = "UPDATE app_users SET password_hash=$h,password_changed_at=CURRENT_TIMESTAMP WHERE id=$id";
        update.Parameters.AddWithValue("$h", HashPassword(newPassword)); update.Parameters.AddWithValue("$id", actor.UserId); update.ExecuteNonQuery();
        Audit(db, tx, actor.Username, "password_changed", "app_user", actor.Username, "تغییر رمز توسط خود کاربر"); tx.Commit();
    }

    public void SetUserActive(UserSession actor, string username, bool active)
    {
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        RequireManager(actor, db, tx);
        if (string.Equals(actor.Username, username, StringComparison.OrdinalIgnoreCase) && !active)
            throw new InvalidOperationException("مدیر نمی‌تواند حسابی را که با آن وارد شده غیرفعال کند.");
        using var target = db.CreateCommand();
        target.Transaction = tx;
        target.CommandText = "SELECT role,is_active FROM app_users WHERE username=$u COLLATE NOCASE";
        target.Parameters.AddWithValue("$u", username.Trim());
        using var reader = target.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("کاربر پیدا نشد.");
        var role = reader.GetString(0);
        var wasActive = reader.GetInt32(1) == 1;
        reader.Close();
        if (wasActive == active) { tx.Commit(); return; }
        if (!active && role == "manager")
        {
            using var count = db.CreateCommand(); count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM app_users WHERE role='manager' AND is_active=1";
            if (Convert.ToInt32(count.ExecuteScalar()) <= 1)
                throw new InvalidOperationException("امکان غیرفعال‌کردن آخرین مدیر فعال وجود ندارد.");
        }
        using var update = db.CreateCommand(); update.Transaction = tx;
        update.CommandText = "UPDATE app_users SET is_active=$a,failed_attempts=0,lock_until=NULL WHERE username=$u COLLATE NOCASE";
        update.Parameters.AddWithValue("$a", active ? 1 : 0); update.Parameters.AddWithValue("$u", username.Trim()); update.ExecuteNonQuery();
        Audit(db, tx, actor.Username, active ? "user_activated" : "user_deactivated", "app_user", username, active ? "فعال‌سازی حساب" : "غیرفعال‌سازی حساب؛ سوابق حفظ شدند");
        tx.Commit();
    }

    public LoginResult Authenticate(string username, string password)
    {
        using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT id,username,display_name,password_hash,role,is_active,failed_attempts,lock_until FROM app_users WHERE username=$u COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$u", username.Trim());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) { reader.Close(); tx.Commit(); return new(LoginStatus.InvalidCredentials); }
        var id=reader.GetInt64(0); var user=reader.GetString(1); var display=reader.GetString(2); var hash=reader.GetString(3); var role=reader.GetString(4); var active=reader.GetInt32(5)==1; var failures=reader.GetInt32(6); var lockText=reader.IsDBNull(7)?null:reader.GetString(7); reader.Close();
        if (!active) { tx.Commit(); return new(LoginStatus.Disabled); }
        if (DateTimeOffset.TryParse(lockText, out var until) && until > DateTimeOffset.UtcNow) { tx.Commit(); return new(LoginStatus.Locked, null, until); }
        if (!VerifyPassword(password, hash))
        {
            failures++;
            DateTimeOffset? newLock = failures >= 5 ? DateTimeOffset.UtcNow.AddMinutes(5) : null;
            using var fail = db.CreateCommand(); fail.Transaction=tx;
            fail.CommandText = "UPDATE app_users SET failed_attempts=$f, lock_until=$l WHERE id=$id";
            fail.Parameters.AddWithValue("$f", newLock.HasValue ? 0 : failures);
            fail.Parameters.AddWithValue("$l", newLock?.ToString("O") ?? (object)DBNull.Value); fail.Parameters.AddWithValue("$id", id); fail.ExecuteNonQuery();
            Audit(db,tx,user,"login_failed","app_user",id.ToString(),newLock.HasValue?"قفل پنج دقیقه‌ای پس از پنج تلاش ناموفق":$"تلاش ناموفق شماره {failures}");
            tx.Commit(); return newLock.HasValue ? new(LoginStatus.Locked,null,newLock) : new(LoginStatus.InvalidCredentials);
        }
        using (var success=db.CreateCommand()) { success.Transaction=tx; success.CommandText="UPDATE app_users SET failed_attempts=0,lock_until=NULL WHERE id=$id"; success.Parameters.AddWithValue("$id",id); success.ExecuteNonQuery(); }
        Audit(db,tx,user,"login_success","app_user",id.ToString(),"ورود موفق"); tx.Commit();
        return new(LoginStatus.Success,new UserSession(id,user,display,role));
    }

#if DEBUG
    internal UserSession CreateDevelopmentBypassSession()
    {
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id,username,display_name FROM app_users WHERE role='manager' AND is_active=1 ORDER BY id LIMIT 1";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("برای اجرای توسعه‌ای، ابتدا باید یک حساب مدیر فعال ساخته شود.");
        var id = reader.GetInt64(0);
        var username = reader.GetString(1);
        var displayName = reader.GetString(2);
        reader.Close();
        Audit(db, tx, username, "development_login_bypass", "app_user", id.ToString(), "ورود موقت توسعه‌ای؛ فقط در نسخه Debug");
        tx.Commit();
        return new UserSession(id, username, displayName, "manager");
    }
#endif
    public IReadOnlyList<(string Username,string DisplayName,string Role,bool Active)> ListUsers(UserSession actor)
    {
        var rows=new List<(string,string,string,bool)>(); using var db=_database.OpenConnection(); using var tx=db.BeginTransaction();
        RequireManager(actor, db, tx);
        using var cmd=db.CreateCommand(); cmd.Transaction=tx;
        cmd.CommandText="SELECT username,display_name,role,is_active FROM app_users ORDER BY role,username";
        using (var r=cmd.ExecuteReader()) while(r.Read()) rows.Add((r.GetString(0),r.GetString(1),r.GetString(2),r.GetInt32(3)==1));
        tx.Commit(); return rows;
    }

    private static void InsertUser(SqliteConnection db, SqliteTransaction tx, string username,string displayName,string password,string role)
    {
        using var cmd=db.CreateCommand(); cmd.Transaction=tx; cmd.CommandText="INSERT INTO app_users(username,display_name,password_hash,role,password_changed_at) VALUES($u,$d,$h,$r,CURRENT_TIMESTAMP)";
        cmd.Parameters.AddWithValue("$u",username.Trim()); cmd.Parameters.AddWithValue("$d",string.IsNullOrWhiteSpace(displayName)?username.Trim():displayName.Trim()); cmd.Parameters.AddWithValue("$h",HashPassword(password)); cmd.Parameters.AddWithValue("$r",role); cmd.ExecuteNonQuery();
    }
    private static void Audit(SqliteConnection db,SqliteTransaction tx,string actor,string action,string entity,string? id,string details)
    { using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,$x,$e,$i,$d)";cmd.Parameters.AddWithValue("$a",actor);cmd.Parameters.AddWithValue("$x",action);cmd.Parameters.AddWithValue("$e",entity);cmd.Parameters.AddWithValue("$i",(object?)id??DBNull.Value);cmd.Parameters.AddWithValue("$d",details);cmd.ExecuteNonQuery(); }
    private static void RequireManager(UserSession actor, SqliteConnection db, SqliteTransaction tx)
    {
        if (actor is null || !actor.IsManager)
            throw new UnauthorizedAccessException("این عملیات فقط برای مدیر مجاز است.");

        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT username,role,is_active FROM app_users WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", actor.UserId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read() ||
            reader.GetInt32(2) != 1 ||
            !string.Equals(reader.GetString(1), "manager", StringComparison.Ordinal) ||
            !string.Equals(reader.GetString(0), actor.Username, StringComparison.Ordinal) ||
            !string.Equals(actor.Role, "manager", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("نشست مدیر معتبر یا فعال نیست.");
    }
    private static void ValidateCredentials(string username,string password) { if(string.IsNullOrWhiteSpace(username)||username.Trim().Length<3||username.Length>64) throw new ArgumentException("نام کاربری باید حداقل ۳ نویسه باشد."); ValidatePassword(password); }
    private static void ValidatePassword(string password) { if(string.IsNullOrWhiteSpace(password)||password.Length<10) throw new ArgumentException("رمز عبور باید حداقل ۱۰ نویسه داشته باشد."); }
    private static string HashPassword(string password) { var salt=RandomNumberGenerator.GetBytes(16); var hash=Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password),salt,Iterations,HashAlgorithmName.SHA256,32); return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}"; }
    private static bool VerifyPassword(string password,string encoded) { try { var p=encoded.Split('$'); if(p.Length!=4||p[0]!="pbkdf2-sha256") return false; var salt=Convert.FromBase64String(p[2]); var expected=Convert.FromBase64String(p[3]); var actual=Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password),salt,int.Parse(p[1]),HashAlgorithmName.SHA256,expected.Length); return CryptographicOperations.FixedTimeEquals(actual,expected); } catch { return false; } }
}
