namespace TiyaPos.Services;

/// <summary>
/// Validates seller-attested card receipt data during recovery. The seller's
/// attestation is never represented as electronic terminal/provider approval.
/// </summary>
public static class SalesRecoveryManualPaymentPolicy
{
    // Kept as a compatibility policy hook: manager approval is no longer a prerequisite.
    // Recovered invoices are instead permanently tagged and manager-visible in reports.
    public static bool RequiresManagerReviewAfterRecovery(bool hasPendingManualPayment) => false;

    public static bool IsValid(long? amountToman, string? reference)
    {
        if (amountToman is null or <= 0 || string.IsNullOrWhiteSpace(reference))
            return false;

        var normalized = reference.Trim();
        return normalized.Length is >= 4 and <= 64 &&
            normalized.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');
    }
}
