using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Models;
namespace TxnFuse.Abstractions.Defaults;

/// <summary>No-op lifecycle observer.</summary>
public sealed class NullTransactionObserver : ITransactionObserver
{
    /// <inheritdoc />
    public ValueTask BeforeCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask AfterCommitAsync(TransactionIdentity identity, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask BeforeRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask AfterRollbackAsync(TransactionIdentity identity, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask OnCompletionAsync(TransactionIdentity identity, TransactionOutcome outcome, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
