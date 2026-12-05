using System.Data.Common;
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Models;

namespace TxnFuse.Abstractions.Interfaces;

/// <summary>Participant capability for explicit use of the current authoritative transaction.</summary>
public interface ITransactionContext
{
    /// <summary>Identity of this physical transaction attempt.</summary>
    TransactionIdentity Identity { get; }

    /// <summary>Whether the coordinator or caller is responsible for disposing the connection.</summary>
    TransactionOwnership ConnectionOwnership { get; }

    /// <summary>Whether the coordinator or caller is responsible for finalizing and disposing the transaction.</summary>
    TransactionOwnership TransactionOwnership { get; }

    /// <summary>The actual connection on which the authoritative transaction was started.</summary>
    DbConnection Connection { get; }

    /// <summary>The authoritative transaction. Direct access is a trusted interoperability boundary.</summary>
    DbTransaction Transaction { get; }

    /// <summary>Current known database outcome; participants must not infer commitment from delegate success.</summary>
    TransactionOutcome Outcome { get; }

    /// <summary>Whether a participant has requested that the owning transaction not commit.</summary>
    bool IsRollbackOnly { get; }

    /// <summary>The first failure that requested rollback-only, if one was supplied.</summary>
    Exception? RollbackReason { get; }

    /// <summary>Requests rollback-only without granting the participant completion authority.</summary>
    void MarkRollbackOnly(Exception? reason = null);

    /// <summary>Runs a joined operation. A failure marks the parent rollback-only.</summary>
    ValueTask<T> ExecuteJoinedAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken = default);

    /// <summary>Runs an explicitly requested nested operation using a provider savepoint.</summary>
    ValueTask<T> ExecuteSavepointAsync<T>(
        Func<ITransactionContext, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers a callback invoked before authoritative commit. The callback receives a restricted
    /// preparation context: it may inspect the transaction, execute commands through its raw ADO.NET
    /// resources, or mark rollback-only, but cannot start nested work or register callbacks.
    /// Throwing also vetoes the commit.
    /// </summary>
    void RegisterBeforeCommit(
        Func<ITransactionPreparationContext, CancellationToken, ValueTask> callback);

    /// <summary>Registers a transaction-local callback invoked after confirmed commit.</summary>
    void RegisterAfterCommit(Func<TransactionIdentity, CancellationToken, ValueTask> callback);
}
