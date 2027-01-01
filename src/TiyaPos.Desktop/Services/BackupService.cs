using System.IO;
using System.Globalization;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace TiyaPos.Services;

public sealed record BackupInfo(string Path, DateTime CreatedAt, long SizeBytes, bool IsAutomatic);

/// <summary>SQLite-consistent local backup and restore. Cloud encryption/upload is intentionally not claimed here.</summary>
public sealed class BackupService(PosDatabase database)
{
    public string DefaultBackupDirectory => Path.Combine(Path.GetDirectoryName(database.DatabasePath)!, "Backups");

    public static string CreateManualBackupFileName(DateTime? localTime = null)
    {
        var now = localTime ?? DateTime.Now;
        return $"TIYA_MANUAL_{PersianDateStamp(now)}_{now:HHmmss}.db";
    }
    private const int AutomaticRetention = 30;

    private static readonly object BackupOperationLock = new();

    public string CreateBackup(string destinationPath, UserSession actor, bool automatic = false)
    {
        // Serialize checkpoint, snapshot, publication, and audit across service instances.
        // SQLite checkpoint BUSY is a safety signal, not a transient error to ignore.
        lock (BackupOperationLock)
            return CreateBackupCore(destinationPath, actor, automatic, systemActor: false);
    }

    internal string CreateMigrationBackup(string destinationPath)
    {
        lock (BackupOperationLock)
            return CreateBackupCore(destinationPath, new UserSession(0, "system", "System", "manager"), automatic: false, systemActor: true);
    }

    private string CreateBackupCore(string destinationPath, UserSession actor, bool automatic, bool systemActor)
    {
        if (systemActor)
        {
            if (actor is null || actor.UserId != 0 ||
                actor.Username != "system" || actor.Role != "manager")
                throw new UnauthorizedAccessException("هویت سرویس داخلی پشتیبان‌گیری معتبر نیست.");
        }
        else
        {
            var managerName = RequireManager(actor);
            actor = actor with { Username = managerName };
        }
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("مسیر فایل پشتیبان مشخص نشده است.");
        var fullPath = Path.GetFullPath(destinationPath);
        if (string.Equals(fullPath, database.DatabasePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("مسیر پشتیبان نمی‌تواند با فایل اصلی پایگاه داده یکسان باشد.");
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var manifestPath = fullPath + ".json";
        // Never overwrite an existing published artifact: preserve every prior backup.
        if (Directory.Exists(fullPath)) throw new IOException("مسیر مقصد پشتیبان یک پوشه است.");
        if (Directory.Exists(manifestPath)) throw new IOException("مسیر فایل مشخصات پشتیبان یک پوشه است.");
        if (File.Exists(fullPath) || File.Exists(manifestPath))
            throw new IOException("این مسیر از قبل وجود دارد؛ برای حفظ نسخه پشتیبان قبلی، مسیر یا نام فایل دیگری انتخاب کنید.");

        // Unique sibling staging files prevent concurrent operations from sharing a .tmp file.
        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var manifestTemp = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = database.OpenConnection())
            {
                using (var checkpoint = source.CreateCommand()) { EnsureWalCheckpointCompleted(checkpoint, "FULL"); }
                using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true, Pooling = false }.ToString());
                destination.Open();
                source.BackupDatabase(destination);
                ValidateDatabase(destination);
            }

