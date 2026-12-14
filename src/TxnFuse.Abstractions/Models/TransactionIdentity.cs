namespace TxnFuse.Abstractions.Models;

/// <summary>Correlates a logical operation and one physical database transaction attempt.</summary>
public sealed record TransactionIdentity(
    Guid LogicalId,
    Guid AttemptId,
    string? CorrelationId,
    int AttemptNumber,
    string? Provider,
    DateTimeOffset CreatedAtUtc,
    string? ConfigurationKey = null)
{
    /// <summary>Creates a new logical transaction and its first physical attempt.</summary>
    public static TransactionIdentity Create(
        string? correlationId = null,
        string? provider = null,
        string? configurationKey = null) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            correlationId,
            1,
            provider,
            DateTimeOffset.UtcNow,
            configurationKey);

    /// <summary>Creates a distinct physical attempt while retaining logical correlation.</summary>
    public TransactionIdentity NextAttempt(string? provider = null) =>
        this with
        {
            AttemptId = Guid.NewGuid(),
            AttemptNumber = checked(AttemptNumber + 1),
            Provider = provider ?? Provider,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
}
