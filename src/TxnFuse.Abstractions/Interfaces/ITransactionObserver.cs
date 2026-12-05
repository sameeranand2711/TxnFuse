using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Models;
namespace TxnFuse.Abstractions.Interfaces;

/// <summary>Observes lifecycle events without receiving transaction completion authority.</summary>
public interface ITransactionObserver
{
    /// <summary>Runs before an owner-controlled commit attempt.</summary>
    ValueTask BeforeCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken);

    /// <summary>Runs after a confirmed commit.</summary>
    ValueTask AfterCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken);

    /// <summary>Runs before an owner-authorized rollback attempt.</summary>
    ValueTask BeforeRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken);

    /// <summary>Runs after a confirmed rollback.</summary>
    ValueTask AfterRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken);

    /// <summary>Runs after completion with the final known or uncertain outcome.</summary>
    ValueTask OnCompletionAsync(
        TransactionIdentity identity,
        TransactionOutcome outcome,
        CancellationToken cancellationToken);
}
