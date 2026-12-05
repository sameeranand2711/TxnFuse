using System.Data.Common;
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Interfaces;

namespace TxnFuse.Abstractions.Defaults;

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
