using TxnFuse.Abstractions.Models;
using TxnFuse.Abstractions.Options;
namespace TxnFuse.Abstractions.Interfaces;

/// <summary>Executes a typed delegate within a coordinator-owned transaction.</summary>
public interface ITransactionExecutor
{
    /// <summary>Executes an operation; retries are not implicitly enabled.</summary>
    ValueTask<TransactionResult<T>> ExecuteAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        string? correlationId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Convenience overload for delegates whose failure is represented by exceptions.</summary>
    ValueTask<TransactionResult<T>> ExecuteAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        string? correlationId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes against a caller-owned context without committing, rolling back, or disposing it.
    /// A failed operation marks the context rollback-only.
    /// </summary>
    ValueTask<TransactionResult<T>> ExecuteParticipantAsync<T>(
        ITransactionContext context,
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        CancellationToken cancellationToken = default);

    /// <summary>Executes with explicitly authorized replay and a fresh transaction per retry.</summary>
    ValueTask<TransactionResult<T>> ExecuteWithRetryAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        TransactionExecutionOptions executionOptions,
        string? correlationId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes with the configuration-specific default replay policy.
    /// </summary>
    ValueTask<TransactionResult<T>> ExecuteWithRetryAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<TransactionDecision<T>>> operation,
        string? correlationId = null,
        CancellationToken cancellationToken = default);
}
