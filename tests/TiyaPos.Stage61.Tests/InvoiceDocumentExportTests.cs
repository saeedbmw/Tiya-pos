using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class InvoiceDocumentExportTests
{
    private static ReceiptDocument Sample() => new(
        "بوتیک وحید", "فاکتور فروش", "INV-1001", "2027-01-01T10:00:00",
        250000, 25000, 225000, "مشتری نمونه", "09120000000",
        [new ReceiptItem("پیراهن <آبی>", "۱۰", "آبی", "BC-01", 2, 125000, 250000)],
        [new ReceiptPayment("کارتخوان", 225000)]);

    [Fact]
    public void BuildHtml_contains_invoice_snapshot_and_totals()
    {
        var html = InvoiceDocumentExportService.BuildHtml(Sample(), "۱۴۰۵/۱۰/۱۱", "manager", false, null);

        Assert.Contains("INV-1001", html);
        Assert.Contains("بوتیک وحید", html);
        Assert.Contains("مبلغ نهایی", html);
        Assert.Contains("۲۲۵٬۰۰۰", html);
        Assert.Contains("کارتخوان", html);
        Assert.Contains("۱۴۰۵/۱۰/۱۱", html);
        Assert.Contains("dir=\"rtl\"", html);
    }

    [Fact]
    public void BuildHtml_html_encodes_invoice_values()
    {
        var html = InvoiceDocumentExportService.BuildHtml(Sample(), "date", "manager<script>", false, null);

        Assert.Contains("پیراهن &lt;آبی&gt;", html);
        Assert.Contains("manager&lt;script&gt;", html);
        Assert.DoesNotContain("manager<script>", html);
    }

    [Fact]
    public void BuildHtml_preserves_cancelled_status_and_reason()
    {
        var html = InvoiceDocumentExportService.BuildHtml(Sample(), "date", "manager", true, "درخواست مشتری");

        Assert.Contains("لغوشده", html);
        Assert.Contains("درخواست مشتری", html);
        Assert.Contains("class=\"cancelled\"", html);
    }

    [Fact]
    public void BuildHtml_handles_invoice_without_items_or_payments()
    {
        var empty = Sample() with { Items = [], Payments = [] };

        var html = InvoiceDocumentExportService.BuildHtml(empty, "date", "manager", false, null);

        Assert.Contains("روش‌های پرداخت: ثبت نشده", html);
        Assert.Contains("<tbody></tbody>", html);
    }
}
