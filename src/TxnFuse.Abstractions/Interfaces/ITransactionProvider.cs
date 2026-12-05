using System.Data.Common;
using TxnFuse.Abstractions.Enums;

namespace TxnFuse.Abstractions.Interfaces;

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
