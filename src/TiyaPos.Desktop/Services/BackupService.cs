using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace TiyaPos.Services;

public sealed record BackupInfo(string Path, DateTime CreatedAt, long SizeBytes, bool IsAutomatic);

/// <summary>SQLite-consistent local backup and restore. Cloud encryption/upload is intentionally not claimed here.</summary>
public sealed class BackupService(PosDatabase database)
{
    public string DefaultBackupDirectory => Path.Combine(Path.GetDirectoryName(database.DatabasePath)!, "Backups");
    private const int AutomaticRetention = 30;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> RestoreLocks = new(StringComparer.OrdinalIgnoreCase);

    public string CreateBackup(string destinationPath, UserSession actor, bool automatic = false)
    {
        if (!automatic && !actor.IsManager) throw new UnauthorizedAccessException("تهیه نسخه پشتیبان فقط برای مدیر مجاز است.");
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("مسیر فایل پشتیبان مشخص نشده است.");
        var fullPath = Path.GetFullPath(destinationPath);
        if (string.Equals(fullPath, database.DatabasePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("مسیر پشتیبان نمی‌تواند با فایل اصلی پایگاه داده یکسان باشد.");
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = database.OpenConnection())
            {
                using (var checkpoint = source.CreateCommand()) { checkpoint.CommandText = "PRAGMA wal_checkpoint(FULL);"; checkpoint.ExecuteNonQuery(); }
                var destinationString = new SqliteConnectionStringBuilder { DataSource = temp, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true, Pooling = false }.ToString();
                using (var destination = new SqliteConnection(destinationString))
                {
                    destination.Open();
                    source.BackupDatabase(destination);
                    using (var integrity = destination.CreateCommand())
                    {
                        integrity.CommandText = "PRAGMA integrity_check;";
                        var result = Convert.ToString(integrity.ExecuteScalar());
                        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("بررسی سلامت نسخه پشتیبان موفق نبود: " + result);
                    }
                    destination.Close();
                }
            }
            if (File.Exists(fullPath)) throw new IOException("Backup destination already exists.");
            File.Move(temp, fullPath);
            var manifest = new { product = "TIYA POS", formatVersion = 1, createdAtUtc = DateTime.UtcNow, automatic, databaseFile = Path.GetFileName(fullPath) };
            File.WriteAllText(fullPath + ".json", JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            WriteAudit(actor.Username, automatic ? "backup.automatic" : "backup.manual", fullPath);
            return fullPath;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public string CreateAutomaticDailyBackup()
    {
        Directory.CreateDirectory(DefaultBackupDirectory);
        var today = DateTime.Now.ToString("yyyyMMdd");
        var existing = Directory.GetFiles(DefaultBackupDirectory, $"TIYA_AUTO_{today}_*.db").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (existing is not null) return existing;
        var path = Path.Combine(DefaultBackupDirectory, $"TIYA_AUTO_{today}_{DateTime.Now:HHmmss}.db");
        var systemActor = new UserSession(0, "system", "System", "manager");
        CreateBackup(path, systemActor, automatic: true);
        PruneAutomaticBackups();
        return path;
    }

    public IReadOnlyList<BackupInfo> ListBackups(string? directory = null)
    {
        var folder = directory ?? DefaultBackupDirectory;
        if (!Directory.Exists(folder)) return [];
        return Directory.GetFiles(folder, "*.db").Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new BackupInfo(f.FullName, f.LastWriteTime, f.Length, f.Name.StartsWith("TIYA_AUTO_", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public void Restore(string backupPath, UserSession actor)
    {
        var gate = RestoreLocks.GetOrAdd(database.DatabasePath, _ => new object());
        lock (gate) RestoreCore(backupPath, actor);
    }

    private void RestoreCore(string backupPath, UserSession actor)
    {
        if (!actor.IsManager) throw new UnauthorizedAccessException("بازیابی نسخه پشتیبان فقط برای مدیر مجاز است.");
        var fullPath = Path.GetFullPath(backupPath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("فایل پشتیبان پیدا نشد.", fullPath);
        if (string.Equals(fullPath, database.DatabasePath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("فایل انتخاب‌شده پایگاه داده فعال است، نه نسخه پشتیبان.");
        // Validate the source before touching the live database.
        using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            source.Open(); using var check = source.CreateCommand(); check.CommandText = "PRAGMA integrity_check;";
            if (!string.Equals(Convert.ToString(check.ExecuteScalar()), "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("فایل پشتیبان سالم نیست و بازیابی متوقف شد.");
            // An empty SQLite database passes integrity_check but is not a TIYA backup.
            using var schema = source.CreateCommand();
            schema.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('products','variants','sales','sale_lines','app_users','audit_log','store_settings')";
            if (Convert.ToInt32(schema.ExecuteScalar()) != 7)
                throw new InvalidDataException("ساختار نسخه پشتیبان TIYA ناقص است؛ بازیابی متوقف شد.");
            using var foreignKeys = source.CreateCommand();
            foreignKeys.CommandText = "PRAGMA foreign_key_check;";
            using var violations = foreignKeys.ExecuteReader();
            if (violations.Read())
                throw new InvalidDataException("روابط داده نسخه پشتیبان ناسالم است؛ بازیابی متوقف شد.");
        }
        // Always create an emergency snapshot of the current database before restore.
        var emergency = Path.Combine(DefaultBackupDirectory, $"TIYA_BEFORE_RESTORE_{DateTime.Now:yyyyMMdd_HHmmss_fffffff}_{Guid.NewGuid():N}.db");
        CreateBackup(emergency, actor, automatic: true);
        using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullPath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        using var live = database.OpenConnection();
        using (var checkpoint = live.CreateCommand()) { checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);"; checkpoint.ExecuteNonQuery(); }
        backup.Open();
        backup.BackupDatabase(live);
        using (var verify = live.CreateCommand())
        {
            verify.CommandText = "PRAGMA integrity_check;";
            if (!string.Equals(Convert.ToString(verify.ExecuteScalar()), "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("پس از بازیابی، بررسی سلامت پایگاه داده موفق نبود. نسخه اضطراری در پوشه پشتیبان موجود است.");
        }
        WriteAudit(actor.Username, "backup.restore", $"source={fullPath}; emergency={emergency}");
    }

    private void PruneAutomaticBackups()
    {
        var files = Directory.GetFiles(DefaultBackupDirectory, "TIYA_AUTO_*.db").OrderByDescending(File.GetLastWriteTimeUtc).ToList();
        foreach (var old in files.Skip(AutomaticRetention))
        {
            try { File.Delete(old); var manifest = old + ".json"; if (File.Exists(manifest)) File.Delete(manifest); } catch { /* retain if in use */ }
        }
    }

    private void WriteAudit(string actor, string action, string path)
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,$x,'backup',$p,$d)";
        cmd.Parameters.AddWithValue("$a", actor); cmd.Parameters.AddWithValue("$x", action); cmd.Parameters.AddWithValue("$p", path);
        cmd.Parameters.AddWithValue("$d", JsonSerializer.Serialize(new { path, timestampUtc = DateTime.UtcNow })); cmd.ExecuteNonQuery();
    }
}