            var manifest = new { product = "TIYA POS", formatVersion = 1, createdAtUtc = DateTime.UtcNow, automatic, databaseFile = Path.GetFileName(fullPath) };
            File.WriteAllText(manifestTemp, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

            // Publish the manifest first and the validated database last. The .db file is the commit marker:
            // consumers enumerate .db files, so an interrupted publish can leave only an ignored orphan manifest,
            // never a discoverable database snapshot without its matching manifest.
            File.Move(manifestTemp, manifestPath);
            File.Move(temp, fullPath);
            WriteAudit(actor.Username, automatic ? "backup.automatic" : systemActor ? "backup.migration" : "backup.manual", fullPath);
            return fullPath;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (File.Exists(manifestTemp)) File.Delete(manifestTemp);
        }
    }

    public string CreateAutomaticDailyBackup() => CreateAutomaticScheduledBackup("daily");

    public string CreateAutomaticScheduledBackup(string frequency, string? directory = null)
    {
        frequency = (frequency ?? string.Empty).Trim().ToLowerInvariant();
        if (frequency is not ("daily" or "weekly" or "monthly")) throw new ArgumentException("بازه پشتیبان‌گیری نامعتبر است.", nameof(frequency));
        var folder = string.IsNullOrWhiteSpace(directory) ? DefaultBackupDirectory : Path.GetFullPath(directory.Trim());
        Directory.CreateDirectory(folder);
        var now = DateTime.Now;
        var calendar = new PersianCalendar();
        var periodKey = frequency switch
        {
            "daily" => PersianDateStamp(now),
            "weekly" => PersianDateStamp(now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7))),
            _ => $"{calendar.GetYear(now):0000}{calendar.GetMonth(now):00}"
        };
        var prefix = frequency == "daily" ? $"TIYA_AUTO_{periodKey}" : $"TIYA_AUTO_{frequency.ToUpperInvariant()}_{periodKey}";
        foreach (var candidate in Directory.GetFiles(folder, prefix + "_*.db").OrderByDescending(File.GetLastWriteTimeUtc))
            if (IsValidBackup(candidate)) return candidate;
        var path = Path.Combine(folder, $"{prefix}_{now:HHmmss}_{Guid.NewGuid():N}.db");
        lock (BackupOperationLock)
            CreateBackupCore(path, new UserSession(0, "system", "System", "manager"), automatic: true, systemActor: true);
        PruneAutomaticBackups(folder);
        return path;
    }

    public string CreateOnDemandBackup(UserSession actor, string? directory = null)
    {
        var folder = string.IsNullOrWhiteSpace(directory) ? DefaultBackupDirectory : Path.GetFullPath(directory.Trim());
        var fileName = CreateManualBackupFileName();
        var uniqueName = Path.GetFileNameWithoutExtension(fileName) + "_" + Guid.NewGuid().ToString("N") + Path.GetExtension(fileName);
        return CreateBackup(Path.Combine(folder, uniqueName), actor, automatic: false);
    }

    public IReadOnlyList<BackupInfo> ListBackups(UserSession actor, string? directory = null)
    {
        _ = RequireManager(actor);
        var folder = directory ?? DefaultBackupDirectory;
        if (!Directory.Exists(folder)) return [];
        return Directory.GetFiles(folder, "*.db").Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new BackupInfo(f.FullName, f.LastWriteTime, f.Length, IsAutomaticBackup(f.FullName))).ToList();
    }

    public void Restore(string backupPath, UserSession actor)
    {
        var managerName = RequireManager(actor);
        actor = actor with { Username = managerName };
        var fullPath = Path.GetFullPath(backupPath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("فایل پشتیبان پیدا نشد.", fullPath);
        if (string.Equals(fullPath, database.DatabasePath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("فایل انتخاب‌شده پایگاه داده فعال است، نه نسخه پشتیبان.");
        // Validate the source before touching the live database.
        using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            source.Open();
            ValidateDatabase(source);
        }
        // Always create an emergency snapshot of the current database before restore.
        var restoreTime = DateTime.Now;
        var emergency = Path.Combine(DefaultBackupDirectory, $"TIYA_BEFORE_RESTORE_{PersianDateStamp(restoreTime)}_{restoreTime:HHmmss}_{Guid.NewGuid():N}.db");
        lock (BackupOperationLock)
            CreateBackupCore(emergency, actor, automatic: true, systemActor: false);
        using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        backup.Open();
        using var live = database.OpenConnection();
        using (var checkpoint = live.CreateCommand()) { EnsureWalCheckpointCompleted(checkpoint, "TRUNCATE"); }
        try
        {
            backup.BackupDatabase(live);
            // Validate the database after it has been copied into the live connection,
            // not only the source file. This also checks the required TIYA schema and FKs.
            ValidateDatabase(live);
            WriteAudit(actor.Username, "backup.restore", $"source={fullPath}; emergency={emergency}");
        }
        catch (Exception restoreFailure)
        {
            // Restore is all-or-recover: if replacement, validation, or audit fails,
            // put the pre-restore emergency snapshot back before reporting failure.
            try
            {
                using var emergencySource = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = emergency,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString());
                emergencySource.Open();
                emergencySource.BackupDatabase(live);
                ValidateDatabase(live);
            }
            catch (Exception rollbackFailure)
            {
                throw new AggregateException(
                    "بازیابی ناموفق بود و بازگردانی نسخه اضطراری نیز کامل نشد. فایل نسخه اضطراری را حفظ کنید.",
                    restoreFailure, rollbackFailure);
            }
            throw;
        }
    }

    private static void EnsureWalCheckpointCompleted(SqliteCommand command, string mode)
    {
        if (mode is not ("FULL" or "TRUNCATE"))
            throw new ArgumentOutOfRangeException(nameof(mode), "Unsupported WAL checkpoint mode.");

        command.CommandText = $"PRAGMA wal_checkpoint({mode});";
        using var result = command.ExecuteReader();
        if (!result.Read())
            throw new IOException($"SQLite WAL {mode} checkpoint returned no status row.");

        var busy = result.GetInt32(0);
        var logFrames = result.GetInt32(1);
        var checkpointedFrames = result.GetInt32(2);
        if (busy != 0)
            throw new IOException($"SQLite WAL {mode} checkpoint is busy (busy={busy}, log={logFrames}, checkpointed={checkpointedFrames}); database operation was stopped safely.");
    }

    private static string PersianDateStamp(DateTime localTime)
    {
        var calendar = new PersianCalendar();
        return $"{calendar.GetYear(localTime):0000}{calendar.GetMonth(localTime):00}{calendar.GetDayOfMonth(localTime):00}";
    }

    private static readonly string[] RequiredTables =
    [
        "products", "variants", "sales", "sale_payments",
        "app_users", "audit_log", "store_settings", "recovery_cache"
    ];

    private static void ValidateDatabase(SqliteConnection connection)
    {
        using (var integrity = connection.CreateCommand())
        {
            integrity.CommandText = "PRAGMA integrity_check;";
            var result = Convert.ToString(integrity.ExecuteScalar());
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("بررسی سلامت فایل پایگاه داده موفق نبود: " + result);
        }

        using (var foreignKeys = connection.CreateCommand())
        {
            foreignKeys.CommandText = "PRAGMA foreign_key_check;";
            using var violations = foreignKeys.ExecuteReader();
            if (violations.Read())
                throw new InvalidDataException("فایل پایگاه داده دارای ارجاع کلید خارجی نامعتبر است: " + violations.GetString(0));
        }

        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';";
            using var reader = list.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }

        var missing = RequiredTables.Where(table => !tables.Contains(table)).ToArray();
        if (missing.Length > 0)
            throw new InvalidDataException("فایل انتخاب‌شده ساختار پایگاه داده TIYA POS را ندارد یا ناقص است: " + string.Join(", ", missing));
    }

    private static bool IsValidBackup(string path)
    {
        try
        {
            if (!IsValidManifest(path) || !IsAutomaticBackup(path)) return false;
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            connection.Open();
            ValidateDatabase(connection);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidManifest(string databasePath)
    {
        var manifestPath = databasePath + ".json";
        if (!File.Exists(manifestPath)) return false;

        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = manifest.RootElement;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("product", out var product)
            && product.ValueKind == JsonValueKind.String
            && product.GetString() == "TIYA POS"
            && root.TryGetProperty("formatVersion", out var version)
            && version.ValueKind == JsonValueKind.Number
            && version.TryGetInt32(out var formatVersion)
            && formatVersion == 1
            && root.TryGetProperty("databaseFile", out var fileName)
            && fileName.ValueKind == JsonValueKind.String
            && string.Equals(fileName.GetString(), Path.GetFileName(databasePath), StringComparison.Ordinal)
            && root.TryGetProperty("createdAtUtc", out var createdAt)
            && createdAt.ValueKind == JsonValueKind.String
            && DateTime.TryParse(createdAt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)
            && root.TryGetProperty("automatic", out var automatic)
            && (automatic.ValueKind == JsonValueKind.True || automatic.ValueKind == JsonValueKind.False);
    }

    private static bool IsAutomaticBackup(string backupPath)
    {
        var manifestPath = backupPath + ".json";
        if (File.Exists(manifestPath))
        {
            try
            {
                using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (manifest.RootElement.ValueKind == JsonValueKind.Object &&
                    manifest.RootElement.TryGetProperty("automatic", out var automatic) &&
                    automatic.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    return automatic.GetBoolean();
            }
            catch (JsonException) { /* fall back for legacy or damaged sidecars */ }
            catch (IOException) { /* fall back to the legacy filename convention */ }
        }

        return Path.GetFileName(backupPath).StartsWith("TIYA_AUTO_", StringComparison.OrdinalIgnoreCase);
    }

    private void PruneAutomaticBackups(string directory)
    {
        var files = Directory.GetFiles(directory, "TIYA_AUTO_*.db")
            .Where(IsAutomaticBackup)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
        foreach (var old in files.Skip(AutomaticRetention))
        {
            try { File.Delete(old); var manifest = old + ".json"; if (File.Exists(manifest)) File.Delete(manifest); } catch { /* retain if in use */ }
        }
    }

    private string RequireManager(UserSession actor)
    {
        if (actor is null || actor.UserId <= 0 || !actor.IsManager ||
            string.IsNullOrWhiteSpace(actor.Username))
            throw new UnauthorizedAccessException("تهیه یا بازیابی نسخه پشتیبان فقط برای مدیر فعال مجاز است.");

        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT username FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role='manager' AND is_active=1";
        cmd.Parameters.AddWithValue("$id", actor.UserId);
        cmd.Parameters.AddWithValue("$username", actor.Username);
        return cmd.ExecuteScalar() as string
            ?? throw new UnauthorizedAccessException("نشست مدیر معتبر یا فعال نیست.");
    }

    private void WriteAudit(string actor, string action, string path)
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,$x,'backup',$p,$d)";
        cmd.Parameters.AddWithValue("$a", actor); cmd.Parameters.AddWithValue("$x", action); cmd.Parameters.AddWithValue("$p", path);
        cmd.Parameters.AddWithValue("$d", JsonSerializer.Serialize(new { path, timestampUtc = DateTime.UtcNow })); cmd.ExecuteNonQuery();
    }
}
