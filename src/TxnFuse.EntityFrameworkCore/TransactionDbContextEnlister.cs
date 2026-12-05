using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TxnFuse.Abstractions.Interfaces;

namespace TxnFuse.EntityFrameworkCore;

/// <summary>Default EF Core transaction enlistment helper.</summary>
public sealed class TransactionDbContextEnlister : ITransactionDbContextEnlister
{
    /// <inheritdoc />
    public ValueTask<IDbContextTransaction> EnlistAsync(
        DbContext context,
        ITransactionContext transaction,
        CancellationToken cancellationToken = default) =>
        context.EnlistTxnFuseAsync(transaction, cancellationToken);
}
