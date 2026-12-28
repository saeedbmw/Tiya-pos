namespace TiyaPos.Models;

public sealed record ProductVariant(
    long Id,
    long ProductId,
    string Name,
    string Barcode,
    string? Size,
    string? Color,
    long SalePriceToman,
    int StockQuantity)
{
    public string VariantLabel => string.Join(" / ", new[] { Color, Size }.Where(x => !string.IsNullOrWhiteSpace(x)));
}
