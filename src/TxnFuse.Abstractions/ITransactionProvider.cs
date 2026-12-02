using System.Data.Common;

namespace TxnFuse;

/// <summary>Provider-specific capabilities required by transaction coordination.</summary>
public interface ITransactionProvider
{
    /// <summary>Stable provider identifier for diagnostics.</summary>
    string Name { get; }

    /// <summary>Whether savepoint operations are supported by this transaction.</summary>
    bool SupportsSavepoints(DbTransaction transaction);

    /// <summary>Whether this provider accepts the supplied connection and optional transaction.</summary>
    bool CanUse(DbConnection connection, DbTransaction? transaction) => true;

    /// <summary>Classifies a provider exception conservatively.</summary>
    TransactionFailureKind ClassifyFailure(Exception exception, TransactionFailureStage stage);
}

/// <summary>Default provider-neutral classification with conservative commit handling.</summary>
public sealed class DefaultTransactionProvider : ITransactionProvider
{
    /// <inheritdoc />
    public string Name => "ado.net";

    /// <inheritdoc />
    public bool SupportsSavepoints(DbTransaction transaction) => transaction.SupportsSavepoints;

    /// <inheritdoc />
    public TransactionFailureKind ClassifyFailure(Exception exception, TransactionFailureStage stage) =>
        stage == TransactionFailureStage.Commit
            ? TransactionFailureKind.Unknown
            : exception is TimeoutException
                ? TransactionFailureKind.Transient
                : TransactionFailureKind.Unknown;
}
