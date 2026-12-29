using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class BackupServiceTests
{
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
            var originalName = ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1");
            Execute(database, "UPDATE products SET name='SELLER-MUST-NOT-RESTORE' WHERE id=(SELECT MIN(id) FROM products)");

            Assert.Throws<UnauthorizedAccessException>(() => service.Restore(backupPath, Seller()));

            Assert.Equal("SELLER-MUST-NOT-RESTORE", ScalarText(database, "SELECT name FROM products ORDER BY id LIMIT 1"));
            Assert.Empty(Directory.Exists(service.DefaultBackupDirectory)
                ? Directory.GetFiles(service.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db")
                : []);
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'"));
        });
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
            action(database, root);
        }
        finally
        {
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString());
            SqliteConnection.ClearPool(pool);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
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
