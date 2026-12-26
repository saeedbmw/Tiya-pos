namespace TiyaPos.Services;

/// <summary>
/// Validates durable operator-attested card payment data before recovery can
/// be treated as a completed manual payment.
/// </summary>
public static class SalesRecoveryManualPaymentPolicy
{
    public static bool RequiresManagerReviewAfterRecovery(bool hasPendingManualPayment) =>
        hasPendingManualPayment;

    public static bool IsValid(long? amountToman, string? reference)
    {
        if (amountToman is null or <= 0 || string.IsNullOrWhiteSpace(reference))
            return false;

        var normalized = reference.Trim();
        return normalized.Length is >= 4 and <= 64 &&
            normalized.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');
    }
}
