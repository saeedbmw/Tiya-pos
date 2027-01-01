using Microsoft.Data.Sqlite;
using TiyaPos.Models;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class OpenCartServiceTests
{
    // PosDatabase.Initialize seeds demo rows with low IDs; keep fixture identities isolated.
    private const long VariantIdOffset = 1_000_000;
    private const long ProductIdOffset = 2_000_000;
    private static long TestVariantId(long id) => VariantIdOffset + id;
    private static long TestProductId(long id) => ProductIdOffset + id;
    private static string CartJson(long variantId, int quantity)
        => $"[{{\"VariantId\":{TestVariantId(variantId)},\"Quantity\":{quantity}}}]";

    [Fact]
    public void Save_rejects_empty_cart_without_persisting_or_auditing()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);

            Assert.Throws<InvalidOperationException>(() => service.Save(Array.Empty<CartLine>(), 0));

            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_creates_open_cart_and_audit_entry()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);

            var id = service.Save([Line(1, 5, 2)], 350);

            Assert.False(string.IsNullOrWhiteSpace(id));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM open_carts WHERE id=$id", ("$id", id)));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved' AND entity_id=$id", ("$id", id)));
            Assert.Equal("{\"lineCount\":1}", Text(database, "SELECT details_json FROM audit_log WHERE action='cart.saved' AND entity_id=$id", ("$id", id)));
        });
    }

    [Fact]
    public void Suspended_cart_preserves_reserved_invoice_number_and_operation_key()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 1)], 0, invoiceNumber: "000007", operationKey: "cart-operation-7");

            var summary = Assert.Single(service.ListOpen());
            Assert.Equal("000007", summary.InvoiceNumber);
            Assert.Equal("cart-operation-7", summary.OperationKey);

            var loaded = Assert.IsType<(string Id, List<CartLine> Lines, long Discount, long? CustomerId, string? InvoiceNumber, string? OperationKey)>(service.LoadWithInvoiceDetails(id));
            Assert.Equal("000007", loaded.InvoiceNumber);
            Assert.Equal("cart-operation-7", loaded.OperationKey);
            Assert.Single(loaded.Lines);
        });
    }

    [Fact]
    public void Save_with_existing_id_updates_cart_without_creating_duplicate_rows()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            SeedVariant(database, 2, 102, 8);
            var service = new OpenCartService(database);

            var id = service.Save([Line(1, 5, 1)], 100, "cart-stable");
            var updatedId = service.Save([Line(2, 8, 3)], 275, id);

            Assert.Equal("cart-stable", id);
            Assert.Equal(id, updatedId);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM open_carts WHERE id=$id", ("$id", id)));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved' AND entity_id=$id", ("$id", id)));
            var loaded = Assert.IsType<(string Id, List<CartLine> Lines, long Discount)>(service.Load(id));
            Assert.Equal(TestVariantId(2), loaded.Lines.Single().Variant.Id);
            Assert.Equal(3, loaded.Lines.Single().Quantity);
            Assert.Equal(275, loaded.Discount);
        });
    }

    [Fact]
    public void Concurrent_saves_of_independent_open_carts_persist_each_cart_and_audit()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            SeedVariant(database, 2, 102, 8);
            var service = new OpenCartService(database);

            var firstSave = Task.Run(() => service.Save([Line(1, 5, 2)], 100));
            var secondSave = Task.Run(() => service.Save([Line(2, 8, 3)], 250));
            Task.WaitAll(firstSave, secondSave);

            var firstId = firstSave.Result;
            var secondId = secondSave.Result;
            Assert.NotEqual(firstId, secondId);
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM open_carts"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
            var first = Assert.IsType<(string Id, List<CartLine> Lines, long Discount)>(service.Load(firstId));
            var second = Assert.IsType<(string Id, List<CartLine> Lines, long Discount)>(service.Load(secondId));
            Assert.Equal(TestVariantId(1), first.Lines.Single().Variant.Id);
            Assert.Equal(2, first.Lines.Single().Quantity);
            Assert.Equal(100, first.Discount);
            Assert.Equal(TestVariantId(2), second.Lines.Single().Variant.Id);
            Assert.Equal(3, second.Lines.Single().Quantity);
            Assert.Equal(250, second.Discount);
        });
    }

    [Fact]
    public void Concurrent_updates_of_same_open_cart_preserve_one_complete_payload_and_both_audits()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            SeedVariant(database, 2, 102, 8);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 1)], 50, "cart-concurrent-update");

            var firstUpdate = Task.Run(() => service.Save([Line(1, 5, 4)], 125, id));
            var secondUpdate = Task.Run(() => service.Save([Line(2, 8, 6)], 475, id));
            Task.WaitAll(firstUpdate, secondUpdate);

            Assert.Equal(id, firstUpdate.Result);
            Assert.Equal(id, secondUpdate.Result);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM open_carts WHERE id=$id", ("$id", id)));
            Assert.Equal(3L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved' AND entity_id=$id", ("$id", id)));

            var stored = Assert.IsType<(string Id, List<CartLine> Lines, long Discount)>(service.Load(id));
            var line = Assert.Single(stored.Lines);
            var isFirstPayload = line.Variant.Id == TestVariantId(1) && line.Quantity == 4 && stored.Discount == 125;
            var isSecondPayload = line.Variant.Id == TestVariantId(2) && line.Quantity == 6 && stored.Discount == 475;
            Assert.True(isFirstPayload || isSecondPayload, "The stored cart must match one complete submitted snapshot.");
        });
    }

    [Fact]
    public void Save_and_load_with_customer_preserve_customer_identity()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            Execute(database, "INSERT INTO customers(mobile,full_name) VALUES('09120000001','مشتری آزمون')");
            var customerId = Scalar(database, "SELECT id FROM customers WHERE mobile='09120000001'");
            var service = new OpenCartService(database);

            var id = service.Save([Line(1, 5, 2)], 125, customerId: customerId);
            var loaded = Assert.IsType<(string Id, List<CartLine> Lines, long Discount, long? CustomerId)>(service.LoadWithCustomer(id));

            Assert.Equal(customerId, loaded.CustomerId);
            Assert.Equal(125, loaded.Discount);
            Assert.Equal(2, loaded.Lines.Single().Quantity);
        });
    }

    [Fact]
    public void Save_rejects_missing_or_inactive_customer_without_writes()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            Execute(database, "INSERT INTO customers(mobile,full_name,is_active) VALUES('09120000002','مشتری غیرفعال',0)");
            var inactiveId = Scalar(database, "SELECT id FROM customers WHERE mobile='09120000002'");
            var service = new OpenCartService(database);

            Assert.Throws<InvalidOperationException>(() => service.Save([Line(1, 5, 1)], 0, customerId: inactiveId));
            Assert.Throws<InvalidOperationException>(() => service.Save([Line(1, 5, 1)], 0, customerId: 999999));

            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Initialize_migrates_existing_open_cart_table_with_nullable_customer_id()
    {
        WithDatabase(database =>
        {
            Execute(database, """
                DROP INDEX IF EXISTS ix_open_carts_updated;
                ALTER TABLE open_carts RENAME TO open_carts_with_customer;
                CREATE TABLE open_carts (
                    id TEXT PRIMARY KEY, label TEXT NOT NULL, cart_json TEXT NOT NULL,
                    discount_toman INTEGER NOT NULL DEFAULT 0 CHECK(discount_toman >= 0),
                    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
                INSERT INTO open_carts(id,label,cart_json,discount_toman,updated_at)
                    VALUES('legacy-cart','فاکتور قدیمی','[]',0,CURRENT_TIMESTAMP);
                DROP TABLE open_carts_with_customer;
                """);

            database.Initialize();

            Assert.Contains("customer_id", TableColumns(database, "open_carts"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM open_carts WHERE id='legacy-cart' AND customer_id IS NULL"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_open_carts_updated'"));
        });
    }

    [Fact]
    public void Save_assigns_independent_ids_to_distinct_open_carts()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);

            var first = service.Save([Line(1, 5, 1)], 0);
            var second = service.Save([Line(1, 5, 2)], 50);

            Assert.NotEqual(first, second);
            Assert.Equal(2, service.ListOpen().Count);
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM open_carts"));
        });
    }

    [Fact]
    public void ListOpen_returns_saved_line_count_discount_and_identity()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            SeedVariant(database, 2, 102, 8);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 1), Line(2, 8, 2)], 425);

            var summary = Assert.Single(service.ListOpen());

            Assert.Equal(id, summary.Id);
            Assert.Equal(2, summary.LineCount);
            Assert.Equal(425, summary.DiscountToman);
            Assert.False(string.IsNullOrWhiteSpace(summary.Label));
            Assert.False(string.IsNullOrWhiteSpace(summary.UpdatedAt));
        });
    }

    [Fact]
    public void Load_restores_variant_quantity_and_discount()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 6);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 6, 4)], 700);

            var loaded = Assert.IsType<(string Id, List<CartLine> Lines, long Discount)>(service.Load(id));

            Assert.Equal(id, loaded.Id);
            var line = Assert.Single(loaded.Lines);
            Assert.Equal(TestVariantId(1), line.Variant.Id);
            Assert.Equal(4, line.Quantity);
            Assert.Equal(700, loaded.Discount);
        });
    }

    [Fact]
    public void LoadLatest_returns_saved_open_cart_when_one_exists()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 4);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 4, 2)], 125);

            var loaded = service.LoadLatest();

            Assert.NotNull(loaded);
            Assert.Equal(id, loaded.Value.Id);
            Assert.Equal(2, loaded.Value.Lines.Single().Quantity);
            Assert.Equal(125, loaded.Value.Discount);
        });
    }

    [Fact]
    public void LoadLatest_returns_null_when_no_open_carts_exist()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);

            Assert.Null(service.LoadLatest());
        });
    }

    [Fact]
    public void Load_clamps_saved_quantity_to_current_available_stock()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 2);
            InsertOpenCart(database, "cart-overstock", CartJson(1, 7), 0);

            var loaded = new OpenCartService(database).Load("cart-overstock");

            Assert.NotNull(loaded);
            Assert.Equal(2, loaded.Value.Lines.Single().Quantity);
        });
    }

    [Fact]
    public void Load_skips_inactive_variant()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            Execute(database, $"UPDATE variants SET is_active=0 WHERE id={TestVariantId(1)}");
            InsertOpenCart(database, "cart-inactive-variant", CartJson(1, 1), 0);

            var loaded = new OpenCartService(database).Load("cart-inactive-variant");

            Assert.NotNull(loaded);
            Assert.Empty(loaded.Value.Lines);
        });
    }

    [Fact]
    public void Load_skips_variant_when_parent_product_is_inactive()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            Execute(database, $"UPDATE products SET is_active=0 WHERE id={TestProductId(101)}");
            InsertOpenCart(database, "cart-inactive-product", CartJson(1, 1), 0);

            var loaded = new OpenCartService(database).Load("cart-inactive-product");

            Assert.NotNull(loaded);
            Assert.Empty(loaded.Value.Lines);
        });
    }

    [Fact]
    public void Load_skips_variant_with_zero_available_stock()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 0);
            InsertOpenCart(database, "cart-no-stock", CartJson(1, 1), 0);

            var loaded = new OpenCartService(database).Load("cart-no-stock");

            Assert.NotNull(loaded);
            Assert.Empty(loaded.Value.Lines);
        });
    }

    [Fact]
    public void Load_skips_variant_that_no_longer_exists()
    {
        WithDatabase(database =>
        {
            InsertOpenCart(database, "cart-missing-variant", "[{\"VariantId\":999,\"Quantity\":1}]", 0);

            var loaded = new OpenCartService(database).Load("cart-missing-variant");

            Assert.NotNull(loaded);
            Assert.Empty(loaded.Value.Lines);
        });
    }

    [Fact]
    public void Load_returns_null_for_unknown_open_cart_id()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);

            Assert.Null(service.Load("missing-cart"));
        });
    }

    [Fact]
    public void Delete_removes_open_cart_and_records_resume_audit()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 1)], 0);

            service.Delete(id);

            Assert.Null(service.Load(id));
            Assert.Empty(service.ListOpen());
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.resumed' AND entity_type='open_cart' AND entity_id=$id", ("$id", id)));
        });
    }

    [Fact]
    public void Save_rejects_null_lines_without_writes()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            Assert.Throws<ArgumentNullException>(() => service.Save(null!, 0));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rejects_negative_discount_without_writes()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            Assert.Throws<ArgumentOutOfRangeException>(() => service.Save([Line(1, 5, 1)], -1));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rejects_discount_above_cart_subtotal_without_persisting_or_auditing()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);

            Assert.Throws<InvalidOperationException>(() => service.Save([Line(1, 5, 2)], 2001));

            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rejects_cart_subtotal_overflow_without_persisting_or_auditing()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            var line = new CartLine
            {
                Variant = new ProductVariant(TestVariantId(99), TestProductId(199), "کالای آزمون",
                    "BAR-OVERFLOW", "XL", "مشکی", long.MaxValue, int.MaxValue),
                Quantity = int.MaxValue
            };

            Assert.Throws<InvalidOperationException>(() => service.Save([line], 0));

            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rejects_blank_existing_id_without_writes()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            Assert.Throws<ArgumentException>(() => service.Save([Line(1, 5, 1)], 0, "   "));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rolls_back_new_cart_when_audit_insert_fails()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            Execute(database, """
                CREATE TRIGGER reject_cart_saved_audit
                BEFORE INSERT ON audit_log
                WHEN NEW.action='cart.saved'
                BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END;
                """);
            var service = new OpenCartService(database);
            Assert.Throws<SqliteException>(() => service.Save([Line(1, 5, 1)], 0));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rolls_back_update_and_preserves_existing_cart_when_audit_fails()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            SeedVariant(database, 2, 102, 8);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 2)], 125, "cart-update-rollback");
            Execute(database, """
                CREATE TRIGGER reject_cart_saved_audit
                BEFORE INSERT ON audit_log
                WHEN NEW.action='cart.saved'
                BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END;
                """);

            Assert.Throws<SqliteException>(() => service.Save([Line(2, 8, 4)], 450, id));

            var restored = Assert.IsType<(string Id, List<CartLine> Lines, long Discount)>(service.Load(id));
            Assert.Equal(TestVariantId(1), restored.Lines.Single().Variant.Id);
            Assert.Equal(2, restored.Lines.Single().Quantity);
            Assert.Equal(125, restored.Discount);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved' AND entity_id=$id", ("$id", id)));
        });
    }

    [Fact]
    public void Concurrent_delete_requests_for_same_open_cart_create_exactly_one_resume_audit()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 1)], 0);

            var firstDelete = Task.Run(() => service.Delete(id));
            var secondDelete = Task.Run(() => service.Delete(id));
            Task.WaitAll(firstDelete, secondDelete);

            Assert.Null(service.Load(id));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM open_carts WHERE id=$id", ("$id", id)));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.resumed' AND entity_type='open_cart' AND entity_id=$id", ("$id", id)));
        });
    }

    [Fact]
    public void Delete_rejects_blank_id_without_audit()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            Assert.Throws<ArgumentException>(() => service.Delete(" "));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.resumed'"));
        });
    }

    [Fact]
    public void Delete_missing_cart_does_not_create_resume_audit()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            service.Delete("missing-cart");
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.resumed'"));
        });
    }

    [Fact]
    public void Delete_same_cart_twice_records_only_one_resume_audit()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 1)], 0);
            service.Delete(id);
            service.Delete(id);
            Assert.Null(service.Load(id));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.resumed' AND entity_id=$id", ("$id", id)));
        });
    }

    [Fact]
    public void Delete_rolls_back_cart_removal_when_audit_insert_fails()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 1)], 0);
            Execute(database, """
                CREATE TRIGGER reject_cart_resumed_audit
                BEFORE INSERT ON audit_log
                WHEN NEW.action='cart.resumed'
                BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END;
                """);

            Assert.Throws<SqliteException>(() => service.Delete(id));

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM open_carts WHERE id=$id", ("$id", id)));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.resumed' AND entity_id=$id", ("$id", id)));
        });
    }

    [Fact]
    public void Load_uses_current_product_name_and_variant_sale_price()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            var id = service.Save([Line(1, 5, 1)], 0);
            Execute(database, $"UPDATE products SET name='نام به‌روزشده' WHERE id={TestProductId(101)}");
            Execute(database, $"UPDATE variants SET sale_price_toman=2450 WHERE id={TestVariantId(1)}");

            var loaded = Assert.IsType<(string Id, List<CartLine> Lines, long Discount)>(service.Load(id));
            var line = Assert.Single(loaded.Lines);
            Assert.Equal("نام به‌روزشده", line.Variant.Name);
            Assert.Equal(2450, line.Variant.SalePriceToman);
        });
    }

    [Fact]
    public void Save_rejects_null_line_without_writes()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            Assert.Throws<ArgumentException>(() => service.Save([null!], 0));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rejects_null_variant_without_writes()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            var line = new CartLine { Variant = null! };
            Assert.Throws<ArgumentException>(() => service.Save([line], 0));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rejects_nonpositive_variant_id_without_writes()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            var line = new CartLine { Variant = new ProductVariant(0, TestProductId(101), "محصول", "BAR-INVALID", "M", "مشکی", 1000, 5) };
            Assert.Throws<ArgumentException>(() => service.Save([line], 0));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rejects_nonpositive_product_id_without_writes()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            var line = new CartLine { Variant = new ProductVariant(TestVariantId(1), 0, "محصول", "BAR-INVALID", "M", "مشکی", 1000, 5) };
            Assert.Throws<ArgumentException>(() => service.Save([line], 0));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Save_rejects_duplicate_variant_lines_without_writes()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            var service = new OpenCartService(database);
            Assert.Throws<ArgumentException>(() => service.Save([Line(1, 5, 1), Line(1, 5, 2)], 0));
            Assert.Empty(service.ListOpen());
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='cart.saved'"));
        });
    }

    [Fact]
    public void Load_rejects_null_id()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            Assert.Throws<ArgumentException>(() => service.Load(null!));
        });
    }

    [Fact]
    public void Load_rejects_blank_id()
    {
        WithDatabase(database =>
        {
            var service = new OpenCartService(database);
            Assert.Throws<ArgumentException>(() => service.Load("   "));
        });
    }

    [Fact]
    public void Load_skips_nonpositive_saved_quantities()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            InsertOpenCart(database, "cart-invalid-quantities",
                $"[{{\"VariantId\":{TestVariantId(1)},\"Quantity\":0}},{{\"VariantId\":{TestVariantId(1)},\"Quantity\":-2}}]", 0);

            var loaded = new OpenCartService(database).Load("cart-invalid-quantities");

            Assert.NotNull(loaded);
            Assert.Empty(loaded.Value.Lines);
        });
    }

    [Fact]
    public void Load_skips_nonpositive_saved_variant_ids()
    {
        WithDatabase(database =>
        {
            SeedVariant(database, 1, 101, 5);
            InsertOpenCart(database, "cart-invalid-variant-ids",
                "[{\"VariantId\":0,\"Quantity\":1},{\"VariantId\":-1,\"Quantity\":2}]", 0);

            var loaded = new OpenCartService(database).Load("cart-invalid-variant-ids");

            Assert.NotNull(loaded);
            Assert.Empty(loaded.Value.Lines);
        });
    }

    [Fact]
    public void Load_malformed_json_preserves_open_cart_record()
    {
        WithDatabase(database =>
        {
            InsertOpenCart(database, "cart-malformed-json", "{not-json", 0);
            var service = new OpenCartService(database);

            Assert.Throws<System.Text.Json.JsonException>(() => service.Load("cart-malformed-json"));

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM open_carts WHERE id=$id", ("$id", "cart-malformed-json")));
        });
    }

    private static CartLine Line(long variantId, int stock, int quantity) => new()
    {
        Variant = new ProductVariant(TestVariantId(variantId), TestProductId(100 + variantId), $"محصول {variantId}", $"BAR-{TestVariantId(variantId)}", "M", "مشکی", 1000, stock),
        Quantity = quantity
    };

    private static void SeedVariant(PosDatabase database, long variantId, long productId, int stock)
    {
        variantId = TestVariantId(variantId);
        productId = TestProductId(productId);
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var product = db.CreateCommand();
        product.Transaction = tx;
        product.CommandText = "INSERT INTO products(id,name) VALUES($id,$name)";
        product.Parameters.AddWithValue("$id", productId);
        product.Parameters.AddWithValue("$name", $"محصول {productId}");
        product.ExecuteNonQuery();

        using var variant = db.CreateCommand();
        variant.Transaction = tx;
        variant.CommandText = "INSERT INTO variants(id,product_id,barcode,size,color,sale_price_toman,stock_quantity) VALUES($id,$product,'BAR-' || $id,'M','مشکی',1000,$stock)";
        variant.Parameters.AddWithValue("$id", variantId);
        variant.Parameters.AddWithValue("$product", productId);
        variant.Parameters.AddWithValue("$stock", stock);
        variant.ExecuteNonQuery();
        tx.Commit();
    }

    private static void InsertOpenCart(PosDatabase database, string id, string json, long discount)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO open_carts(id,label,cart_json,discount_toman) VALUES($id,'فاکتور آزمون',$json,$discount)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.Parameters.AddWithValue("$discount", discount);
        cmd.ExecuteNonQuery();
    }

    private static void Execute(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(PosDatabase database, string sql, params (string Name, object Value)[] parameters)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string Text(PosDatabase database, string sql, params (string Name, object Value)[] parameters)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    private static IReadOnlyList<string> TableColumns(PosDatabase database, string table)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read()) columns.Add(reader.GetString(1));
        return columns;
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-open-cart-{Guid.NewGuid():N}.db");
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
}
