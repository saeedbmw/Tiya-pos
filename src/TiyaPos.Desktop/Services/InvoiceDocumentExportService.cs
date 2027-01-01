using System.Globalization;
using System.Net;

namespace TiyaPos.Services;

public static class InvoiceDocumentExportService
{
    public static string BuildHtml(ReceiptDocument receipt, string createdAtDisplay, string createdBy,
        bool isCancelled, string? cancellationReason)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
        static string Money(long value) => value.ToString("N0", CultureInfo.GetCultureInfo("fa-IR"));

        var rows = string.Join(Environment.NewLine, receipt.Items.Select(item =>
            "<tr><td>" + E(item.Name) + "</td><td>" + E(item.Size) + "</td><td>" + E(item.Color) +
            "</td><td>" + E(item.Barcode) + "</td><td>" + item.Quantity.ToString(CultureInfo.InvariantCulture) +
            "</td><td>" + Money(item.UnitPriceToman) + "</td><td>" + Money(item.LineTotalToman) + "</td></tr>"));
        var payments = receipt.Payments.Count == 0
            ? "<p>روش‌های پرداخت: ثبت نشده</p>"
            : "<p>روش‌های پرداخت: " + string.Join(" | ", receipt.Payments.Select(p =>
                E(p.Method) + ": " + Money(p.AmountToman) + " تومان")) + "</p>";
        var cancellation = isCancelled
            ? "<p class=\"cancelled\">وضعیت: لغوشده — دلیل لغو: " + E(cancellationReason) + "</p>"
            : "<p>وضعیت: فعال</p>";

        const string template = """
            <!doctype html>
            <html lang="fa" dir="rtl">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>فاکتور __INVOICE__</title>
              <style>
                body{font-family:Tahoma,Arial,sans-serif;color:#28313d;margin:28px;direction:rtl}
                header{background:#a23b65;color:white;padding:18px;border-radius:12px;text-align:center}
                table{width:100%;border-collapse:collapse;margin-top:22px}
                th,td{border:1px solid #e5e8ed;padding:9px;text-align:right}
                th{background:#f1f3f6}
                .totals{margin-top:20px;padding:14px;background:#f8f5f7;border-radius:9px;font-weight:bold}
                .meta{margin-top:14px;color:#475467;line-height:2}
                .cancelled{color:#b42318;font-weight:bold}
                @media print{body{margin:12mm}header{print-color-adjust:exact;-webkit-print-color-adjust:exact}tr{break-inside:avoid}}
              </style>
            </head>
            <body>
              <header><h1>__STORE__</h1><h2>فاکتور شماره __INVOICE_HEADING__</h2></header>
              <section class="meta">
                <p>تاریخ ثبت: __DATE__ | ثبت‌کننده: __ACTOR__</p>
                <p>مشتری: __CUSTOMER__ | موبایل: __MOBILE__</p>
                __CANCELLATION__
              </section>
              <table>
                <thead><tr><th>کالا</th><th>سایز</th><th>رنگ</th><th>بارکد</th><th>تعداد</th><th>قیمت واحد (تومان)</th><th>جمع (تومان)</th></tr></thead>
                <tbody>__ROWS__</tbody>
              </table>
              <section class="totals">
                <p>جمع کالاها: __SUBTOTAL__ تومان</p>
                <p>تخفیف: __DISCOUNT__ تومان</p>
                <p>مبلغ نهایی: __TOTAL__ تومان</p>
              </section>
              __PAYMENTS__
            </body>
            </html>
            """;

        return template
            .Replace("__INVOICE__", E(receipt.InvoiceNumber), StringComparison.Ordinal)
            .Replace("__INVOICE_HEADING__", E(receipt.InvoiceNumber), StringComparison.Ordinal)
            .Replace("__STORE__", E(receipt.StoreName), StringComparison.Ordinal)
            .Replace("__DATE__", E(createdAtDisplay), StringComparison.Ordinal)
            .Replace("__ACTOR__", E(createdBy), StringComparison.Ordinal)
            .Replace("__CUSTOMER__", E(receipt.CustomerName ?? "مشتری ثبت‌نشده"), StringComparison.Ordinal)
            .Replace("__MOBILE__", E(receipt.CustomerMobile ?? "—"), StringComparison.Ordinal)
            .Replace("__CANCELLATION__", cancellation, StringComparison.Ordinal)
            .Replace("__ROWS__", rows, StringComparison.Ordinal)
            .Replace("__SUBTOTAL__", Money(receipt.SubtotalToman), StringComparison.Ordinal)
            .Replace("__DISCOUNT__", Money(receipt.DiscountToman), StringComparison.Ordinal)
            .Replace("__TOTAL__", Money(receipt.TotalToman), StringComparison.Ordinal)
            .Replace("__PAYMENTS__", payments, StringComparison.Ordinal);
    }
}
