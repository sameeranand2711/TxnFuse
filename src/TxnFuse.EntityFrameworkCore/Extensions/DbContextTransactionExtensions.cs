using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TxnFuse.Abstractions.Interfaces;

namespace TxnFuse.EntityFrameworkCore;

/// <summary>EF Core relational enlistment helpers for an existing TxnFuse transaction.</summary>
public static class DbContextTransactionExtensions
{
    /// <summary>
    /// Enlists a DbContext in the exact existing connection and transaction. The returned EF
    /// transaction wrapper is adapter-owned; the underlying ADO.NET transaction remains external.
    /// </summary>
    public static async ValueTask<IDbContextTransaction> EnlistTxnFuseAsync(
        this DbContext context,
        ITransactionContext transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(context.Database.GetDbConnection(), transaction.Connection))
        {
            throw new InvalidOperationException(
                "The DbContext must use the exact DbConnection bound to the TxnFuse transaction.");
        }

        IDbContextTransaction? current = context.Database.CurrentTransaction;
        if (current is not null)
        {
            if (!ReferenceEquals(current.GetDbTransaction(), transaction.Transaction))
            {
                throw new InvalidOperationException(
                    "The DbContext is already enlisted in a different database transaction.");
            }

            throw new InvalidOperationException("The DbContext is already enlisted in this transaction.");
        }

        return await context.Database.UseTransactionAsync(
            transaction.Transaction,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("EF Core did not return an enlistment wrapper.");
    }
}
