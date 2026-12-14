using System.Data;

namespace TxnFuse.Abstractions.Options;

/// <summary>Configuration for one transaction coordination operation.</summary>
public sealed class TransactionOptions
{
    /// <summary>The default isolation level for transactions started by TxnFuse.</summary>
    public IsolationLevel DefaultIsolationLevel { get; set; } = IsolationLevel.ReadCommitted;

    /// <summary>Maximum duration of application execution before cancellation is requested.</summary>
    public TimeSpan? DefaultTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum time allowed for best-effort rollback and resource cleanup.</summary>
    public TimeSpan CleanupTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Maximum time spent awaiting transaction completion observers. After expiry the coordinator
    /// cancels the notification token, skips remaining observers, and stops awaiting even if an
    /// observer ignores cancellation.
    /// </summary>
    public TimeSpan NotificationTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Whether provider savepoint operations are available when explicitly requested.</summary>
    public bool EnableSavepoints { get; set; } = true;

    /// <summary>Default replay policy used when retry execution options are not supplied explicitly.</summary>
    public TransactionExecutionOptions DefaultExecutionOptions { get; set; } =
        new TransactionExecutionOptions();

    /// <summary>Validates values before any database resource is acquired.</summary>
    public void Validate()
    {
        if (!Enum.IsDefined(DefaultIsolationLevel))
        {
            throw new ArgumentOutOfRangeException(nameof(DefaultIsolationLevel));
        }

        if (DefaultTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(DefaultTimeout));
        }

        if (CleanupTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(CleanupTimeout));
        }

        if (NotificationTimeout <= TimeSpan.Zero
            || NotificationTimeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(NotificationTimeout));
        }

        if (DefaultExecutionOptions is null)
        {
            throw new ArgumentOutOfRangeException(nameof(DefaultExecutionOptions));
        }

        DefaultExecutionOptions.Validate();
    }
}
