namespace TiyaPos.Services;

/// <summary>
/// Keeps the original amount intact when a manual card payment was already attested.
/// Ordinary, unpaid cart recovery retains its historical safe clamping behavior.
/// </summary>
public static class SalesRecoveryDiscountPolicy
{
    public static long Restore(long savedDiscountToman, long subtotalToman, bool pendingManualPayment)
    {
        if (subtotalToman < 0)
            throw new InvalidOperationException("Recovered invoice subtotal is invalid.");

        if (pendingManualPayment)
        {
            if (savedDiscountToman < 0 || savedDiscountToman > subtotalToman)
                throw new InvalidOperationException("Saved discount is inconsistent with the paid invoice subtotal.");
            return savedDiscountToman;
        }

        return Math.Max(0, Math.Min(savedDiscountToman, subtotalToman));
    }
}
