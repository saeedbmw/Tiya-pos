using System.Globalization;
using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class RecoveryCacheServiceTests
{
    [Fact]
    public void Checkpoint_interval_defaults_to_five_minutes()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.Equal(TimeSpan.FromMinutes(5), service.CheckpointInterval);
        });
    }

    [Fact]
    public void Save_persists_snapshot_and_get_returns_all_fields()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fa-IR");

            WithDatabase(database =>
            {
                var service = new RecoveryCacheService(database);
                var payload = new { Invoice = "INV-REC-001", TotalToman = 125000 };

                service.Save("sale:active", "sale", payload);

                var snapshot = service.Get("sale:active");
                Assert.NotNull(snapshot);
                Assert.Equal("sale:active", snapshot.CacheKey);
                Assert.Equal("sale", snapshot.OperationType);
                Assert.Contains("INV-REC-001", snapshot.PayloadJson, StringComparison.Ordinal);
                Assert.True(snapshot.UpdatedAt > DateTime.MinValue);
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Save_replaces_existing_snapshot_for_same_cache_key()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save("sale:active", "sale", new { Invoice = "OLD", Total = 100 });
            service.Save("sale:active", "purchase", new { Invoice = "NEW", Total = 250 });

            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get("sale:active"));
            Assert.Equal("purchase", snapshot.OperationType);
            Assert.Contains("NEW", snapshot.PayloadJson, StringComparison.Ordinal);
            Assert.DoesNotContain("OLD", snapshot.PayloadJson, StringComparison.Ordinal);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void Save_rejects_blank_cache_key_without_writing()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.Throws<ArgumentException>(() => service.Save("  ", "sale", new { Value = 1 }));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void Save_rejects_blank_operation_type_without_writing()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.Throws<ArgumentException>(() => service.Save("sale:active", "  ", new { Value = 1 }));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void TryReserve_creates_first_snapshot_and_returns_true()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.True(service.TryReserve("sale:active", "sale", new { Invoice = "INV-RES-001" }));
            Assert.Equal("sale", service.Get("sale:active")?.OperationType);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void TryReserve_does_not_overwrite_an_existing_unresolved_operation()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.True(service.TryReserve("sale:active", "sale", new { Invoice = "ORIGINAL" }));

            Assert.False(service.TryReserve("sale:active", "purchase", new { Invoice = "REPLACEMENT" }));

            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get("sale:active"));
            Assert.Equal("sale", snapshot.OperationType);
            Assert.Contains("ORIGINAL", snapshot.PayloadJson, StringComparison.Ordinal);
            Assert.DoesNotContain("REPLACEMENT", snapshot.PayloadJson, StringComparison.Ordinal);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void Get_returns_null_for_unknown_cache_key()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.Null(service.Get("missing:operation"));
        });
    }

    [Fact]
    public void Deserialize_restores_typed_recovery_payload()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save("sale:typed", "sale", new RecoveryPayload("INV-TYPED-001", 3, 78000));

            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get("sale:typed"));
            var restored = service.Deserialize<RecoveryPayload>(snapshot);

            Assert.Equal(new RecoveryPayload("INV-TYPED-001", 3, 78000), restored);
        });
    }

    [Fact]
    public void ListPending_returns_all_unresolved_snapshots()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save("sale:one", "sale", new { Value = 1 });
            service.Save("purchase:two", "purchase", new { Value = 2 });

            var pending = service.ListPending();

            Assert.Equal(2, pending.Count);
            Assert.Contains(pending, x => x.CacheKey == "sale:one" && x.OperationType == "sale");
            Assert.Contains(pending, x => x.CacheKey == "purchase:two" && x.OperationType == "purchase");
        });
    }

    [Fact]
    public void Clear_removes_only_the_requested_recovery_snapshot()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save("sale:one", "sale", new { Value = 1 });
            service.Save("purchase:two", "purchase", new { Value = 2 });

            service.Clear("sale:one");

            Assert.Null(service.Get("sale:one"));
            Assert.NotNull(service.Get("purchase:two"));
            Assert.Single(service.ListPending());
        });
    }

    [Fact]
    public void ClearIfMatches_removes_snapshot_when_key_type_and_payload_match()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var payload = new RecoveryPayload("INV-CLEAR-001", 1, 1000);
            service.Save("sale:clear", "sale", payload);

            Assert.True(service.ClearIfMatches("sale:clear", "sale", payload));
            Assert.Null(service.Get("sale:clear"));
        });
    }

    [Fact]
    public void ClearIfMatches_preserves_newer_snapshot_when_stale_payload_is_supplied()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save("sale:guarded", "sale", new RecoveryPayload("INV-OLD", 1, 1000));
            var newer = new RecoveryPayload("INV-NEW", 2, 3000);
            service.Save("sale:guarded", "sale", newer);

            Assert.False(service.ClearIfMatches("sale:guarded", "sale",
                new RecoveryPayload("INV-OLD", 1, 1000)));

            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get("sale:guarded"));
            Assert.Equal(newer, service.Deserialize<RecoveryPayload>(snapshot));
        });
    }

    [Fact]
    public void ClearIfMatches_preserves_snapshot_when_operation_type_differs()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var payload = new RecoveryPayload("INV-TYPE-001", 1, 1000);
            service.Save("sale:type-guard", "sale", payload);

            Assert.False(service.ClearIfMatches("sale:type-guard", "purchase", payload));
            Assert.NotNull(service.Get("sale:type-guard"));
        });
    }

    [Fact]
    public void ClearAll_removes_every_pending_snapshot()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save("sale:one", "sale", new { Value = 1 });
            service.Save("purchase:two", "purchase", new { Value = 2 });

            service.ClearAll();

            Assert.Empty(service.ListPending());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void Concurrent_reservations_for_same_key_allow_exactly_one_winner()
    {
        WithDatabase(database =>
        {
            var attempts = Enumerable.Range(0, 12)
                .Select(index => Task.Run(() =>
                    new RecoveryCacheService(database).TryReserve(
                        "sale:concurrent", "sale", new { Attempt = index })))
                .ToArray();

            var results = Task.WhenAll(attempts).GetAwaiter().GetResult();

            Assert.Single(results, x => x);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
            var snapshot = Assert.IsType<RecoverySnapshot>(new RecoveryCacheService(database).Get("sale:concurrent"));
            Assert.Equal("sale", snapshot.OperationType);
        });
    }

    [Fact]
    public void TryReserve_rejects_blank_cache_key_without_writing()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.Throws<ArgumentException>(() => service.TryReserve("  ", "sale", new { Value = 1 }));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void TryReserve_rejects_blank_operation_type_without_writing()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.Throws<ArgumentException>(() => service.TryReserve("sale:active", "  ", new { Value = 1 }));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void TryReserve_keeps_distinct_cache_keys_independent()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.True(service.TryReserve("sale:one", "sale", new { Invoice = "ONE" }));
            Assert.True(service.TryReserve("sale:two", "sale", new { Invoice = "TWO" }));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
            Assert.Contains("ONE", service.Get("sale:one")!.PayloadJson, StringComparison.Ordinal);
            Assert.Contains("TWO", service.Get("sale:two")!.PayloadJson, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void TryReserve_does_not_replace_existing_snapshot_even_when_payload_is_identical()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var payload = new RecoveryPayload("INV-RES-REPLAY", 1, 1500);
            Assert.True(service.TryReserve("sale:replay", "sale", payload));
            Assert.False(service.TryReserve("sale:replay", "sale", payload));
            Assert.Single(service.ListPending());
            Assert.Equal(payload, service.Deserialize<RecoveryPayload>(service.Get("sale:replay")!));
        });
    }

    [Fact]
    public void Save_updates_snapshot_created_by_reservation_for_checkpointing()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.TryReserve("sale:checkpoint", "sale", new RecoveryPayload("INV-BEFORE", 1, 1000));
            var checkpoint = new RecoveryPayload("INV-AFTER", 2, 2400);

            service.Save("sale:checkpoint", "sale", checkpoint);

            Assert.Equal(checkpoint, service.Deserialize<RecoveryPayload>(service.Get("sale:checkpoint")!));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache"));
        });
    }

    [Fact]
    public void TryReserve_persists_null_payload_as_json_null()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.True(service.TryReserve<string?>("sale:null-reserve", "sale", null));
            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get("sale:null-reserve"));
            Assert.Equal("null", snapshot.PayloadJson);
            Assert.Null(service.Deserialize<string?>(snapshot));
        });
    }

    [Fact]
    public void Save_persists_null_payload_as_json_null()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Save<string?>("sale:null-save", "sale", null);
            var snapshot = Assert.IsType<RecoverySnapshot>(service.Get("sale:null-save"));
            Assert.Equal("null", snapshot.PayloadJson);
            Assert.Null(service.Deserialize<string?>(snapshot));
        });
    }

    [Fact]
    public void ClearIfMatches_rejects_changed_payload_without_deleting_snapshot()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            var saved = new RecoveryPayload("INV-EXACT", 1, 1000);
            service.Save("sale:exact", "sale", saved);

            Assert.False(service.ClearIfMatches("sale:exact", "sale",
                new RecoveryPayload("INV-EXACT", 2, 1000)));
            Assert.Equal(saved, service.Deserialize<RecoveryPayload>(service.Get("sale:exact")!));
        });
    }

    [Fact]
    public void ClearIfMatches_returns_false_for_missing_cache_key()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            Assert.False(service.ClearIfMatches("missing:key", "sale", new { Value = 1 }));
            Assert.Empty(service.ListPending());
        });
    }

    [Fact]
    public void Clear_is_idempotent_for_missing_cache_key()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database);
            service.Clear("missing:key");
            service.Clear("missing:key");
            Assert.Empty(service.ListPending());
        });
    }

    [Fact]
    public void Checkpoint_interval_can_be_configured()
    {
        WithDatabase(database =>
        {
            var service = new RecoveryCacheService(database)
            {
                CheckpointInterval = TimeSpan.FromMinutes(2)
            };
            Assert.Equal(TimeSpan.FromMinutes(2), service.CheckpointInterval);
        });
    }

    private sealed record RecoveryPayload(string InvoiceNumber, int Quantity, long TotalToman);

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-recovery-{Guid.NewGuid():N}.db");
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
