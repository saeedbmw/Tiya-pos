namespace TiyaPos.Services;

/// <summary>
/// Prevents an empty in-memory cart from deleting recovery evidence for an
/// unfinished or potentially inconsistent manual card payment.
/// </summary>
public static class SalesRecoverySnapshotPolicy
{
    public static bool MustPreserveWhenCartIsEmpty(
        bool hasPendingManualReference,
        bool hasPendingManualAmount,
        bool needsManualReview) =>
        hasPendingManualReference || hasPendingManualAmount || needsManualReview;
}
