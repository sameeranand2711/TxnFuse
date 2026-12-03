namespace TxnFuse;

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

/// <summary>Bounded exponential backoff policy that retries only known transient, non-commit failures.</summary>
public sealed class DefaultTransactionRetryPolicy : ITransactionRetryPolicy
{
    /// <inheritdoc />
    public bool ShouldRetry(
        TransactionFailureKind failureKind,
        TransactionFailureStage failureStage,
        TransactionOutcome previousOutcome,
        int completedAttempt,
        TransactionExecutionOptions options) =>
        completedAttempt < options.MaximumAttempts
        && failureKind == TransactionFailureKind.Transient
        && failureStage != TransactionFailureStage.Commit
        && previousOutcome is TransactionOutcome.NotStarted or TransactionOutcome.RolledBack
        && options.AllowReplay
        && options.IsOperationReplaySafe;

    /// <inheritdoc />
    public ValueTask DelayAsync(
        int completedAttempt,
        TransactionExecutionOptions options,
        CancellationToken cancellationToken)
    {
        double multiplier = Math.Pow(2, Math.Max(0, completedAttempt - 1));
        double ticks = Math.Min(
            options.InitialRetryDelay.Ticks * multiplier,
            options.MaximumRetryDelay.Ticks);
        if (options.UseJitter && ticks > 0)
        {
            ticks *= Random.Shared.NextDouble() * 0.5 + 0.75;
        }

        TimeSpan delay = TimeSpan.FromTicks(Math.Min((long)ticks, options.MaximumRetryDelay.Ticks));
        return new ValueTask(Task.Delay(delay, cancellationToken));
    }
}
