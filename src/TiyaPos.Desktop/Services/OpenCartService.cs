using System.Text.Json;
using Microsoft.Data.Sqlite;
using TiyaPos.Models;

namespace TiyaPos.Services;

public sealed class OpenCartService(PosDatabase database)
{
    private sealed record SavedLine(long VariantId, int Quantity);
    public sealed record OpenCartSummary(string Id, string Label, int LineCount, long DiscountToman, string UpdatedAt, string? InvoiceNumber, string? OperationKey);

    public List<OpenCartSummary> ListOpen()
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,label,cart_json,discount_toman,updated_at,invoice_number,operation_key FROM open_carts ORDER BY updated_at DESC";
        using var reader = cmd.ExecuteReader(); var result = new List<OpenCartSummary>();
        while (reader.Read())
        {
            var saved = JsonSerializer.Deserialize<List<SavedLine>>(reader.GetString(2)) ?? [];
            result.Add(new OpenCartSummary(reader.GetString(0), reader.GetString(1), saved.Count, reader.GetInt64(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return result;
    }

    public string Save(IReadOnlyCollection<CartLine> lines, long discountToman, string? existingId = null, long? customerId = null, string? invoiceNumber = null, string? operationKey = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count == 0) throw new InvalidOperationException("سبد خالی را نمی‌توان به‌عنوان فاکتور باز ذخیره کرد.");
        if (discountToman < 0) throw new ArgumentOutOfRangeException(nameof(discountToman), "تخفیف نمی‌تواند منفی باشد.");
        long subtotal = 0;
        foreach (var line in lines)
        {
            if (line is null || line.Variant is null)
                throw new ArgumentException("هر ردیف سبد باید محصول مشخص داشته باشد.", nameof(lines));
            if (line.Variant.SalePriceToman < 0)
                throw new InvalidOperationException("قیمت کالا نمی‌تواند منفی باشد.");
            try { subtotal = checked(subtotal + checked(line.Variant.SalePriceToman * (long)line.Quantity)); }
            catch (OverflowException ex) { throw new InvalidOperationException("جمع مبلغ سبد از محدوده عددی قابل پشتیبانی بیشتر است.", ex); }
        }
        if (discountToman > subtotal)
            throw new InvalidOperationException("تخفیف نمی‌تواند از جمع مبلغ اقلام سبد بیشتر باشد.");
        if (existingId is not null && string.IsNullOrWhiteSpace(existingId))
            throw new ArgumentException("شناسه سبد باز نمی‌تواند خالی باشد.", nameof(existingId));
        var savedLines = new List<SavedLine>(lines.Count);
        var variantIds = new HashSet<long>();
        foreach (var line in lines)
        {
            if (line is null || line.Variant is null)
                throw new ArgumentException("هر ردیف سبد باید محصول مشخص داشته باشد.", nameof(lines));
            if (line.Variant.Id <= 0 || line.Variant.ProductId <= 0)
                throw new ArgumentException("شناسه محصول و تنوع باید معتبر باشد.", nameof(lines));
            if (line.Quantity <= 0)
                throw new ArgumentException("تعداد هر ردیف باید بیشتر از صفر باشد.", nameof(lines));
            if (!variantIds.Add(line.Variant.Id))
                throw new ArgumentException("هر تنوع محصول فقط باید یک‌بار در سبد ثبت شود.", nameof(lines));
            savedLines.Add(new SavedLine(line.Variant.Id, line.Quantity));
        }
        if (customerId is <= 0) throw new ArgumentOutOfRangeException(nameof(customerId), "شناسه مشتری باید معتبر باشد.");
        var id = existingId ?? Guid.NewGuid().ToString("N");
        var json = JsonSerializer.Serialize(savedLines);
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        if (customerId is not null)
        {
            using var customer = db.CreateCommand(); customer.Transaction = tx;
            customer.CommandText = "SELECT COUNT(*) FROM customers WHERE id=$id AND is_active=1";
            customer.Parameters.AddWithValue("$id", customerId.Value);
            if (Convert.ToInt64(customer.ExecuteScalar()) != 1)
                throw new InvalidOperationException("مشتری انتخاب‌شده معتبر یا فعال نیست.");
        }
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO open_carts(id,label,cart_json,discount_toman,customer_id,updated_at,invoice_number,operation_key) VALUES($id,$label,$json,$discount,$customer,CURRENT_TIMESTAMP,$invoice,$operation) ON CONFLICT(id) DO UPDATE SET cart_json=excluded.cart_json,discount_toman=excluded.discount_toman,customer_id=excluded.customer_id,updated_at=CURRENT_TIMESTAMP,invoice_number=excluded.invoice_number,operation_key=excluded.operation_key";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$label", $"فاکتور باز {DateTime.Now:HH:mm}");
        cmd.Parameters.AddWithValue("$json", json); cmd.Parameters.AddWithValue("$discount", discountToman); cmd.Parameters.AddWithValue("$customer", (object?)customerId ?? DBNull.Value); cmd.Parameters.AddWithValue("$invoice", (object?)invoiceNumber ?? DBNull.Value); cmd.Parameters.AddWithValue("$operation", (object?)operationKey ?? DBNull.Value); cmd.ExecuteNonQuery();
        using var audit = db.CreateCommand(); audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES('local-operator','cart.saved','open_cart',$id,$details)";
        audit.Parameters.AddWithValue("$id", id); audit.Parameters.AddWithValue("$details", "{\"lineCount\":" + lines.Count + "}"); audit.ExecuteNonQuery();
        tx.Commit(); return id;
    }

    public (string Id, List<CartLine> Lines, long Discount)? LoadLatest()
    {
        var latest = ListOpen().FirstOrDefault();
        return latest is null ? null : Load(latest.Id);
    }

    public (string Id, List<CartLine> Lines, long Discount)? Load(string id)
    {
        var detailed = LoadWithCustomer(id);
        return detailed is null ? null : (detailed.Value.Id, detailed.Value.Lines, detailed.Value.Discount);
    }

    public (string Id, List<CartLine> Lines, long Discount, long? CustomerId)? LoadWithCustomer(string id)
    {
        var detailed = LoadWithInvoiceDetails(id);
        return detailed is null ? null : (detailed.Value.Id, detailed.Value.Lines, detailed.Value.Discount, detailed.Value.CustomerId);
    }

    public (string Id, List<CartLine> Lines, long Discount, long? CustomerId, string? InvoiceNumber, string? OperationKey)? LoadWithInvoiceDetails(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("شناسه سبد باز الزامی است.", nameof(id));
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,cart_json,discount_toman,customer_id,invoice_number,operation_key FROM open_carts WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader(); if (!reader.Read()) return null;
        var savedId = reader.GetString(0); var saved = JsonSerializer.Deserialize<List<SavedLine>>(reader.GetString(1)) ?? [];
        var discount = reader.GetInt64(2); var customerId = reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3);
        var invoiceNumber = reader.IsDBNull(4) ? null : reader.GetString(4); var operationKey = reader.IsDBNull(5) ? null : reader.GetString(5); reader.Close();
        var lines = new List<CartLine>();
        foreach (var item in saved)
        {
            if (item is null || item.VariantId <= 0 || item.Quantity <= 0) continue;
            using var find = db.CreateCommand();
            find.CommandText = "SELECT v.id,p.id,p.name,v.barcode,v.size,v.color,v.sale_price_toman,v.stock_quantity FROM variants v JOIN products p ON p.id=v.product_id WHERE v.id=$id AND v.is_active=1 AND p.is_active=1";
            find.Parameters.AddWithValue("$id", item.VariantId);
            using var r = find.ExecuteReader(); if (!r.Read()) continue;
            var variant = new ProductVariant(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(6), r.GetInt32(7));
            if (variant.StockQuantity > 0) lines.Add(new CartLine { Variant = variant, Quantity = Math.Min(item.Quantity, variant.StockQuantity) });
        }
        return (savedId, lines, discount, customerId, invoiceNumber, operationKey);
    }

    public void Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("شناسه سبد باز الزامی است.", nameof(id));
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "DELETE FROM open_carts WHERE id=$id"; cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteNonQuery() == 0) { tx.Rollback(); return; }
        using var audit = db.CreateCommand(); audit.Transaction = tx; audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id) VALUES('local-operator','cart.resumed','open_cart',$id)"; audit.Parameters.AddWithValue("$id", id); audit.ExecuteNonQuery();
        tx.Commit();
    }
}
