namespace TiyaPos.Services;

/// <summary>Authenticated, reasoned context for a sale committed from a recovered cart.</summary>
public sealed record SaleRecoveryContext(
    long ActorUserId,
    string ActorUsername,
    string ActorRole,
    string SourceType,
    string SourceId,
    string Reason,
    bool RequiresManagerPaymentApproval = false);
