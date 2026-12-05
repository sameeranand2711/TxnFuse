using System.Data.Common;
using Npgsql;
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Interfaces;

namespace TxnFuse.Npgsql;

/// <summary>PostgreSQL savepoint capabilities and conservative failure classification.</summary>
public sealed class NpgsqlTransactionProvider : ITransactionProvider
{
    /// <inheritdoc />
    public string Name => "postgresql";

    /// <inheritdoc />
    public bool SupportsSavepoints(DbTransaction transaction) =>
        transaction is NpgsqlTransaction npgsqlTransaction && npgsqlTransaction.SupportsSavepoints;

    /// <inheritdoc />
    public bool CanUse(DbConnection connection, DbTransaction? transaction) =>
        connection is NpgsqlConnection
        && (transaction is null or NpgsqlTransaction)
        && (transaction is null || ReferenceEquals(transaction.Connection, connection));

    /// <inheritdoc />
    public TransactionFailureKind ClassifyFailure(Exception exception, TransactionFailureStage stage)
    {
        if (exception is PostgresException postgresException)
        {
            return postgresException.SqlState is PostgresErrorCodes.SerializationFailure
                or PostgresErrorCodes.DeadlockDetected
                ? TransactionFailureKind.Transient
                : TransactionFailureKind.Permanent;
        }

        if (stage == TransactionFailureStage.Commit)
        {
            return TransactionFailureKind.Unknown;
        }

        return exception is NpgsqlException { IsTransient: true } or TimeoutException
            ? TransactionFailureKind.Transient
            : TransactionFailureKind.Unknown;
    }
}
