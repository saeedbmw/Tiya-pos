using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class PaymentMethodRegistryTests
{
    [Fact]
    public void Initialize_seeds_stable_system_payment_methods()
    {
        WithDatabase(database =>
        {
            var methods = new PaymentMethodService(database).GetAll();
            Assert.Collection(methods,
                x => { Assert.Equal("cash", x.MethodId); Assert.Equal("نقدی", x.Title); Assert.Equal("cash", x.MethodGroup); },
                x => { Assert.Equal("card", x.MethodId); Assert.Equal("کارتخوان", x.Title); Assert.Equal("card", x.MethodGroup); },
                x => { Assert.Equal("store_credit", x.MethodId); Assert.Equal("نسیه", x.Title); Assert.Equal("store_credit", x.MethodGroup); });
        });
    }

    [Fact]
    public void Manager_can_add_four_provider_methods_without_a_fixed_limit()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            foreach (var name in new[] { "دیجی‌پی", "اسنپ‌پی", "اعتبارینو", "پرداخت اقساطی فروشگاه" })
                service.AddProviderCreditMethod(name, "manager-test");
            var providers = service.GetAll().Where(x => x.MethodGroup == "provider_credit").ToArray();
            Assert.Equal(4, providers.Length);
            Assert.Equal(7, service.GetActive().Count);
            Assert.All(providers, x => Assert.StartsWith("provider-credit:", x.MethodId));
        });
    }

    [Fact]
    public void Rename_and_deactivate_keep_stable_identity()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            var created = service.AddProviderCreditMethod("دیجی‌پی", "manager-test");
            service.Rename(created.MethodId, "دیجی‌پی اقساطی", "manager-test");
            service.SetActive(created.MethodId, false, "manager-test");
            var stored = service.GetAll().Single(x => x.MethodId == created.MethodId);
            Assert.Equal("دیجی‌پی اقساطی", stored.Title);
            Assert.False(stored.IsActive);
            Assert.DoesNotContain(service.GetActive(), x => x.MethodId == created.MethodId);
        });
    }

    [Fact]
    public void Registry_rejects_disabling_the_last_active_method()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            service.SetActive("card", false, "manager-test");
            service.SetActive("store_credit", false, "manager-test");
            Assert.Throws<InvalidOperationException>(() => service.SetActive("cash", false, "manager-test"));
            Assert.Single(service.GetActive());
        });
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-payment-methods-{Guid.NewGuid():N}.db");
        var previous = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", path);
            var database = new PosDatabase(); database.Initialize(); action(database);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", previous);
            var connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
            using (var poolConnection = new SqliteConnection(connectionString)) SqliteConnection.ClearPool(poolConnection);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = path + suffix; if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}
