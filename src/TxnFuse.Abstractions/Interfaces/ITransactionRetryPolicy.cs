using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Options;
namespace TxnFuse.Abstractions.Interfaces;

/// <summary>Controls whether a failed complete operation may be replayed.</summary>
public interface ITransactionRetryPolicy
{
    /// <summary>Determines retry eligibility using both failure classification and database outcome.</summary>
    bool ShouldRetry(
        TransactionFailureKind failureKind,
        TransactionFailureStage failureStage,
        TransactionOutcome previousOutcome,
        int completedAttempt,
        TransactionExecutionOptions options);

    /// <summary>Waits before a retry and observes caller cancellation.</summary>
    ValueTask DelayAsync(
        int completedAttempt,
        TransactionExecutionOptions options,
        CancellationToken cancellationToken);
}
