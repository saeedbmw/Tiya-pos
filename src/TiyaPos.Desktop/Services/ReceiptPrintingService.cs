using System.Drawing;
using System.Drawing.Printing;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record ReceiptItem(string Name, string? Size, string? Color, string Barcode, int Quantity, long UnitPriceToman, long LineTotalToman);
public sealed record ReceiptPayment(string Method, long AmountToman);
public sealed record ReceiptDocument(string StoreName, string ReceiptTitle, string InvoiceNumber, string CreatedAt,
    long SubtotalToman, long DiscountToman, long TotalToman, string? CustomerName, string? CustomerMobile,
    IReadOnlyList<ReceiptItem> Items, IReadOnlyList<ReceiptPayment> Payments);

/// <summary>Loads immutable sale snapshots and sends a thermal receipt to the configured Windows printer.</summary>
public sealed class ReceiptPrintingService(PosDatabase database)
{
    private readonly PosDatabase _database = database;

    public ReceiptDocument LoadReceipt(string invoiceNumber)
    {
        if (string.IsNullOrWhiteSpace(invoiceNumber) || invoiceNumber.Trim().Length > 80)
            throw new ArgumentException("شماره فاکتور معتبر نیست.", nameof(invoiceNumber));

        var settings = new StoreSettingsService(_database).Load();
        using var db = _database.OpenConnection();
        long saleId;
        string invoice, createdAt;
        long subtotal, discount, total;
        string? customerName, customerMobile;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT s.id,s.invoice_number,s.created_at,s.subtotal_toman,s.discount_toman,s.total_toman,
                       c.full_name,c.mobile
                FROM sales s LEFT JOIN customers c ON c.id=s.customer_id
                WHERE s.invoice_number=$invoice COLLATE NOCASE
                """;
            cmd.Parameters.AddWithValue("$invoice", invoiceNumber.Trim());
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("فاکتور ثبت‌شده‌ای با این شماره پیدا نشد.");
            saleId = reader.GetInt64(0); invoice = reader.GetString(1); createdAt = reader.GetString(2);
            subtotal = reader.GetInt64(3); discount = reader.GetInt64(4); total = reader.GetInt64(5);
            customerName = reader.IsDBNull(6) ? null : reader.GetString(6);
            customerMobile = reader.IsDBNull(7) ? null : reader.GetString(7);
        }

        var items = new List<ReceiptItem>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT product_name_snapshot,size_snapshot,color_snapshot,barcode_snapshot,
                       quantity,unit_price_toman,line_total_toman
                FROM sale_lines WHERE sale_id=$sale ORDER BY id
                """;
            cmd.Parameters.AddWithValue("$sale", saleId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                items.Add(new ReceiptItem(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
                    reader.GetInt64(5), reader.GetInt64(6)));
        }

        var payments = new List<ReceiptPayment>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT method,amount_toman FROM sale_payments WHERE sale_id=$sale ORDER BY id";
            cmd.Parameters.AddWithValue("$sale", saleId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) payments.Add(new ReceiptPayment(reader.GetString(0), reader.GetInt64(1)));
        }

