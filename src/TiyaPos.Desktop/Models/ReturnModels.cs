namespace TiyaPos.Models;

public sealed record ReturnableSale(long SaleId, string InvoiceNumber, long CustomerId, string CustomerName, long TotalToman, DateTime CreatedAt, bool IsCreditInvoice = false, long OutstandingDebtToman = 0);
public sealed class ReturnableLine
{
    public long SaleLineId { get; init; }
    public long VariantId { get; init; }
    public string ProductName { get; init; } = "";
    public string Barcode { get; init; } = "";
    public string? Size { get; init; }
    public string? Color { get; init; }
    public int SoldQuantity { get; init; }
    public int AlreadyReturned { get; init; }
    public int ReturnQuantity { get; set; }
    public long UnitValueToman { get; init; }
    public bool Restock { get; set; } = true;
    public int RemainingQuantity => SoldQuantity - AlreadyReturned;
    public long ReturnValueToman => UnitValueToman * ReturnQuantity;
    public string VariantLabel => $"{Color} / {Size} | {Barcode}";
}
public sealed record ExchangeLine(long VariantId, string ProductName, string Barcode, string? Size, string? Color, int Quantity, long UnitPriceToman)
{
    public long TotalToman => Quantity * UnitPriceToman;
}
public sealed record ReturnResult(long ReturnId, long ReturnedValueToman, long ExchangeValueToman, long DifferenceToman, string Direction, long DebtAppliedToman = 0, long ExcessToman = 0, string? ExcessMethod = null);
