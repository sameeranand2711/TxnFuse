namespace TxnFuse;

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

/// <summary>Describes the application delegate outcome independently of database outcome.</summary>
public enum TransactionOperationStatus
{
    /// <summary>The application delegate succeeded.</summary>
    Succeeded,
    /// <summary>The application delegate failed.</summary>
    Failed,
    /// <summary>The application operation was cancelled.</summary>
    Cancelled
}

/// <summary>Identifies which layer is responsible for a transaction resource.</summary>
public enum TransactionOwnership
{
    /// <summary>TxnFuse acquired and is responsible for the resource.</summary>
    Coordinator,
    /// <summary>The consuming caller remains responsible for the resource.</summary>
    Caller
}

/// <summary>Identifies the stage at which a transaction operation failed.</summary>
public enum TransactionFailureStage
{
    /// <summary>No failure stage was recorded.</summary>
    None,
    /// <summary>Acquiring a new connection failed.</summary>
    ConnectionAcquisition,
    /// <summary>Opening a connection failed.</summary>
    ConnectionOpen,
    /// <summary>Starting a database transaction failed.</summary>
    TransactionBegin,
    /// <summary>Executing a participant delegate failed.</summary>
    ParticipantExecution,
    /// <summary>Pre-commit work failed.</summary>
    BeforeCommit,
    /// <summary>Committing the authoritative transaction failed.</summary>
    Commit,
    /// <summary>Pre-rollback observer work failed.</summary>
    BeforeRollback,
    /// <summary>Rolling back the authoritative transaction failed.</summary>
    Rollback,
    /// <summary>Releasing transaction resources failed.</summary>
    Cleanup,
    /// <summary>Lifecycle notification failed.</summary>
    Notification,
    /// <summary>Creating or recovering a savepoint failed.</summary>
    Savepoint,
    /// <summary>Waiting between explicitly authorized attempts failed or was cancelled.</summary>
    RetryDelay
}

/// <summary>Classifies provider failures without assuming that every commit error rolled back.</summary>
public enum TransactionFailureKind
{
    /// <summary>The provider-specific result is not known.</summary>
    Unknown,
    /// <summary>The provider classifies the operation failure as transient.</summary>
    Transient,
    /// <summary>The provider classifies the operation failure as permanent.</summary>
    Permanent,
    /// <summary>The provider guarantees that the failed commit did not commit.</summary>
    DefinitiveNonCommit
}
