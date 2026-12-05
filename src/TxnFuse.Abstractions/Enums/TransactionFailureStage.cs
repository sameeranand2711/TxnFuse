namespace TxnFuse.Abstractions.Enums;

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