        return new ReceiptDocument(settings.StoreName, settings.ReceiptTitle, invoice, createdAt, subtotal,
            discount, total, customerName, customerMobile, items, payments);
    }

    public void PrintReceipt(string invoiceNumber, string actor)
    {
        if (string.IsNullOrWhiteSpace(actor)) throw new ArgumentException("شناسه کاربر الزامی است.", nameof(actor));
        var settings = new StoreSettingsService(_database).Load();
        if (string.IsNullOrWhiteSpace(settings.ReceiptPrinterName))
            throw new InvalidOperationException("ابتدا مدیر باید چاپگر رسید را در تنظیمات فروشگاه انتخاب کند.");
        var receipt = LoadReceipt(invoiceNumber);
        using var document = new PrintDocument();
        document.PrinterSettings.PrinterName = settings.ReceiptPrinterName;
        if (!document.PrinterSettings.IsValid)
            throw new InvalidOperationException("چاپگر رسید انتخاب‌شده در Windows در دسترس نیست؛ تنظیمات چاپگر را بررسی کنید.");

        var width = NormalizePaperWidth(settings.ReceiptPaperWidthMm);
        var lines = BuildLines(receipt, width);
        document.DefaultPageSettings.PaperSize = new PaperSize($"TIYA-{width}mm", MmToHundredthsInch(width),
            CalculatePaperHeightHundredthsInch(lines.Count));
        document.DefaultPageSettings.Margins = new Margins(8, 8, 8, 8);
        document.OriginAtMargins = true;
        document.PrintController = new StandardPrintController();
        document.PrintPage += (_, e) =>
        {
            var graphics = e.Graphics;
            if (graphics is null)
            {
                e.HasMorePages = false;
                return;
            }
            var bounds = e.MarginBounds;
            using var bodyFont = new Font("Vazirmatn", 8.0f, FontStyle.Regular, GraphicsUnit.Point);
            using var titleFont = new Font("Vazirmatn", 10.0f, FontStyle.Bold, GraphicsUnit.Point);
            using var format = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.DirectionRightToLeft };
            float y = 0;
            foreach (var line in lines)
            {
                var isTitle = line == receipt.ReceiptTitle || line == receipt.StoreName;
                var font = isTitle ? titleFont : bodyFont;
                var lineHeight = isTitle ? 25f : 20f;
                graphics.DrawString(line, font, Brushes.Black, new RectangleF(0, y, bounds.Width, lineHeight), format);
                y += lineHeight;
            }
            e.HasMorePages = false;
        };
        document.Print();

        using var db = _database.OpenConnection();
        using var audit = db.CreateCommand();
        audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'sale.receipt_printed','sale',$invoice,$details)";
        audit.Parameters.AddWithValue("$actor", actor);
        audit.Parameters.AddWithValue("$invoice", receipt.InvoiceNumber);
        audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new { printer = settings.ReceiptPrinterName, paperWidthMm = width }));
        audit.ExecuteNonQuery();
    }

    public static int NormalizePaperWidth(int widthMm) => widthMm is 58 or 80
        ? widthMm
        : throw new ArgumentOutOfRangeException(nameof(widthMm), "عرض کاغذ رسید فقط ۵۸ یا ۸۰ میلی‌متر است.");

    public static int CalculatePaperHeightHundredthsInch(int lineCount)
    {
        if (lineCount < 1 || lineCount > 10000) throw new ArgumentOutOfRangeException(nameof(lineCount));
        return Math.Clamp(160 + (lineCount * 24), 250, 32000);
    }

    public static IReadOnlyList<string> BuildLines(ReceiptDocument receipt, int widthMm)
    {
        var width = NormalizePaperWidth(widthMm) == 58 ? 30 : 42;
        var lines = new List<string> { receipt.StoreName, receipt.ReceiptTitle, new string('-', width),
            $"شماره فاکتور: {receipt.InvoiceNumber}", $"تاریخ: {receipt.CreatedAt}" };
        if (!string.IsNullOrWhiteSpace(receipt.CustomerName)) lines.Add($"مشتری: {receipt.CustomerName}");
        if (!string.IsNullOrWhiteSpace(receipt.CustomerMobile)) lines.Add($"موبایل: {receipt.CustomerMobile}");
        lines.Add(new string('-', width));
        foreach (var item in receipt.Items)
        {
            lines.AddRange(Wrap(item.Name, width));
            var variant = string.Join(" / ", new[] { item.Color, item.Size }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (variant.Length > 0) lines.AddRange(Wrap(variant, width));
            lines.Add($"{item.Quantity} × {Money(item.UnitPriceToman)} = {Money(item.LineTotalToman)}");
        }
        lines.Add(new string('-', width));
        lines.Add($"جمع: {Money(receipt.SubtotalToman)} تومان");
        if (receipt.DiscountToman > 0) lines.Add($"تخفیف: {Money(receipt.DiscountToman)} تومان");
        lines.Add($"قابل پرداخت: {Money(receipt.TotalToman)} تومان");
        foreach (var payment in receipt.Payments) lines.Add($"{payment.Method}: {Money(payment.AmountToman)}");
        lines.Add("با سپاس از خرید شما");
        return lines;
    }

    private static IEnumerable<string> Wrap(string value, int width)
    {
        var text = value.Trim();
        if (text.Length == 0) yield break;
        for (var index = 0; index < text.Length; index += width)
            yield return text.Substring(index, Math.Min(width, text.Length - index));
    }

    private static string Money(long value) => value.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));
    private static int MmToHundredthsInch(int mm) => (int)Math.Round(mm / 25.4d * 100d);
}
