using System.Data.Common;
using Npgsql;
using TxnFuse.Abstractions.Interfaces;

namespace TxnFuse.Npgsql;

/// <summary>Creates connections from an application-owned Npgsql data source.</summary>
public sealed class NpgsqlDataSourceConnectionFactory(NpgsqlDataSource dataSource) : ITransactionConnectionFactory
{
    private readonly NpgsqlDataSource _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    /// <inheritdoc />
    public async ValueTask<DbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default) =>
        await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
}
