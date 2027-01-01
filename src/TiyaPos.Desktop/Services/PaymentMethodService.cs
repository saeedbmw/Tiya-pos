using Microsoft.Data.Sqlite;
using TiyaPos;

namespace TiyaPos.Services;

public sealed record PaymentMethod(string MethodId, string Title, string MethodGroup, bool IsActive, int SortOrder, bool IsSystem)
{
    public string GroupLabel => MethodGroup switch
    {
        "cash" => "نقدی", "card" => "کارت / کارتخوان", "store_credit" => "نسیه فروشگاه",
        "provider_credit" => "اعتباری ارائه‌دهنده", _ => MethodGroup
    };
}

public sealed class PaymentMethodService(PosDatabase database)
{
    private readonly PosDatabase _database = database;

    public IReadOnlyList<PaymentMethod> GetAll()
    {
        using var db = _database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT method_id,title,method_group,is_active,sort_order,is_system FROM payment_methods ORDER BY sort_order,title COLLATE NOCASE";
        using var r = cmd.ExecuteReader(); var items = new List<PaymentMethod>();
        while (r.Read()) items.Add(Read(r));
        return items;
    }

    public IReadOnlyList<PaymentMethod> GetActive() => GetAll().Where(x => x.IsActive).ToArray();

    public PaymentMethod Resolve(PaymentAllocation allocation)
    {
        if (allocation is null) throw new ArgumentNullException(nameof(allocation));
        if (string.IsNullOrWhiteSpace(allocation.Method) || allocation.Method.Trim().Length > 60)
            throw new InvalidOperationException("عنوان روش پرداخت معتبر نیست.");
        if (allocation.MethodId is not null &&
            (string.IsNullOrWhiteSpace(allocation.MethodId) || allocation.MethodId.Length > 128))
            throw new InvalidOperationException("شناسه روش پرداخت معتبر نیست.");
        using var db = _database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = allocation.MethodId is null
            ? "SELECT method_id,title,method_group,is_active,sort_order,is_system FROM payment_methods WHERE title=$title COLLATE NOCASE"
            : "SELECT method_id,title,method_group,is_active,sort_order,is_system FROM payment_methods WHERE method_id=$id";
        if (allocation.MethodId is null) cmd.Parameters.AddWithValue("$title", allocation.Method.Trim());
        else cmd.Parameters.AddWithValue("$id", allocation.MethodId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException($"روش پرداخت «{allocation.Method}» تعریف نشده است.");
        var method = Read(r);
        return method;
    }

    public PaymentMethod AddProviderCreditMethod(string title, UserSession actor)
    {
        var name = NormalizeTitle(title);  var id = "provider-credit:" + Guid.NewGuid().ToString("N");
        using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx, actor);
        EnsureUniqueTitle(db, tx, name, null);
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO payment_methods(method_id,title,method_group,is_active,sort_order,is_system,config_json) VALUES($id,$title,'provider_credit',1,COALESCE((SELECT MAX(sort_order) FROM payment_methods),0)+10,0,'{}')";
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$title", name); cmd.ExecuteNonQuery();
        }
        Audit(db, tx, actorName, "payment_method.created", id, new { title = name, methodGroup = "provider_credit" });
        tx.Commit(); return GetAll().Single(x => x.MethodId == id);
    }

    public void Rename(string methodId, string title, UserSession actor)
    {
        using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx, actor);
        using (var exists = db.CreateCommand())
        {
            exists.Transaction = tx;
            exists.CommandText = "SELECT COUNT(*) FROM payment_methods WHERE method_id=$id";
            exists.Parameters.AddWithValue("$id", methodId);
            if (Convert.ToInt32(exists.ExecuteScalar()) != 1)
                throw new InvalidOperationException("روش پرداخت پیدا نشد.");
        }
        var name = NormalizeTitle(title);
        EnsureUniqueTitle(db, tx, name, methodId);
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE payment_methods SET title=$title,updated_at=CURRENT_TIMESTAMP WHERE method_id=$id";
        cmd.Parameters.AddWithValue("$title", name); cmd.Parameters.AddWithValue("$id", methodId);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("روش پرداخت پیدا نشد.");
        Audit(db, tx, actorName, "payment_method.renamed", methodId, new { title = name }); tx.Commit();
    }

    public void SetActive(string methodId, bool active, UserSession actor)
    {
         using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx, actor);
        using (var exists = db.CreateCommand())
        {
            exists.Transaction = tx;
            exists.CommandText = "SELECT COUNT(*) FROM payment_methods WHERE method_id=$id";
            exists.Parameters.AddWithValue("$id", methodId);
            if (Convert.ToInt32(exists.ExecuteScalar()) != 1)
                throw new InvalidOperationException("روش پرداخت پیدا نشد.");
        }
        if (!active)
        {
            using var count = db.CreateCommand(); count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM payment_methods WHERE is_active=1 AND method_id<>$id";
            count.Parameters.AddWithValue("$id", methodId);
            if (Convert.ToInt32(count.ExecuteScalar()) == 0) throw new InvalidOperationException("حداقل یک روش پرداخت باید فعال باقی بماند.");
        }
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE payment_methods SET is_active=$active,updated_at=CURRENT_TIMESTAMP WHERE method_id=$id";
        cmd.Parameters.AddWithValue("$active", active ? 1 : 0); cmd.Parameters.AddWithValue("$id", methodId);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("روش پرداخت پیدا نشد.");
        Audit(db, tx, actorName, active ? "payment_method.activated" : "payment_method.deactivated", methodId, new { active }); tx.Commit();
    }

    public void Move(string methodId, int direction, UserSession actor)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
         using var db = _database.OpenConnection(); using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx, actor);
        var ids = new List<string>();
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx; read.CommandText = "SELECT method_id FROM payment_methods ORDER BY sort_order,title COLLATE NOCASE";
            using var r = read.ExecuteReader(); while (r.Read()) ids.Add(r.GetString(0));
        }
        var index = ids.IndexOf(methodId); if (index < 0) throw new InvalidOperationException("روش پرداخت پیدا نشد.");
        var target = index + direction; if (target >= 0 && target < ids.Count) (ids[index], ids[target]) = (ids[target], ids[index]);
        for (var i = 0; i < ids.Count; i++)
        {
            using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "UPDATE payment_methods SET sort_order=$order WHERE method_id=$id";
            cmd.Parameters.AddWithValue("$order", (i + 1) * 10); cmd.Parameters.AddWithValue("$id", ids[i]); cmd.ExecuteNonQuery();
        }
        Audit(db, tx, actorName, "payment_method.reordered", methodId, new { direction }); tx.Commit();
    }

    private static string RequireManager(SqliteConnection db, SqliteTransaction tx, UserSession actor)
    {
        if (actor is null || !actor.IsManager)
            throw new UnauthorizedAccessException("فقط مدیر فعال مجاز به تغییر روش‌های پرداخت است.");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT username FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role='manager' AND is_active=1";
        cmd.Parameters.AddWithValue("$id", actor.UserId);
        cmd.Parameters.AddWithValue("$username", actor.Username);
        var persistedUsername = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(persistedUsername))
            throw new UnauthorizedAccessException("نشست مدیر معتبر یا فعال نیست.");
        return persistedUsername;
    }

    private static PaymentMethod Read(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3) == 1, r.GetInt32(4), r.GetInt32(5) == 1);
    private static void EnsureUniqueTitle(SqliteConnection db, SqliteTransaction tx, string title, string? exceptMethodId)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = exceptMethodId is null
            ? "SELECT COUNT(*) FROM payment_methods WHERE title=$title COLLATE NOCASE"
            : "SELECT COUNT(*) FROM payment_methods WHERE title=$title COLLATE NOCASE AND method_id<>$id";
        cmd.Parameters.AddWithValue("$title", title);
        if (exceptMethodId is not null) cmd.Parameters.AddWithValue("$id", exceptMethodId);
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 0)
            throw new InvalidOperationException("این عنوان برای یک روش پرداخت دیگر ثبت شده است.");
    }

    private static string NormalizeTitle(string title)
    {
        var value = (title ?? string.Empty).Trim();
        if (value.Length is < 2 or > 60) throw new ArgumentException("عنوان روش پرداخت باید بین ۲ تا ۶۰ نویسه باشد.");
        return value;
    }
    private static void Audit(SqliteConnection db, SqliteTransaction tx, string actor, string action, string id, object details)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,$action,'payment_method',$id,$details)";
        cmd.Parameters.AddWithValue("$actor", actor); cmd.Parameters.AddWithValue("$action", action); cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(details)); cmd.ExecuteNonQuery();
    }
}
