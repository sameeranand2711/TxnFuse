using System.Data.Common;
using TxnFuse.Abstractions.Enums;
using TxnFuse.Abstractions.Models;

namespace TxnFuse.Abstractions.Interfaces;

/// <summary>
/// Restricted transaction view provided to before-commit callbacks. Callbacks may inspect the
/// active transaction, execute commands through its trusted ADO.NET resources, or veto completion
/// by marking it rollback-only. Nested operations and callback registration are not available.
/// </summary>
public interface ITransactionPreparationContext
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

    /// <summary>Current known database outcome; preparation does not establish completion.</summary>
    TransactionOutcome Outcome { get; }

    /// <summary>Whether a participant has requested that the owning transaction not commit.</summary>
    bool IsRollbackOnly { get; }

    /// <summary>The first failure that requested rollback-only, if one was supplied.</summary>
    Exception? RollbackReason { get; }

    /// <summary>Vetoes the pending commit and preserves the first supplied failure reason.</summary>
    void MarkRollbackOnly(Exception? reason = null);
}
