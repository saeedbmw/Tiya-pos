namespace TiyaPos.Models;

public sealed record ProductGroup(long ProductId, string Name, IReadOnlyList<ProductVariant> Variants)
{
    public long SalePriceToman => Variants.Count == 0 ? 0 : Variants.Min(x => x.SalePriceToman);
    public int StockQuantity => Variants.Sum(x => x.StockQuantity);
    public string VariantSummary
    {
        get
        {
            var sizes = string.Join("، ", Variants.Select(x => x.Size).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
            var colors = string.Join("، ", Variants.Select(x => x.Color).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
            return $"سایز: {(string.IsNullOrWhiteSpace(sizes) ? "-" : sizes)} | رنگ: {(string.IsNullOrWhiteSpace(colors) ? "-" : colors)}";
        }
    }
    public bool HasSingleVariant => Variants.Count == 1;
}
