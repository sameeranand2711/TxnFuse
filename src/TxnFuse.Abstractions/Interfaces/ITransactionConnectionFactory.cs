using System.Data.Common;

namespace TxnFuse.Abstractions.Interfaces;

/// <summary>Acquires a new connection for a coordinator-owned transaction.</summary>
public interface ITransactionConnectionFactory
{
    /// <summary>Returns a newly created connection; TxnFuse opens and disposes it.</summary>
    ValueTask<DbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default);
}
