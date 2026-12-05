using TxnFuse.Abstractions.Enums;
namespace TxnFuse.Abstractions.Interfaces;

/// <summary>Owner-cooperation capability for a transaction started outside TxnFuse.</summary>
public interface IExternalTransactionScope : ITransactionContext, IAsyncDisposable
{
    /// <summary>Errors raised by lifecycle observers or transaction-local callbacks.</summary>
    IReadOnlyList<Exception> NotificationErrors { get; }

    /// <summary>Errors raised while releasing adapter-owned resources.</summary>
    IReadOnlyList<Exception> CleanupErrors { get; }

    /// <summary>
    /// Runs pre-commit checks without committing the caller-owned transaction. Successful
    /// preparation freezes coordinated participant work; repeated calls are idempotent no-ops.
    /// </summary>
    ValueTask PrepareForExternalCommitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reports an externally performed authoritative outcome; TxnFuse does not verify it. A
    /// committed outcome can be reported only after successful preparation.
    /// </summary>
    ValueTask NotifyExternalCompletionAsync(
        TransactionOutcome outcome,
        CancellationToken cancellationToken = default);
}
