using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Globalization;

namespace TiyaPos.Services;

public sealed record InvoiceLineDocument(string Name, string Barcode, string Size, string Color,
    int Quantity, long UnitPriceToman, long LineTotalToman);
public sealed record InvoicePaymentDocument(string Method, long AmountToman);
public sealed record InvoiceDocument(string StoreName, string ReceiptTitle, string InvoiceNumber,
    DateTime CreatedAt, string CustomerName, string CustomerMobile, long SubtotalToman,
    long DiscountToman, long TotalToman, IReadOnlyList<InvoiceLineDocument> Lines,
    IReadOnlyList<InvoicePaymentDocument> Payments);

/// <summary>Customer-facing Persian invoice PDF. Purchase prices and margins are excluded by design.</summary>
public sealed class InvoicePdfService(PosDatabase database)
{
    private readonly PosDatabase _database = database;

    public InvoiceDocument LoadInvoice(string invoiceNumber)
    {
        invoiceNumber = ValidateInvoiceNumber(invoiceNumber);
        using var db = _database.OpenConnection();
        using var header = db.CreateCommand();
        header.CommandText = """
            SELECT s.invoice_number, s.created_at, s.subtotal_toman, s.discount_toman,
                   s.total_toman, COALESCE(c.full_name,''), COALESCE(c.mobile,''), s.payment_method
            FROM sales s LEFT JOIN customers c ON c.id=s.customer_id
            WHERE s.invoice_number=$invoice
            """;
        header.Parameters.AddWithValue("$invoice", invoiceNumber);
        string number, createdAt, customerName, customerMobile;
        long subtotal, discount, total;
        string paymentHeader;
        using (var reader = header.ExecuteReader())
        {
            if (!reader.Read()) throw new KeyNotFoundException($"فاکتور «{invoiceNumber}» پیدا نشد.");
            number = reader.GetString(0); createdAt = reader.GetString(1);
            subtotal = reader.GetInt64(2); discount = reader.GetInt64(3); total = reader.GetInt64(4);
            customerName = reader.GetString(5); customerMobile = reader.GetString(6);
            paymentHeader = reader.GetString(7);
        }

        var lines = new List<InvoiceLineDocument>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                SELECT product_name_snapshot, barcode_snapshot,
                       COALESCE(size_snapshot,''), COALESCE(color_snapshot,''),
                       quantity, unit_price_toman, line_total_toman
                FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE invoice_number=$invoice)
                ORDER BY id
                """;
            command.Parameters.AddWithValue("$invoice", number);
            using var reader = command.ExecuteReader();
            while (reader.Read()) lines.Add(new InvoiceLineDocument(reader.GetString(0), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetInt64(5), reader.GetInt64(6)));
        }
        if (lines.Count == 0) throw new InvalidDataException("فاکتور ثبت‌شده فاقد ردیف کالا است.");

        var payments = new List<InvoicePaymentDocument>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                SELECT method, amount_toman, provider_key, provider_name
                FROM sale_payments
                WHERE sale_id=(SELECT id FROM sales WHERE invoice_number=$invoice)
                ORDER BY id
                """;
            command.Parameters.AddWithValue("$invoice", number);
            var creditNamesFromHeader = paymentHeader.Split('+', StringSplitOptions.RemoveEmptyEntries)
                .Where(x => x.StartsWith("اعتباری:", StringComparison.Ordinal))
                .Select(x => x["اعتباری:".Length..]).ToArray();
            var creditNameIndex = 0;
            var configuredNames = new StoreSettingsService(_database).Load().CreditPaymentMethods
                .ToDictionary(x => x.Key, x => x.Name, StringComparer.Ordinal);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var method = reader.GetString(0);
                var amount = reader.GetInt64(1);
                var providerKey = reader.IsDBNull(2) ? null : reader.GetString(2);
                var providerName = reader.IsDBNull(3) ? null : reader.GetString(3);
                if (providerKey is not null)
                {
                    var historicName = creditNameIndex < creditNamesFromHeader.Length ? creditNamesFromHeader[creditNameIndex] : null;
                    creditNameIndex++;
                    method = !string.IsNullOrWhiteSpace(providerName) ? providerName :
                        !string.IsNullOrWhiteSpace(historicName) ? historicName :
                        configuredNames.TryGetValue(providerKey, out var configuredName) ? configuredName : providerKey;
                }
                payments.Add(new InvoicePaymentDocument(method, amount));
            }
        }
        if (payments.Count == 0 || payments.Sum(x => x.AmountToman) != total)
            throw new InvalidDataException("اطلاعات روش‌های پرداخت فاکتور ناقص یا ناسازگار است.");

        var created = DateTime.TryParse(createdAt, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var parsed) ? parsed : DateTime.Now;
        var settings = new StoreSettingsService(_database).Load();
        return new InvoiceDocument(settings.StoreName, settings.ReceiptTitle, number, created,
            customerName, customerMobile, subtotal, discount, total, lines, payments);
    }

    public string GeneratePdf(string invoiceNumber, string? outputPath = null)
    {
        var invoice = LoadInvoice(invoiceNumber);
        outputPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "TIYA POS", "Invoices", $"{invoice.InvoiceNumber}.pdf");
        outputPath = Path.GetFullPath(outputPath);
        if (!string.Equals(Path.GetExtension(outputPath), ".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("پسوند فایل خروجی باید PDF باشد.", nameof(outputPath));
        var directory = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("مسیر ذخیره فایل معتبر نیست.", nameof(outputPath));
        Directory.CreateDirectory(directory);

        // Tahoma on supported Windows systems contains Persian glyphs; enable system-font discovery for embedding.
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.UseSystemFonts = true;
        Document.Create(document =>
        {
            document.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(34);
                page.PageColor(Colors.White);
                page.ContentFromRightToLeft();
                page.DefaultTextStyle(x => x.FontFamily("Tahoma").FontSize(10).FontColor(Colors.Grey.Darken4));
                page.Content().Column(column =>
                {
                    column.Spacing(10);
                    column.Item().Row(row =>
                    {
                        row.RelativeItem().AlignRight().Text(invoice.StoreName).FontSize(21).Bold().FontColor("#8C596B");
                        row.ConstantItem(145).AlignLeft().Text(invoice.ReceiptTitle).FontSize(16).Bold();
                    });
                    column.Item().LineHorizontal(1.5f).LineColor("#D8B9C4");
                    column.Item().Row(row =>
                    {
                        row.RelativeItem().Text($"شماره فاکتور: {invoice.InvoiceNumber}").Bold();
                        row.RelativeItem().AlignLeft().Text($"تاریخ: {PersianDate(invoice.CreatedAt)}");
                    });
                    if (!string.IsNullOrWhiteSpace(invoice.CustomerName) || !string.IsNullOrWhiteSpace(invoice.CustomerMobile))
                    {
                        column.Item().Background("#F8F4F5").Padding(9).Column(customer =>
                        {
                            if (!string.IsNullOrWhiteSpace(invoice.CustomerName)) customer.Item().Text($"مشتری: {invoice.CustomerName}");
                            if (!string.IsNullOrWhiteSpace(invoice.CustomerMobile)) customer.Item().Text($"موبایل: {invoice.CustomerMobile}");
                        });
                    }
                    column.Item().Text("اقلام فاکتور").FontSize(12).Bold();
                    column.Item().Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.RelativeColumn(4); columns.RelativeColumn(2); columns.RelativeColumn(1);
                            columns.RelativeColumn(2); columns.RelativeColumn(2);
                        });
                        table.Header(header =>
                        {
                            header.Cell().Element(HeaderCell).Text("شرح کالا");
                            header.Cell().Element(HeaderCell).Text("سایز / رنگ");
                            header.Cell().Element(HeaderCell).AlignCenter().Text("تعداد");
                            header.Cell().Element(HeaderCell).AlignLeft().Text("قیمت واحد");
                            header.Cell().Element(HeaderCell).AlignLeft().Text("مبلغ");
                        });
                        foreach (var line in invoice.Lines)
                        {
                            table.Cell().Element(BodyCell).Column(item =>
                            {
                                item.Item().Text(line.Name).Bold();
                                item.Item().Text($"بارکد: {line.Barcode}").FontSize(8).FontColor(Colors.Grey.Darken1);
                            });
                            table.Cell().Element(BodyCell).Text(VariantText(line));
                            table.Cell().Element(BodyCell).AlignCenter().Text(Number(line.Quantity));
                            table.Cell().Element(BodyCell).AlignLeft().Text(Money(line.UnitPriceToman));
                            table.Cell().Element(BodyCell).AlignLeft().Text(Money(line.LineTotalToman));
                        }
                    });
                    column.Item().PaddingTop(5).AlignLeft().Width(255).Column(totals =>
                    {
                        totals.Item().Row(row => { row.RelativeItem().Text("جمع کالاها"); row.ConstantItem(120).AlignLeft().Text(Money(invoice.SubtotalToman)); });
                        if (invoice.DiscountToman > 0)
                            totals.Item().Row(row => { row.RelativeItem().Text("تخفیف"); row.ConstantItem(120).AlignLeft().Text(Money(invoice.DiscountToman)); });
                        totals.Item().LineHorizontal(1).LineColor(Colors.Grey.Lighten2);
                        totals.Item().Row(row =>
                        {
                            row.RelativeItem().Text("مبلغ قابل پرداخت").Bold().FontSize(12);
                            row.ConstantItem(120).AlignLeft().Text(Money(invoice.TotalToman)).Bold().FontSize(12).FontColor("#8C596B");
                        });
                    });
                    column.Item().Text("روش‌های پرداخت").FontSize(12).Bold();
                    foreach (var payment in invoice.Payments)
                        column.Item().Row(row =>
                        {
                            row.RelativeItem().Text(payment.Method);
                            row.ConstantItem(150).AlignLeft().Text(Money(payment.AmountToman));
                        });
                    column.Item().PaddingTop(12).AlignCenter().Text("از خرید شما سپاسگزاریم").FontSize(11).FontColor("#8C596B").Bold();
                });
                page.Footer().AlignCenter().Text("TIYA POS").FontSize(8).FontColor(Colors.Grey.Darken1);
            });
        }).GeneratePdf(outputPath);

        var info = new FileInfo(outputPath);
        if (!info.Exists || info.Length < 1000) throw new InvalidDataException("فایل PDF تولیدشده خالی یا ناقص است.");
        return outputPath;
    }

    private static IContainer HeaderCell(IContainer container) =>
        container.Background("#F1E7EB").BorderBottom(1).BorderColor("#D8B9C4").PaddingVertical(8).PaddingHorizontal(5);
    private static IContainer BodyCell(IContainer container) =>
        container.BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).PaddingVertical(7).PaddingHorizontal(5);
    private static string VariantText(InvoiceLineDocument line) =>
        string.Join(" / ", new[] { line.Size, line.Color }.Where(x => !string.IsNullOrWhiteSpace(x)));
    private static string Number(long value) => value.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));
    private static string Money(long value) => $"{Number(value)} تومان";
    private static string PersianDate(DateTime value) => value.ToString("yyyy/MM/dd HH:mm", CultureInfo.GetCultureInfo("fa-IR"));

    private static string ValidateInvoiceNumber(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 40 ||
            value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException("شماره فاکتور معتبر نیست.", nameof(value));
        return value.Trim();
    }
}
