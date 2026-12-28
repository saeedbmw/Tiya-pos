using System.Text.Json;
using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class RecoveryCacheEdgeCaseTests
{
    [Fact]
    public void Save_serialization_failure_does_not_create_snapshot()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var cyclic = new CyclicPayload();
            cyclic.Next = cyclic;

            Assert.Throws<JsonException>(() => service.Save("sale:cyclic", "sale", cyclic));
            Assert.Empty(service.ListPending());
        });
    }

    [Fact]
    public void Save_serialization_failure_preserves_existing_snapshot()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var original = new OriginalPayload("INV-KEEP", 2, 1200);
            service.Save("sale:stable", "sale", original);
            var cyclic = new CyclicPayload();
            cyclic.Next = cyclic;

            Assert.Throws<JsonException>(() => service.Save("sale:stable", "purchase", cyclic));

            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get("sale:stable"));
            Assert.Equal("sale", snapshot.OperationType);
            Assert.Equal(original, service.Deserialize<OriginalPayload>(snapshot));
        });
    }

    [Fact]
    public void TryReserve_serialization_failure_does_not_create_snapshot()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var cyclic = new CyclicPayload();
            cyclic.Next = cyclic;

            Assert.Throws<JsonException>(() => service.TryReserve("sale:cyclic", "sale", cyclic));
            Assert.Empty(service.ListPending());
        });
    }

    [Fact]
    public void TryReserve_serialization_failure_preserves_existing_snapshot()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var original = new OriginalPayload("INV-RESERVE-KEEP", 2, 2400);
            Assert.True(service.TryReserve("sale:stable", "sale", original));
            var cyclic = new CyclicPayload();
            cyclic.Next = cyclic;

            Assert.Throws<JsonException>(() => service.TryReserve("sale:stable", "purchase", cyclic));

            Assert.Equal(original, service.Deserialize<OriginalPayload>(service.Get("sale:stable")!));
            Assert.Single(service.ListPending());
        });
    }

    [Fact]
    public void Save_treats_sql_metacharacters_and_unicode_as_literal_key_and_type_values()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            const string key = "sale:'; DROP TABLE recovery_cache; -- / فروش";
            const string operationType = "sales' OR 1=1 -- / خرید";
            var payload = new OriginalPayload("INV-SQL-SAFE", 1, 900);

            service.Save(key, operationType, payload);

            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get(key));
            Assert.Equal(key, snapshot.CacheKey);
            Assert.Equal(operationType, snapshot.OperationType);
            Assert.Equal(payload, service.Deserialize<OriginalPayload>(snapshot));
            Assert.Equal(1, service.ListPending().Count);
        });
    }

    [Fact]
    public void TryReserve_treats_sql_metacharacters_and_unicode_as_literal_key_and_type_values()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            const string key = "purchase:'; DELETE FROM recovery_cache; -- / کالا";
            const string operationType = "purchase' OR 'x'='x -- / تأمین";
            var payload = new OriginalPayload("INV-RES-SQL-SAFE", 3, 4500);

            Assert.True(service.TryReserve(key, operationType, payload));

            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get(key));
            Assert.Equal(key, snapshot.CacheKey);
            Assert.Equal(operationType, snapshot.OperationType);
            Assert.Equal(payload, service.Deserialize<OriginalPayload>(snapshot));
            Assert.Equal(1, service.ListPending().Count);
        });
    }

    [Fact]
    public void Clear_removes_exact_key_without_removing_prefix_related_key()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save("sale:user-1", "sale", new { Value = 1 });
            service.Save("sale:user-10", "sale", new { Value = 10 });

            service.Clear("sale:user-1");

            Assert.Null(service.Get("sale:user-1"));
            Assert.NotNull(service.Get("sale:user-10"));
            Assert.Single(service.ListPending());
        });
    }

    [Fact]
    public void ClearIfMatches_removes_only_the_exact_matching_key()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var payload = new OriginalPayload("INV-SAME-PAYLOAD", 1, 500);
            service.Save("sale:first", "sale", payload);
            service.Save("sale:second", "sale", payload);

            Assert.True(service.ClearIfMatches("sale:first", "sale", payload));

            Assert.Null(service.Get("sale:first"));
            Assert.Equal(payload, service.Deserialize<OriginalPayload>(service.Get("sale:second")!));
            Assert.Single(service.ListPending());
        });
    }

    [Fact]
    public void Deserialize_throws_for_malformed_json_without_changing_snapshot()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save("sale:malformed", "sale", new { Value = 1 });
            var malformed = new RecoverySnapshot("sale:malformed", "sale", "{not-json", DateTime.UtcNow);

            Assert.Throws<JsonException>(() => service.Deserialize<OriginalPayload>(malformed));
            Assert.NotNull(service.Get("sale:malformed"));
        });
    }

    [Fact]
    public void Deserialize_throws_when_json_root_has_an_incompatible_shape()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var incompatible = new RecoverySnapshot("sale:shape", "sale", "[]", DateTime.UtcNow);

            Assert.Throws<JsonException>(() => service.Deserialize<OriginalPayload>(incompatible));
            Assert.Empty(service.ListPending());
        });
    }

    [Fact]
    public void ListPending_returns_empty_collection_when_cache_is_empty()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);

            Assert.Empty(service.ListPending());
        });
    }

    [Fact]
    public void ClearAll_is_idempotent_when_cache_is_already_empty()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);

            service.ClearAll();
            service.ClearAll();

            Assert.Empty(service.ListPending());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void ResolveRecoveryOperationKey_preserves_key_at_128_character_limit()
    {
        var operationKey = new string('k', 128);

        var resolved = TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey(operationKey);

        Assert.Equal(operationKey, resolved);
    }

    [Fact]
    public void ResolveRecoveryOperationKey_replaces_key_over_128_characters()
    {
        var resolved = TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey(new string('x', 129));

        Assert.NotEqual(new string('x', 129), resolved);
        Assert.True(Guid.TryParseExact(resolved, "N", out _));
    }

    [Fact]
    public void ResolveRecoveryOperationKey_generates_fresh_key_for_null()
    {
        var resolved = TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey(null);

        Assert.True(Guid.TryParseExact(resolved, "N", out _));
    }

    [Fact]
    public void ResolveRecoveryOperationKey_generates_fresh_key_for_empty_value()
    {
        var resolved = TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey("");

        Assert.True(Guid.TryParseExact(resolved, "N", out _));
    }

    [Fact]
    public void ResolveRecoveryOperationKey_generates_fresh_key_for_whitespace_value()
    {
        var resolved = TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey("   ");

        Assert.True(Guid.TryParseExact(resolved, "N", out _));
    }

    private sealed class CyclicPayload
    {
        public CyclicPayload? Next { get; set; }
    }

    private sealed record OriginalPayload(string InvoiceNumber, int Quantity, long TotalToman);

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-recovery-edge-{Guid.NewGuid():N}.db");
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

    private static long Scalar(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
