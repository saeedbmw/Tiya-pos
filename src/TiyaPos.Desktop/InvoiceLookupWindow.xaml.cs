using System.Diagnostics;
using System.Windows;
using TiyaPos.Services;

namespace TiyaPos;

public partial class InvoiceLookupWindow : Window
{
    private readonly InvoicePdfService _service;
    public InvoiceLookupWindow(InvoicePdfService service)
    {
        InitializeComponent();
        _service = service;
        InvoiceNumberBox.Focus();
    }

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = _service.GeneratePdf(InvoiceNumberBox.Text.Trim());
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            StatusText.Text = $"فایل فاکتور ساخته و باز شد: {path}";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            MessageBox.Show(ex.Message, "ساخت PDF ناموفق", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}