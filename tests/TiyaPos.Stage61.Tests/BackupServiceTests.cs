using System.Text.Json;
using System.Globalization;
using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class BackupServiceTests
{
    [Fact]
    public void Wal_checkpoint_full_and_truncate_report_busy_until_reader_snapshot_is_released()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tiya-wal-checkpoint-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "wal.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 0
        }.ToString();

        try
        {
            using (var setup = new SqliteConnection(connectionString))
            {
                setup.Open();
                using var command = setup.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE sample(id INTEGER PRIMARY KEY, value TEXT); INSERT INTO sample(value) VALUES('initial');";
                command.ExecuteNonQuery();
            }

            using var reader = new SqliteConnection(connectionString);
            using var writer = new SqliteConnection(connectionString);
            using var checkpoint = new SqliteConnection(connectionString);
            reader.Open();
            writer.Open();
            checkpoint.Open();

            using var readTransaction = reader.BeginTransaction(deferred: true);
            using (var read = reader.CreateCommand())
            {
                read.Transaction = readTransaction;
                read.CommandText = "SELECT COUNT(*) FROM sample";
                Assert.Equal(1L, Convert.ToInt64(read.ExecuteScalar()));
            }

            using (var write = writer.CreateCommand())
            {
                write.CommandText = "INSERT INTO sample(value) VALUES('written-after-reader-snapshot')";
                write.ExecuteNonQuery();
            }

            Assert.Equal(1, ReadCheckpointBusy(checkpoint, "FULL"));
            Assert.Equal(1, ReadCheckpointBusy(checkpoint, "TRUNCATE"));

            readTransaction.Rollback();

            Assert.Equal(0, ReadCheckpointBusy(checkpoint, "TRUNCATE"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Create_backup_stops_without_publishing_when_full_wal_checkpoint_is_busy()
    {
        WithDatabase((database, root) =>
        {
            ExecuteRaw(database.DatabasePath, "PRAGMA journal_mode=WAL;");
            var backupPath = Path.Combine(root, "blocked", "must-not-publish.db");
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = database.DatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 0
            }.ToString();

            using var reader = new SqliteConnection(connectionString);
            using var writer = new SqliteConnection(connectionString);
            reader.Open();
            writer.Open();
            using var readTransaction = reader.BeginTransaction(deferred: true);
            using (var read = reader.CreateCommand())
            {
                read.Transaction = readTransaction;
                read.CommandText = "SELECT COUNT(*) FROM products";
                _ = read.ExecuteScalar();
            }

            using (var write = writer.CreateCommand())
            {
                write.CommandText = "UPDATE products SET name='WAL-WRITER-STATE' WHERE id=(SELECT MIN(id) FROM products)";
                write.ExecuteNonQuery();
            }

            var service = new BackupService(database);
            var error = Assert.Throws<IOException>(() => service.CreateBackup(backupPath, Manager()));

            Assert.Contains("checkpoint is busy", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(backupPath));
            Assert.False(File.Exists(backupPath + ".json"));
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
            Assert.Equal("WAL-WRITER-STATE", ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
        });
    }

    private static int ReadCheckpointBusy(SqliteConnection connection, string mode)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA wal_checkpoint({mode});";
        using var result = command.ExecuteReader();
        Assert.True(result.Read());
        return result.GetInt32(0);
    }

    [Fact]
    public void Create_backup_writes_integrity_checked_database_and_manifest()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "external", "stage61.db");
            var service = new BackupService(database);

            var created = service.CreateBackup(backupPath, Manager());

            Assert.Equal(backupPath, created);
            Assert.True(File.Exists(backupPath));
            Assert.True(new FileInfo(backupPath).Length > 0);
            Assert.True(File.Exists(backupPath + ".json"));
            Assert.Equal("ok", Integrity(backupPath));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.manual'"));
        });
    }

    [Fact]
    public void Create_backup_rejects_seller_without_creating_files_or_audit()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "denied", "stage61.db");
            var service = new BackupService(database);

            Assert.Throws<UnauthorizedAccessException>(() =>
                service.CreateBackup(backupPath, Seller()));

            Assert.False(File.Exists(backupPath));
            Assert.False(File.Exists(backupPath + ".json"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Create_backup_rejects_seller_even_when_automatic_flag_is_requested()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "denied-automatic", "stage61.db");
            var service = new BackupService(database);

            Assert.Throws<UnauthorizedAccessException>(() =>
                service.CreateBackup(backupPath, Seller(), automatic: true));

            Assert.False(File.Exists(backupPath));
            Assert.False(File.Exists(backupPath + ".json"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Create_backup_rejects_forged_manager_identity()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "denied-forged", "stage61.db");
            var forged = Manager() with { Username = "not-the-manager" };

            Assert.Throws<UnauthorizedAccessException>(() =>
                new BackupService(database).CreateBackup(backupPath, forged));

            Assert.False(File.Exists(backupPath));
            Assert.False(File.Exists(backupPath + ".json"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void List_backups_rejects_seller_and_forged_manager_identity()
    {
        WithDatabase((database, root) =>
        {
            var folder = Path.Combine(root, "manager-only-list");
            var service = new BackupService(database);
            service.CreateBackup(Path.Combine(folder, "manager-only.db"), Manager());

            Assert.Single(service.ListBackups(Manager(), folder));
            Assert.Throws<UnauthorizedAccessException>(() => service.ListBackups(Seller(), folder));
            Assert.Throws<UnauthorizedAccessException>(() =>
                service.ListBackups(Manager() with { Username = "not-the-manager" }, folder));
        });
    }

    [Fact]
    public void Restore_rejects_forged_manager_identity_without_modifying_live_database()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "external", "known-good.db");
            var service = new BackupService(database);
            service.CreateBackup(backupPath, Manager());
            Execute(database, "UPDATE products SET name='FORGED-MUST-NOT-RESTORE' WHERE id=(SELECT MIN(id) FROM products)");
            var forged = Manager() with { Username = "not-the-manager" };

            Assert.Throws<UnauthorizedAccessException>(() => service.Restore(backupPath, forged));

            Assert.Equal("FORGED-MUST-NOT-RESTORE", ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Empty(Directory.Exists(service.DefaultBackupDirectory)
                ? Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db")
                : []);
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
        });
    }

    [Fact]
    public void Restore_replaces_live_database_and_creates_emergency_backup_first()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "external", "known-good.db");
            var service = new BackupService(database);
            service.CreateBackup(backupPath, Manager());

            Execute(database, "UPDATE products SET name='CHANGED-AFTER-BACKUP' WHERE id=(SELECT MIN(id) FROM products)");
            Assert.Equal("CHANGED-AFTER-BACKUP", ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));

            service.Restore(backupPath, Manager());

            Assert.NotEqual("CHANGED-AFTER-BACKUP", ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Equal("ok", Integrity(database.DatabasePath));
            Assert.Single(Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
        });
    }

    [Fact]
    public void Restore_rolls_back_to_emergency_snapshot_when_restore_audit_fails()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "external", "restore-audit-failure.db");
            var service = new BackupService(database);
            service.CreateBackup(backupPath, Manager());
            Execute(database, "UPDATE products SET name='LIVE-STATE-TO-PRESERVE' WHERE id=(SELECT MIN(id) FROM products)");
            var liveName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");
            ExecuteRaw(backupPath, """
                CREATE TRIGGER reject_restore_audit
                BEFORE INSERT ON audit_log
                WHEN NEW.action='backup.restore'
                BEGIN SELECT RAISE(ABORT, 'simulated restore audit failure'); END;
                """);

            Assert.Throws<SqliteException>(() => service.Restore(backupPath, Manager()));

            Assert.Equal(liveName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
            var emergency = Assert.Single(Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db"));
            Assert.Equal(liveName, ScalarText(new PosDatabase(emergency), "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Equal("ok", Integrity(database.DatabasePath));
        });
    }

    [Fact]
    public void Create_on_demand_backup_rejects_seller_without_publishing_files_or_audit()
    {
        WithDatabase((database, root) =>
        {
            var folder = Path.Combine(root, "on-demand");
            var service = new BackupService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.CreateOnDemandBackup(Seller(), folder));

            Assert.False(Directory.Exists(folder));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Restore_rejects_corrupt_backup_before_touching_live_database()
    {
        WithDatabase((database, root) =>
        {
            var corruptPath = Path.Combine(root, "external", "corrupt.db");
            Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
            File.WriteAllText(corruptPath, "not a SQLite database");
            var service = new BackupService(database);
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");

            Assert.ThrowsAny<Exception>(() => service.Restore(corruptPath, Manager()));

            Assert.Equal(originalName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
            Assert.Empty(Directory.Exists(service.DefaultBackupDirectory)
                ? Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db")
                : []);
        });
    }

    [Fact]
    public void Restore_rejects_seller_without_modifying_live_database_or_creating_emergency_backup()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "external", "known-good.db");
            var service = new BackupService(database);
            service.CreateBackup(backupPath, Manager());
            Execute(database, "UPDATE products SET name='SELLER-MUST-NOT-RESTORE' WHERE id=(SELECT MIN(id) FROM products)");

            Assert.Throws<UnauthorizedAccessException>(() => service.Restore(backupPath, Seller()));

            Assert.Equal("SELLER-MUST-NOT-RESTORE", ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Empty(Directory.Exists(service.DefaultBackupDirectory)
                ? Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db")
                : []);
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
        });
    }

    [Fact]
    public void Create_backup_rejects_live_database_as_destination_without_overwriting_it()
    {
        WithDatabase((database, root) =>
        {
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");
            var service = new BackupService(database);

            Assert.Throws<InvalidOperationException>(() => service.CreateBackup(database.DatabasePath, Manager()));

            Assert.Equal(originalName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Create_backup_manifest_records_product_format_and_database_filename()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "manifest", "snapshot.db");
            new BackupService(database).CreateBackup(backupPath, Manager());

            using var manifest = JsonDocument.Parse(File.ReadAllText(backupPath + ".json"));
            var json = manifest.RootElement;

            Assert.Equal("TIYA POS", json.GetProperty("product").GetString());
            Assert.Equal(1, json.GetProperty("formatVersion").GetInt32());
            Assert.Equal("snapshot.db", json.GetProperty("databaseFile").GetString());
            Assert.False(json.GetProperty("automatic").GetBoolean());
            Assert.True(json.GetProperty("createdAtUtc").GetDateTime() > DateTime.UnixEpoch);
        });
    }

    [Fact]
    public void List_backups_returns_database_files_newest_first_and_marks_automatic_files()
    {
        WithDatabase((database, root) =>
        {
            var folder = Path.Combine(root, "listed");
            Directory.CreateDirectory(folder);
            var older = Path.Combine(folder, "manual-old.db");
            var newer = Path.Combine(folder, "TIYA_AUTO_new.db");
            File.WriteAllText(older, "old");
            File.WriteAllText(newer, "new");
            File.WriteAllText(Path.Combine(folder, "partial.db.tmp"), "partial");
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-10));
            File.SetLastWriteTimeUtc(newer, DateTime.UtcNow);

            var backups = new BackupService(database).ListBackups(Manager(), folder);

            Assert.Equal(new[] { newer, older }, backups.Select(x => x.Path));
            Assert.True(backups[0].IsAutomatic);
            Assert.False(backups[1].IsAutomatic);
        });
    }

    [Fact]
    public void Create_automatic_daily_backup_filename_uses_jalali_date()
    {
        WithDatabase((database, root) =>
        {
            var path = new BackupService(database).CreateAutomaticDailyBackup();
            var parts = Path.GetFileNameWithoutExtension(path).Split('_');
            Assert.Equal("TIYA", parts[0]);
            Assert.Equal("AUTO", parts[1]);
            Assert.Equal(JalaliDate(File.GetLastWriteTime(path)), parts[2]);
        });
    }

    [Fact]
    public void Create_automatic_daily_backup_filename_uses_local_clock_time()
    {
        WithDatabase((database, root) =>
        {
            var path = new BackupService(database).CreateAutomaticDailyBackup();
            var parts = Path.GetFileNameWithoutExtension(path).Split('_');
            Assert.True(DateTime.TryParseExact(parts[3], "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed));
            var fileTime = File.GetLastWriteTime(path);
            var namedTime = fileTime.Date.Add(parsed.TimeOfDay);
            Assert.True(Math.Abs((fileTime - namedTime).TotalSeconds) <= 10);
        });
    }

    [Fact]
    public void Restore_emergency_backup_filename_uses_jalali_date()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            var source = Path.Combine(root, "source", "known-good.db");
            service.CreateBackup(source, Manager());
            service.Restore(source, Manager());

            var path = Assert.Single(Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db"));
            var parts = Path.GetFileNameWithoutExtension(path).Split('_');
            Assert.Equal(JalaliDate(File.GetLastWriteTime(path)), parts[3]);
        });
    }

    [Fact]
    public void Restore_emergency_backup_filename_uses_local_clock_time()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            var source = Path.Combine(root, "source", "known-good.db");
            service.CreateBackup(source, Manager());
            service.Restore(source, Manager());

            var path = Assert.Single(Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db"));
            var parts = Path.GetFileNameWithoutExtension(path).Split('_');
            Assert.True(DateTime.TryParseExact(parts[4], "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed));
            var fileTime = File.GetLastWriteTime(path);
            var namedTime = fileTime.Date.Add(parsed.TimeOfDay);
            Assert.True(Math.Abs((fileTime - namedTime).TotalSeconds) <= 10);
        });
    }

    [Fact]
    public void Create_manual_backup_filename_uses_jalali_date()
    {
        var localTime = new DateTime(2026, 12, 29, 14, 5, 6);
        var fileName = BackupService.CreateManualBackupFileName(localTime);
        Assert.Equal($"TIYA_MANUAL_{JalaliDate(localTime)}_140506.db", fileName);
    }

    [Fact]
    public void Create_manual_backup_filename_uses_local_clock_time()
    {
        var localTime = new DateTime(2026, 3, 20, 9, 8, 7);
        var fileName = BackupService.CreateManualBackupFileName(localTime);
        Assert.EndsWith("_090807.db", fileName);
    }

    [Fact]
    public void Create_backup_preserves_manager_selected_filename_and_destination()
    {
        WithDatabase((database, root) =>
        {
            var selectedPath = Path.Combine(root, "USB_DRIVE", "Manager_Selected_Backup.db");
            var created = new BackupService(database).CreateBackup(selectedPath, Manager());

            Assert.Equal(selectedPath, created);
            Assert.True(File.Exists(selectedPath));
            Assert.True(File.Exists(selectedPath + ".json"));
        });
    }

    [Fact]
    public void Create_automatic_daily_backup_is_idempotent_for_same_day()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);

            var first = service.CreateAutomaticDailyBackup();
            var second = service.CreateAutomaticDailyBackup();

            Assert.Equal(first, second);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(first + ".json"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.automatic'"));
        });
    }

    [Fact]
    public void Create_automatic_daily_backup_does_not_reuse_manual_snapshot_with_automatic_prefix()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            var folder = Path.Combine(root, "manual-prefix-reuse");
            var manual = Path.Combine(folder, $"TIYA_AUTO_{JalaliDate(DateTime.Now)}_100000_manual.db");
            service.CreateBackup(manual, Manager(), automatic: false);

            var scheduled = service.CreateAutomaticScheduledBackup("daily", folder);
            var repeated = service.CreateAutomaticScheduledBackup("daily", folder);

            Assert.NotEqual(manual, scheduled);
            Assert.Equal(scheduled, repeated);
            Assert.True(File.Exists(manual));
            Assert.False(Assert.Single(service.ListBackups(Manager(), folder), item => item.Path == manual).IsAutomatic);
            Assert.True(Assert.Single(service.ListBackups(Manager(), folder), item => item.Path == scheduled).IsAutomatic);
        });
    }

    [Fact]
    public void Create_automatic_weekly_backup_is_idempotent_and_uses_jalali_week_key()
    {
        WithDatabase((database, root) => {
            var folder = Path.Combine(root, "weekly"); var service = new BackupService(database);
            var first = service.CreateAutomaticScheduledBackup("weekly", folder);
            var second = service.CreateAutomaticScheduledBackup("weekly", folder);
            var parts = Path.GetFileNameWithoutExtension(first).Split('_');
            Assert.Equal(first, second); Assert.Equal("WEEKLY", parts[2]);
            Assert.Equal(JalaliDate(DateTime.Now.Date.AddDays(-(((int)DateTime.Now.DayOfWeek + 6) % 7))), parts[3]);
            Assert.True(File.Exists(first + ".json"));
        });
    }

    [Fact]
    public void Create_automatic_monthly_backup_is_idempotent_and_uses_jalali_month_key()
    {
        WithDatabase((database, root) => {
            var folder = Path.Combine(root, "monthly"); var service = new BackupService(database);
            var first = service.CreateAutomaticScheduledBackup("monthly", folder);
            var second = service.CreateAutomaticScheduledBackup("monthly", folder);
            var calendar = new PersianCalendar(); var parts = Path.GetFileNameWithoutExtension(first).Split('_');
            Assert.Equal(first, second); Assert.Equal("MONTHLY", parts[2]);
            Assert.Equal($"{calendar.GetYear(DateTime.Now):0000}{calendar.GetMonth(DateTime.Now):00}", parts[3]);
        });
    }

    [Fact]
    public void Create_automatic_daily_backup_uses_configured_directory()
    {
        WithDatabase((database, root) => {
            var folder = Path.Combine(root, "external-drive");
            var path = new BackupService(database).CreateAutomaticScheduledBackup("daily", folder);
            Assert.StartsWith(Path.GetFullPath(folder), path, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(path)); Assert.True(File.Exists(path + ".json"));
        });
    }

    [Fact]
    public void Create_automatic_scheduled_backup_rejects_unknown_frequency()
    {
        WithDatabase((database, root) => {
            var folder = Path.Combine(root, "invalid-frequency");
            Assert.Throws<ArgumentException>(() => new BackupService(database).CreateAutomaticScheduledBackup("hourly", folder));
            Assert.False(Directory.Exists(folder));
        });
    }

    [Fact]
    public void Create_on_demand_backup_always_creates_a_fresh_snapshot()
    {
        WithDatabase((database, root) => {
            var folder = Path.Combine(root, "on-demand"); var service = new BackupService(database);
            var first = service.CreateOnDemandBackup(Manager(), folder); var second = service.CreateOnDemandBackup(Manager(), folder);
            Assert.NotEqual(first, second); Assert.True(File.Exists(first)); Assert.True(File.Exists(second));
            Assert.True(File.Exists(first + ".json")); Assert.True(File.Exists(second + ".json"));
        });
    }

    [Fact]
    public void Restore_missing_file_fails_without_creating_emergency_backup_or_audit()
    {
        WithDatabase((database, root) =>
        {
            var missingPath = Path.Combine(root, "missing", "not-found.db");
            var service = new BackupService(database);
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");

            Assert.Throws<FileNotFoundException>(() => service.Restore(missingPath, Manager()));

            Assert.Equal(originalName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.False(Directory.Exists(service.DefaultBackupDirectory));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
        });
    }


    [Fact]
    public void Create_automatic_daily_backup_skips_corrupt_existing_snapshot()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            Directory.CreateDirectory(service.DefaultBackupDirectory);
            var today = JalaliDate(DateTime.Now);
            var corrupt = Path.Combine(service.DefaultBackupDirectory, $"TIYA_AUTO_{today}_120000.db");
            File.WriteAllText(corrupt, "not a sqlite database");

            var created = service.CreateAutomaticDailyBackup();

            Assert.NotEqual(corrupt, created);
            Assert.Equal("ok", Integrity(created));
            Assert.True(File.Exists(corrupt));
        });
    }

    [Fact]
    public void Create_automatic_daily_backup_skips_sqlite_file_without_tiya_schema()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            Directory.CreateDirectory(service.DefaultBackupDirectory);
            var today = JalaliDate(DateTime.Now);
            var unrelated = Path.Combine(service.DefaultBackupDirectory, $"TIYA_AUTO_{today}_120000.db");
            CreateSqliteFile(unrelated, "CREATE TABLE unrelated(id INTEGER PRIMARY KEY);");

            var created = service.CreateAutomaticDailyBackup();

            Assert.NotEqual(unrelated, created);
            Assert.Equal("ok", Integrity(created));
            Assert.True(File.Exists(unrelated));
        });
    }

    [Fact]
    public void Create_automatic_daily_backup_skips_snapshot_with_foreign_key_violations()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            Directory.CreateDirectory(service.DefaultBackupDirectory);
            var today = JalaliDate(DateTime.Now);
            var invalid = Path.Combine(service.DefaultBackupDirectory, $"TIYA_AUTO_{today}_120000.db");
            service.CreateBackup(invalid, Manager(), automatic: true);
            ExecuteRaw(invalid, "INSERT INTO variants(product_id,barcode,sale_price_toman,stock_quantity) VALUES(999999,'ORPHAN-DAILY',100,1);");

            var created = service.CreateAutomaticDailyBackup();

            Assert.NotEqual(invalid, created);
            Assert.Equal("ok", Integrity(created));
            Assert.True(File.Exists(invalid));
        });
    }

    [Fact]
    public void Create_automatic_daily_backup_chooses_newest_valid_snapshot_not_newest_invalid_file()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            Directory.CreateDirectory(service.DefaultBackupDirectory);
            var today = JalaliDate(DateTime.Now);
            var valid = Path.Combine(service.DefaultBackupDirectory, $"TIYA_AUTO_{today}_100000_valid.db");
            var invalid = Path.Combine(service.DefaultBackupDirectory, $"TIYA_AUTO_{today}_120000_invalid.db");
            service.CreateBackup(valid, Manager(), automatic: true);
            File.WriteAllText(invalid, "broken");
            File.SetLastWriteTimeUtc(valid, DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(invalid, DateTime.UtcNow);

            var selected = service.CreateAutomaticDailyBackup();

            Assert.Equal(valid, selected);
            Assert.Equal("ok", Integrity(selected));
        });
    }

    [Fact]
    public void Restore_creates_distinct_emergency_snapshots_for_repeated_restores()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            var source = Path.Combine(root, "source", "known-good.db");
            service.CreateBackup(source, Manager());
            Execute(database, "UPDATE products SET name='BEFORE-FIRST-RESTORE' WHERE id=(SELECT MIN(id) FROM products)");

            service.Restore(source, Manager());
            service.Restore(source, Manager());

            var emergency = Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db");
            Assert.Equal(2, emergency.Length);
            Assert.Equal(2, emergency.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(emergency, path => Assert.Equal("ok", Integrity(path)));
            Assert.Contains(emergency, path =>
                ScalarText(new PosDatabase(path), "SELECT name FROM products ORDER BY id LIMIT 1") == "BEFORE-FIRST-RESTORE");
        });
    }

    [Fact]
    public void Automatic_backup_retention_keeps_latest_30_and_preserves_manual_backups()
    {
        WithDatabase((database, root) =>
        {
            var folder = Path.Combine(root, "Backups");
            Directory.CreateDirectory(folder);
            for (var i = 1; i <= 35; i++)
            {
                var date = DateTime.Now.Date.AddDays(-i).ToString("yyyyMMdd");
                var path = Path.Combine(folder, $"TIYA_AUTO_{date}_120000.db");
                File.WriteAllText(path, $"automatic-{i}");
                File.WriteAllText(path + ".json", "{}");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-i));
            }

            var service = new BackupService(database);
            var manualPath = Path.Combine(folder, $"TIYA_AUTO_{JalaliDate(DateTime.Now)}_000000_manual.db");
            service.CreateBackup(manualPath, Manager(), automatic: false);
            File.SetLastWriteTimeUtc(manualPath, DateTime.UtcNow.AddDays(1));

            service.CreateAutomaticDailyBackup();

            var automatic = service.ListBackups(Manager(), folder).Where(item => item.IsAutomatic).ToArray();
            Assert.Equal(30, automatic.Length);
            Assert.All(automatic, item => Assert.True(File.Exists(item.Path)));
            Assert.True(File.Exists(manualPath));
            Assert.False(Assert.Single(service.ListBackups(Manager(), folder), item => item.Path == manualPath).IsAutomatic);
            Assert.Equal(31, Directory.GetFiles(folder, "TIYA_AUTO_*.db").Length);
        });
    }

    [Fact]
    public void Automatic_backup_retention_preserves_multiple_manual_snapshots_with_automatic_prefix()
    {
        WithDatabase((database, root) =>
        {
            var folder = Path.Combine(root, "Backups-with-manual-prefixes");
            Directory.CreateDirectory(folder);
            for (var i = 1; i <= 32; i++)
            {
                var date = DateTime.Now.Date.AddDays(-i).ToString("yyyyMMdd");
                var path = Path.Combine(folder, $"TIYA_AUTO_{date}_120000.db");
                File.WriteAllText(path, $"automatic-{i}");
                File.WriteAllText(path + ".json", "{}");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-i));
            }

            var service = new BackupService(database);
            var manualPaths = new[]
            {
                Path.Combine(folder, "TIYA_AUTO_manual-one.db"),
                Path.Combine(folder, "TIYA_AUTO_manual-two.db")
            };
            foreach (var path in manualPaths)
                service.CreateBackup(path, Manager(), automatic: false);

            service.CreateAutomaticScheduledBackup("daily", folder);

            var listed = service.ListBackups(Manager(), folder);
            Assert.Equal(30, listed.Count(item => item.IsAutomatic));
            Assert.All(manualPaths, path =>
            {
                Assert.True(File.Exists(path));
                Assert.False(Assert.Single(listed, item => item.Path == path).IsAutomatic);
            });
        });
    }

    [Fact]
    public void List_backups_returns_empty_for_missing_directory()
    {
        WithDatabase((database, root) =>
        {
            var missing = Path.Combine(root, "does-not-exist");
            var backups = new BackupService(database).ListBackups(Manager(), missing);
            Assert.Empty(backups);
        });
    }

    [Fact]
    public void List_backups_excludes_manifest_and_temporary_sidecar_files()
    {
        WithDatabase((database, root) =>
        {
            var folder = Path.Combine(root, "sidecars");
            Directory.CreateDirectory(folder);
            var backupPath = Path.Combine(folder, "snapshot.db");
            File.WriteAllText(backupPath, "database");
            File.WriteAllText(backupPath + ".json", "{}");
            File.WriteAllText(backupPath + ".tmp", "partial");
            File.WriteAllText(Path.Combine(folder, "orphan.json"), "{}");

            var backups = new BackupService(database).ListBackups(Manager(), folder);

            var item = Assert.Single(backups);
            Assert.Equal(backupPath, item.Path);
        });
    }

    [Fact]
    public void Create_backup_failure_for_existing_directory_cleans_temporary_database()
    {
        WithDatabase((database, root) =>
        {
            var destinationDirectory = Path.Combine(root, "destination-is-directory.db");
            Directory.CreateDirectory(destinationDirectory);
            var temporaryPath = destinationDirectory + ".tmp";
            var service = new BackupService(database);

            Assert.ThrowsAny<IOException>(() => service.CreateBackup(destinationDirectory, Manager()));

            Assert.True(Directory.Exists(destinationDirectory));
            Assert.False(File.Exists(temporaryPath));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Create_backup_refuses_to_replace_an_existing_valid_backup_and_preserves_both_files()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "replace", "snapshot.db");
            var service = new BackupService(database);
            service.CreateBackup(backupPath, Manager());
            var originalDatabase = File.ReadAllBytes(backupPath);
            var originalManifest = File.ReadAllText(backupPath + ".json");
            var originalName = ScalarText(new PosDatabase(backupPath), "SELECT name FROM products ORDER BY id LIMIT 1");
            // Release the pooled read connection before byte-level file assertions on Windows.
            SqliteConnection.ClearAllPools();
            Execute(database, "UPDATE products SET name='LATEST-SNAPSHOT' WHERE id=(SELECT MIN(id) FROM products)");

            Assert.Throws<IOException>(() => service.CreateBackup(backupPath, Manager()));

            Assert.Equal(originalDatabase, File.ReadAllBytes(backupPath));
            Assert.Equal(originalManifest, File.ReadAllText(backupPath + ".json"));
            Assert.Equal(originalName, ScalarText(new PosDatabase(backupPath), "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.manual'"));
        });
    }

    [Fact]
    public void Create_backup_refuses_existing_stale_destination_without_changing_either_file()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "replace-stale", "snapshot.db");
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            File.WriteAllText(backupPath, "stale-not-sqlite");
            File.WriteAllText(backupPath + ".json", "stale-manifest");

            Assert.Throws<IOException>(() => new BackupService(database).CreateBackup(backupPath, Manager()));

            Assert.Equal("stale-not-sqlite", File.ReadAllText(backupPath));
            Assert.Equal("stale-manifest", File.ReadAllText(backupPath + ".json"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }


    [Fact]
    public void Restore_emergency_backup_contains_the_live_database_state_before_replacement()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            var backupPath = Path.Combine(root, "source", "known-good.db");
            service.CreateBackup(backupPath, Manager());
            Execute(database, "UPDATE products SET name='STATE-BEFORE-RESTORE' WHERE id=(SELECT MIN(id) FROM products)");

            service.Restore(backupPath, Manager());

            var emergency = Assert.Single(Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db"));
            Assert.Equal("ok", Integrity(emergency));
            Assert.Equal("STATE-BEFORE-RESTORE",
                ScalarText(new PosDatabase(emergency), "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Equal("ok", Integrity(database.DatabasePath));
        });
    }

    [Fact]
    public void Restore_rejects_live_database_path_without_creating_emergency_backup_or_audit()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");

            Assert.Throws<InvalidOperationException>(() => service.Restore(database.DatabasePath, Manager()));

            Assert.Equal(originalName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.False(Directory.Exists(service.DefaultBackupDirectory));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
        });
    }

    [Fact]
    public void Create_automatic_backup_marks_manifest_and_audit_as_automatic()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "automatic", "scheduled.db");
            new BackupService(database).CreateBackup(backupPath, Manager(), automatic: true);

            using var manifest = JsonDocument.Parse(File.ReadAllText(backupPath + ".json"));
            Assert.True(manifest.RootElement.GetProperty("automatic").GetBoolean());
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.automatic'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.manual'"));
        });
    }

    [Fact]
    public void Create_backup_rejects_blank_destination_without_creating_audit_or_backup_directory()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);

            Assert.Throws<ArgumentException>(() => service.CreateBackup("   ", Manager()));

            Assert.False(Directory.Exists(Path.Combine(root, "Backups")));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Restore_rejects_directory_as_backup_without_creating_emergency_snapshot()
    {
        WithDatabase((database, root) =>
        {
            var directoryPath = Path.Combine(root, "not-a-file");
            Directory.CreateDirectory(directoryPath);
            var service = new BackupService(database);
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");

            Assert.Throws<FileNotFoundException>(() => service.Restore(directoryPath, Manager()));

            Assert.Equal(originalName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.False(Directory.Exists(service.DefaultBackupDirectory));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
        });
    }

    [Fact]
    public void Restore_rejects_valid_sqlite_file_without_tiya_schema_before_creating_emergency_backup()
    {
        WithDatabase((database, root) =>
        {
            var invalidPath = Path.Combine(root, "empty-valid-sqlite.db");
            CreateSqliteFile(invalidPath, "CREATE TABLE unrelated(id INTEGER PRIMARY KEY);");
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");
            var service = new BackupService(database);

            Assert.Throws<InvalidDataException>(() => service.Restore(invalidPath, Manager()));

            Assert.Equal(originalName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.False(Directory.Exists(service.DefaultBackupDirectory));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
        });
    }

    [Fact]
    public void Restore_rejects_tiya_database_missing_required_core_table_before_emergency_backup()
    {
        WithDatabase((database, root) =>
        {
            var invalidPath = Path.Combine(root, "missing-core-table.db");
            CreateSqliteFile(invalidPath, "CREATE TABLE products(id INTEGER PRIMARY KEY, name TEXT NOT NULL);");
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");
            var service = new BackupService(database);

            Assert.Throws<InvalidDataException>(() => service.Restore(invalidPath, Manager()));

            Assert.Equal(originalName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.False(Directory.Exists(service.DefaultBackupDirectory));
        });
    }

    [Fact]
    public void Restore_rejects_backup_with_foreign_key_violations_before_creating_emergency_backup()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "invalid-relations", "broken.db");
            new BackupService(database).CreateBackup(backupPath, Manager());
            ExecuteRaw(backupPath, "INSERT INTO variants(product_id,barcode,sale_price_toman,stock_quantity) VALUES(999999,'ORPHAN-VARIANT',100,1);");
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");
            var service = new BackupService(database);

            Assert.Throws<InvalidDataException>(() => service.Restore(backupPath, Manager()));

            Assert.Equal(originalName, ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.False(Directory.Exists(service.DefaultBackupDirectory));
        });
    }

    [Fact]
    public void Create_backup_rejects_live_database_with_foreign_key_violations_without_publishing_files()
    {
        WithDatabase((database, root) =>
        {
            ExecuteRaw(database.DatabasePath, "INSERT INTO variants(product_id,barcode,sale_price_toman,stock_quantity) VALUES(999999,'ORPHAN-LIVE',100,1);");
            var backupPath = Path.Combine(root, "invalid-live", "snapshot.db");

            Assert.Throws<InvalidDataException>(() => new BackupService(database).CreateBackup(backupPath, Manager()));

            Assert.False(File.Exists(backupPath));
            Assert.False(File.Exists(backupPath + ".json"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Create_backup_rejects_live_database_missing_required_core_table_without_publishing_files()
    {
        WithDatabase((database, root) =>
        {
            Execute(database, "DROP TABLE recovery_cache");
            var backupPath = Path.Combine(root, "missing-live-table", "snapshot.db");

            Assert.Throws<InvalidDataException>(() => new BackupService(database).CreateBackup(backupPath, Manager()));

            Assert.False(File.Exists(backupPath));
            Assert.False(File.Exists(backupPath + ".json"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Create_backup_rejects_manifest_directory_without_replacing_existing_backup()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "protected", "snapshot.db");
            var service = new BackupService(database);
            service.CreateBackup(backupPath, Manager());
            var originalName = ScalarText(new PosDatabase(backupPath), "SELECT name FROM products ORDER BY id LIMIT 1");
            Execute(database, "UPDATE products SET name='NEW-LIVE-STATE' WHERE id=(SELECT MIN(id) FROM products)");
            File.Delete(backupPath + ".json");
            Directory.CreateDirectory(backupPath + ".json");

            Assert.Throws<IOException>(() => service.CreateBackup(backupPath, Manager()));

            Assert.Equal("ok", Integrity(backupPath));
            Assert.Equal(originalName, ScalarText(new PosDatabase(backupPath), "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.manual'"));
        });
    }

    [Fact]
    public void Create_backup_rejects_manifest_directory_without_publishing_database_or_audit()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "blocked", "snapshot.db");
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            Directory.CreateDirectory(backupPath + ".json");

            Assert.Throws<IOException>(() => new BackupService(database).CreateBackup(backupPath, Manager()));

            Assert.False(File.Exists(backupPath));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(backupPath)!, "snapshot.db.*.tmp"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Create_backup_preserves_legacy_temporary_sibling_when_publishing_successfully()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "unique-temp", "snapshot.db");
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            var legacyTemp = backupPath + ".tmp";
            File.WriteAllText(legacyTemp, "do-not-touch");
            
            new BackupService(database).CreateBackup(backupPath, Manager());

            Assert.Equal("do-not-touch", File.ReadAllText(legacyTemp));
            Assert.Equal("ok", Integrity(backupPath));
            Assert.DoesNotContain(
                Directory.GetFiles(Path.GetDirectoryName(backupPath)!, "snapshot.db.*.tmp"),
                path => !string.Equals(path, legacyTemp, StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void Create_backup_failure_for_directory_destination_preserves_existing_temporary_sibling()
    {
        WithDatabase((database, root) =>
        {
            var destinationDirectory = Path.Combine(root, "destination-is-directory.db");
            Directory.CreateDirectory(destinationDirectory);
            var legacyTemp = destinationDirectory + ".tmp";
            File.WriteAllText(legacyTemp, "keep-existing-temp");
            
            Assert.Throws<IOException>(() =>
                new BackupService(database).CreateBackup(destinationDirectory, Manager()));

            Assert.True(Directory.Exists(destinationDirectory));
            Assert.Equal("keep-existing-temp", File.ReadAllText(legacyTemp));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action LIKE 'backup.%'"));
        });
    }

    [Fact]
    public void Create_backup_concurrent_writes_to_same_destination_publish_only_one_complete_snapshot()
    {
        WithDatabase((database, root) =>
        {
            var backupPath = Path.Combine(root, "concurrent", "snapshot.db");
            var service = new BackupService(database);

            var results = Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                try
                {
                    service.CreateBackup(backupPath, Manager());
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
            }))).GetAwaiter().GetResult();

            Assert.Single(results, succeeded => succeeded);
            Assert.Single(results, succeeded => !succeeded);
            Assert.Equal("ok", Integrity(backupPath));
            Assert.True(File.Exists(backupPath + ".json"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.manual'"));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(backupPath)!, "snapshot.db.*.tmp"));
        });
    }

    [Fact]
    public void List_backups_uses_manifest_metadata_for_custom_named_automatic_backup()
    {
        WithDatabase((database, root) =>
        {
            var path = Path.Combine(root, "listed", "before-restore.db");
            var service = new BackupService(database);
            service.CreateBackup(path, Manager(), automatic: true);

            var item = Assert.Single(service.ListBackups(Manager(), Path.GetDirectoryName(path)!));

            Assert.True(item.IsAutomatic);
        });
    }

    [Fact]
    public void List_backups_uses_manifest_metadata_for_manual_backup_with_automatic_prefix()
    {
        WithDatabase((database, root) =>
        {
            var path = Path.Combine(root, "listed", "TIYA_AUTO_manual-name.db");
            var service = new BackupService(database);
            service.CreateBackup(path, Manager(), automatic: false);

            var item = Assert.Single(service.ListBackups(Manager(), Path.GetDirectoryName(path)!));

            Assert.False(item.IsAutomatic);
        });
    }

    [Fact]
    public void List_backups_falls_back_to_filename_for_legacy_backup_without_manifest()
    {
        WithDatabase((database, root) =>
        {
            var folder = Path.Combine(root, "legacy");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "TIYA_AUTO_legacy.db");
            File.WriteAllText(path, "legacy backup");
            
            var item = Assert.Single(new BackupService(database).ListBackups(Manager(), folder));

            Assert.True(item.IsAutomatic);
        });
    }

    [Fact]
    public void List_backups_falls_back_to_filename_when_manifest_is_malformed()
    {
        WithDatabase((database, root) =>
        {
            var folder = Path.Combine(root, "malformed-manifest");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "TIYA_AUTO_damaged-sidecar.db");
            File.WriteAllText(path, "legacy backup");
            File.WriteAllText(path + ".json", "{ malformed");

            var item = Assert.Single(new BackupService(database).ListBackups(Manager(), folder));

            Assert.True(item.IsAutomatic);
        });
    }

    [Fact]
    public void List_backups_marks_emergency_restore_snapshot_as_automatic()
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            var source = Path.Combine(root, "source", "known-good.db");
            service.CreateBackup(source, Manager());
            service.Restore(source, Manager());

            var emergency = Assert.Single(service.ListBackups(Manager(), service.DefaultBackupDirectory));

            Assert.StartsWith("TIYA_BEFORE_RESTORE_", Path.GetFileName(emergency.Path));
            Assert.True(emergency.IsAutomatic);
        });
    }

    [Fact]
    public void Create_automatic_backup_does_not_reuse_snapshot_when_manifest_is_missing()
    {
        AssertInvalidManifestIsNotReused(manifest => File.Delete(manifest));
    }

    [Fact]
    public void Create_automatic_backup_does_not_reuse_snapshot_when_manifest_is_malformed()
    {
        AssertInvalidManifestIsNotReused(manifest => File.WriteAllText(manifest, "{not-json"));
    }

    [Fact]
    public void Create_automatic_backup_does_not_reuse_snapshot_for_another_product()
    {
        AssertInvalidManifestIsNotReused(manifest =>
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("TIYA POS", "OTHER APP", StringComparison.Ordinal)));
    }

    [Fact]
    public void Create_automatic_backup_does_not_reuse_snapshot_with_unsupported_manifest_version()
    {
        AssertInvalidManifestIsNotReused(manifest =>
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"formatVersion\": 1", "\"formatVersion\": 99", StringComparison.Ordinal)));
    }

    [Fact]
    public void Create_automatic_backup_does_not_reuse_snapshot_when_manifest_names_another_database()
    {
        AssertInvalidManifestIsNotReused(manifest =>
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"databaseFile\":", "\"databaseFile\": \"different.db\", \"originalDatabaseFile\":", StringComparison.Ordinal)));
    }

    private static void AssertInvalidManifestIsNotReused(Action<string> invalidateManifest)
    {
        WithDatabase((database, root) =>
        {
            var service = new BackupService(database);
            var folder = Path.Combine(root, "manifest-validation");
            Directory.CreateDirectory(folder);
            var prefix = $"TIYA_AUTO_{JalaliDate(DateTime.Now)}";
            var candidate = Path.Combine(folder, prefix + "_100000_existing.db");
            service.CreateBackup(candidate, Manager(), automatic: true);
            invalidateManifest(candidate + ".json");

            var selected = service.CreateAutomaticScheduledBackup("daily", folder);

            Assert.NotEqual(candidate, selected);
            Assert.True(File.Exists(selected));
            Assert.True(File.Exists(selected + ".json"));
            Assert.Equal("ok", Integrity(selected));
            using var manifest = JsonDocument.Parse(File.ReadAllText(selected + ".json"));
            Assert.Equal("TIYA POS", manifest.RootElement.GetProperty("product").GetString());
            Assert.Equal(Path.GetFileName(selected), manifest.RootElement.GetProperty("databaseFile").GetString());
        });
    }

    private static string JalaliDate(DateTime localTime)
    {
        var calendar = new PersianCalendar();
        return $"{calendar.GetYear(localTime):0000}{calendar.GetMonth(localTime):00}{calendar.GetDayOfMonth(localTime):00}";
    }

    private static UserSession Manager() => new(1, "manager", "Manager", "manager");
    private static UserSession Seller() => new(2, "seller", "Seller", "seller");

    private static void WithDatabase(Action<PosDatabase, string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), $"tiya-stage61-backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "store.db");
        try
        {
            var database = new PosDatabase(databasePath);
            database.Initialize();
            using (var seed = database.OpenConnection())
            using (var users = seed.CreateCommand())
            {
                users.CommandText = """
                    INSERT INTO app_users(id,username,display_name,role,is_active)
                    VALUES(1,'manager','Manager','manager',1),
                          (2,'seller','Seller','seller',1);
                    """;
                users.ExecuteNonQuery();
            }
            action(database, root);
        }
        finally
        {
            // PosDatabase and BackupService use pooled SQLite connections. Clear
            // every pool after the action so Windows releases database/WAL handles
            // before the isolated temporary directory is removed.
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void CreateSqliteFile(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void ExecuteRaw(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = false,
            Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Integrity(string path)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check";
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    private static long Scalar(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string ScalarText(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    private static void Execute(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
