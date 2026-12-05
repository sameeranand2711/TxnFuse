namespace TxnFuse.Abstractions.Models;

/// <summary>A delegate's explicit success or failure, without reserving an ordinary T value as failure.</summary>
public sealed class TransactionDecision<T>
{
    private TransactionDecision(T? value, Exception? failure)
    {
        Value = value;
        Failure = failure;
    }

    /// <summary>The successful value, if this decision succeeded.</summary>
    public T? Value { get; }

    /// <summary>The explicit operation failure, if this decision failed.</summary>
    public Exception? Failure { get; }

    /// <summary>Whether the operation succeeded.</summary>
    public bool IsSuccess => Failure is null;

    /// <summary>Creates a successful operation decision.</summary>
    public static TransactionDecision<T> Success(T value) => new(value, null);

    /// <summary>Creates a failed operation decision.</summary>
    public static TransactionDecision<T> Failed(Exception failure) =>
        new(default, failure ?? throw new ArgumentNullException(nameof(failure)));
}
