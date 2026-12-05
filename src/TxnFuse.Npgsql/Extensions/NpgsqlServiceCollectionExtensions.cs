using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using TxnFuse.Core;
using TxnFuse.Abstractions.Defaults;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Options;

namespace TxnFuse.Npgsql.Extensions;

/// <summary>Registers PostgreSQL transaction coordination.</summary>
public static class NpgsqlServiceCollectionExtensions
{
    /// <summary>
    /// Registers PostgreSQL capabilities using an application-registered data source.
    /// The application retains ownership of the data source.
    /// </summary>
    public static IServiceCollection AddTxnFuseNpgsql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(new TransactionOptions());
        services.TryAddSingleton<ITransactionRetryPolicy, DefaultTransactionRetryPolicy>();
        services.TryAddSingleton<ITransactionObserver, NullTransactionObserver>();
        services.TryAddSingleton<TransactionCoordinator>();
        services.TryAddSingleton<ITransactionCoordinator>(provider => provider.GetRequiredService<TransactionCoordinator>());
        services.TryAddSingleton<ITransactionExecutor>(provider => provider.GetRequiredService<TransactionCoordinator>());
        services.Replace(ServiceDescriptor.Singleton<ITransactionProvider, NpgsqlTransactionProvider>());
        services.TryAddSingleton<ITransactionConnectionFactory>(provider =>
            new NpgsqlDataSourceConnectionFactory(provider.GetRequiredService<NpgsqlDataSource>()));
        return services;
    }
}
