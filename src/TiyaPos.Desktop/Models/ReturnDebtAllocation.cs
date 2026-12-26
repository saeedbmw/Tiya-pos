namespace TiyaPos.Models;

/// <summary>
/// Pure calculation for applying a return value to a customer's outstanding debt.
/// The caller must persist the resulting amounts in the same transaction as the return.
/// </summary>
public sealed record ReturnDebtAllocation(long DebtBeforeToman, long DebtAppliedToman, long ExcessToman)
{
    public static ReturnDebtAllocation Calculate(long returnableToman, long outstandingDebtToman)
    {
        if (returnableToman < 0) throw new ArgumentOutOfRangeException(nameof(returnableToman));
        if (outstandingDebtToman < 0) throw new ArgumentOutOfRangeException(nameof(outstandingDebtToman));

        var debtApplied = Math.Min(returnableToman, outstandingDebtToman);
        return new ReturnDebtAllocation(
            outstandingDebtToman,
            debtApplied,
            checked(returnableToman - debtApplied));
    }
}
