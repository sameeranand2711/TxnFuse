namespace TxnFuse.Abstractions.Options;

/// <summary>Per-call replay authorization for the entire transaction delegate.</summary>
public sealed class TransactionExecutionOptions
{
    /// <summary>Whether the caller explicitly permits the complete delegate to run again.</summary>
    public bool AllowReplay { get; set; }

    /// <summary>Whether the caller has established that every action in the delegate is replay-safe.</summary>
    public bool IsOperationReplaySafe { get; set; }

    /// <summary>Maximum total attempts, including the first; defaults to one.</summary>
    public int MaximumAttempts { get; set; } = 1;

    /// <summary>Initial delay before a retry.</summary>
    public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Upper bound for exponential retry delay.</summary>
    public TimeSpan MaximumRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Whether bounded random jitter is applied to retry delays.</summary>
    public bool UseJitter { get; set; } = true;

    /// <summary>Validates replay authorization before any delegate is invoked.</summary>
    public void Validate()
    {
        if (MaximumAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumAttempts));
        }

        if (InitialRetryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(InitialRetryDelay));
        }

        if (MaximumRetryDelay < InitialRetryDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumRetryDelay));
        }

        if (MaximumAttempts > 1 && (!AllowReplay || !IsOperationReplaySafe))
        {
            throw new InvalidOperationException(
                "Retries require explicit replay authorization and a replay-safe operation.");
        }
    }
}
