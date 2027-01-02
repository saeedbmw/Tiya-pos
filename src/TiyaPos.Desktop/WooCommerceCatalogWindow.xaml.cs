using System.Net.Http;
using System.Windows;
using TiyaPos.Services;

namespace TiyaPos;

public partial class WooCommerceCatalogWindow : Window
{
    private bool _isLoading;

    public WooCommerceCatalogWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_isLoading) return;
        _isLoading = true;
        RefreshButton.IsEnabled = false;
        StatusText.Text = "در حال اتصال امن و دریافت فهرست محصولات و دسته‌بندی‌ها...";

        try
        {
            var credentials = new WooCommerceCredentialsStore().Load();
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var service = new WooCommerceReadService(httpClient, credentials);

            var categoriesTask = service.GetCategoriesAsync();
            var productsTask = service.GetProductsAsync();
            await Task.WhenAll(categoriesTask, productsTask);

            var categories = await categoriesTask;
            var products = await productsTask;
            var categoryMap = categories.ToDictionary(x => x.Id, x => x.Name);

            CategoriesGrid.ItemsSource = categories.Select(category => new CategoryRow(
                category.Id,
                category.Name,
                category.Slug,
                category.ParentId == 0
                    ? "دسته اصلی"
                    : categoryMap.TryGetValue(category.ParentId, out var parentName)
                        ? parentName
                        : $"شناسه {category.ParentId}",
                category.ProductCount)).ToList();

            ProductsGrid.ItemsSource = products.Select(product => new ProductRow(
                product.Id,
                product.Name,
                product.Sku,
                product.Type,
                product.Status,
                product.RegularPrice,
                product.SalePrice,
                string.Join(", ", product.CategoryIds),
                product.VariationIds.Count)).ToList();

            StatusText.Text = $"دریافت موفق: {products.Count:N0} محصول و {categories.Count:N0} دسته‌بندی | زمان دریافت: {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "دریافت اطلاعات ناموفق بود.";
            MessageBox.Show(ex.Message, "خطا در اتصال به WooCommerce",
                MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK, MessageBoxOptions.RightAlign);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _isLoading = false;
        }
    }

    private sealed record ProductRow(
        long Id, string Name, string Sku, string Type, string Status,
        string RegularPrice, string SalePrice, string Categories, int VariationCount);

    private sealed record CategoryRow(
        long Id, string Name, string Slug, string ParentName, int ProductCount);
}
