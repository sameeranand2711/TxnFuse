namespace TxnFuse.Abstractions.Enums;

/// <summary>Describes the authoritative database transaction outcome.</summary>
public enum TransactionOutcome
{
    /// <summary>No authoritative transaction was established.</summary>
    NotStarted,
    /// <summary>The participant operation completed, but its owner has not reported completion.</summary>
    PendingOwnerCompletion,
    /// <summary>The authoritative transaction is confirmed committed.</summary>
    Committed,
    /// <summary>The authoritative transaction is confirmed rolled back.</summary>
    RolledBack,
    /// <summary>Commit or rollback may have reached the provider but could not be established.</summary>
    Uncertain
}
