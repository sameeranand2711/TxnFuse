using TxnFuse.Abstractions.Enums;
namespace TxnFuse.Abstractions.Models;

/// <summary>Reports application status and authoritative database outcome separately.</summary>
public sealed record TransactionResult<T>(
    TransactionIdentity Identity,
    TransactionOperationStatus OperationStatus,
    TransactionOutcome DatabaseOutcome,
    T? Value,
    Exception? Exception,
    TransactionFailureStage FailureStage,
    TransactionFailureKind FailureKind,
    bool IsRollbackOnly,
    TimeSpan Elapsed,
    IReadOnlyList<Exception> NotificationErrors,
    IReadOnlyList<Exception> CleanupErrors)
{
    /// <summary>Whether the delegate succeeded and the authoritative transaction committed.</summary>
    public bool IsCommitted => OperationStatus == TransactionOperationStatus.Succeeded
        && DatabaseOutcome == TransactionOutcome.Committed;
}
