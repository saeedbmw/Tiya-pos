namespace TiyaPos.Services;

// Internal boundary for a future authenticated terminal adapter.
// The adapter must independently verify provider evidence before calling this gate.
// This type does not itself authenticate a terminal or persist evidence.
internal sealed record VerifiedCardApproval(string OperationKey, long AmountToman, string ProviderTransactionId);

internal static class VerifiedCardSaleGate
{
    // SQLite NOCASE folds ASCII only. Reject non-ASCII/control characters and
    // surrounding whitespace rather than silently normalizing provider evidence.
    private static bool IsValidProviderId(string? id) =>
        id is { Length: > 0 and <= 128 } && id.All(c => c >= '!' && c <= '~');

    internal static string Commit(string operationKey, long amountToman, VerifiedCardApproval? approval, Func<string> commitSale)
    {
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128)
            throw new InvalidOperationException("Invalid sale operation key.");
        if (amountToman <= 0)
            throw new InvalidOperationException("Card amount must be positive.");
        if (approval is null ||
            !StringComparer.Ordinal.Equals(operationKey, approval.OperationKey) ||
            approval.AmountToman != amountToman ||
            !IsValidProviderId(approval.ProviderTransactionId))
            throw new InvalidOperationException("Verified card approval is required.");
        ArgumentNullException.ThrowIfNull(commitSale);
        return commitSale();
    }
}
