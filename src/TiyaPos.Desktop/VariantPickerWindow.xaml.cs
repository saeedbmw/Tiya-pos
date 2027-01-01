using System.Windows;
using TiyaPos.Models;

namespace TiyaPos;

public partial class VariantPickerWindow : Window
{
    public ProductVariant? SelectedVariant { get; private set; }

    public VariantPickerWindow(ProductGroup product)
    {
        InitializeComponent();
        WindowLayoutService.ApplyFixed(this, 720, 640);
        ProductTitle.Text = product.Name;
        VariantsGrid.ItemsSource = product.Variants;
        var firstAvailable = product.Variants.FirstOrDefault(x => x.StockQuantity > 0);
        if (firstAvailable is not null) VariantsGrid.SelectedItem = firstAvailable;
        StatusText.Text = $"{product.Variants.Count} ترکیب ثبت‌شده";
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (VariantsGrid.SelectedItem is not ProductVariant selected)
        {
            StatusText.Text = "ابتدا یک تنوع را انتخاب کنید.";
            return;
        }
        if (selected.StockQuantity < 1)
        {
            StatusText.Text = "این ترکیب موجودی ندارد.";
            return;
        }
        SelectedVariant = selected;
        DialogResult = true;
    }
}
