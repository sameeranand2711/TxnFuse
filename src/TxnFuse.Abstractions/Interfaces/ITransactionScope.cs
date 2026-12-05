using TxnFuse.Abstractions.Enums;
namespace TxnFuse.Abstractions.Interfaces;

/// <summary>Owner capability; unlike participant contexts, this capability can finalize the transaction.</summary>
public interface ITransactionScope : ITransactionContext, IAsyncDisposable
{
    /// <summary>The stage of the latest reported transaction failure, if any.</summary>
    TransactionFailureStage FailureStage { get; }

    /// <summary>Errors raised by lifecycle observers or transaction-local callbacks.</summary>
    IReadOnlyList<Exception> NotificationErrors { get; }

    /// <summary>Errors raised while releasing owned resources.</summary>
    IReadOnlyList<Exception> CleanupErrors { get; }

    /// <summary>Runs pre-commit processing and commits if the transaction is not rollback-only.</summary>
    ValueTask CommitAsync(CancellationToken cancellationToken = default);

    /// <summary>Rolls back when TxnFuse owns the transaction.</summary>
    ValueTask RollbackAsync(CancellationToken cancellationToken = default);

}
