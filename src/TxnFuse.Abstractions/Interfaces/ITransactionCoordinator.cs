using System.Data;
using System.Data.Common;

namespace TxnFuse.Abstractions.Interfaces;

/// <summary>Establishes or joins one authoritative local database transaction.</summary>
public interface ITransactionCoordinator
{
    /// <summary>Begins a transaction using the configured connection factory.</summary>
    ValueTask<ITransactionScope> BeginAsync(
        IsolationLevel? isolationLevel = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Begins a transaction on a caller-owned open connection.</summary>
    ValueTask<ITransactionScope> BeginAsync(
        DbConnection connection,
        IsolationLevel? isolationLevel = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Joins the supplied caller-owned authoritative transaction.</summary>
    ValueTask<IExternalTransactionScope> JoinAsync(
        DbConnection connection,
        DbTransaction transaction,
        string? correlationId = null,
        CancellationToken cancellationToken = default);
}
