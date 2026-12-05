using Microsoft.EntityFrameworkCore.Storage;
using TxnFuse.Abstractions.Interfaces;

namespace TxnFuse.EntityFrameworkCore;

/// <summary>Enlists an existing EF Core context in the explicit TxnFuse transaction.</summary>
public interface ITransactionDbContextEnlister
{
    /// <summary>Enlists the context in the same underlying ADO.NET connection and transaction.</summary>
    ValueTask<IDbContextTransaction> EnlistAsync(
        Microsoft.EntityFrameworkCore.DbContext context,
        ITransactionContext transaction,
        CancellationToken cancellationToken = default);
}
