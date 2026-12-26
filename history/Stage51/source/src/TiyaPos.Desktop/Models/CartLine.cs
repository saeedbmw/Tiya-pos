using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TiyaPos.Models;

public sealed class CartLine : INotifyPropertyChanged
{
    private int _quantity = 1;
    public required ProductVariant Variant { get; init; }
    public string Name => Variant.Name;
    public string VariantLabel => Variant.VariantLabel;
    public long UnitPrice => Variant.SalePriceToman;
    public int AvailableStock => Variant.StockQuantity;
    public int Quantity
    {
        get => _quantity;
        set { _quantity = Math.Clamp(value, 1, Math.Max(1, AvailableStock)); OnPropertyChanged(); OnPropertyChanged(nameof(LineTotal)); }
    }
    public long LineTotal => UnitPrice * Quantity;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
