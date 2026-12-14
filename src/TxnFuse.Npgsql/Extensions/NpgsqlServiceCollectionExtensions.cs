using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using TxnFuse.Core;
using TxnFuse.Abstractions.Defaults;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Options;
using TxnFuse.DependencyInjection;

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

    /// <summary>
    /// Registers an independently configured PostgreSQL transaction configuration under a string key.
    /// </summary>
    public static IServiceCollection AddTxnFuseNpgsql(
        this IServiceCollection services,
        string key,
        NpgsqlDataSource dataSource,
        Action<TransactionOptions>? configure = null,
        bool isDefault = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSource);
        return services.AddTxnFuseConfiguration(
            key,
            builder =>
            {
                builder.UseProvider(new NpgsqlTransactionProvider());
                builder.UseConnectionFactory(new NpgsqlDataSourceConnectionFactory(dataSource));
                if (configure is not null)
                {
                    builder.Configure(configure);
                }
            },
            isDefault);
    }

    /// <summary>
    /// Registers an independently configured PostgreSQL transaction configuration under a strongly typed key.
    /// </summary>
    public static IServiceCollection AddTxnFuseNpgsql<TKey>(
        this IServiceCollection services,
        NpgsqlDataSource dataSource,
        Action<TransactionOptions>? configure = null,
        bool isDefault = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSource);
        return services.AddTxnFuseConfiguration<TKey>(
            builder =>
            {
                builder.UseProvider(new NpgsqlTransactionProvider());
                builder.UseConnectionFactory(new NpgsqlDataSourceConnectionFactory(dataSource));
                if (configure is not null)
                {
                    builder.Configure(configure);
                }
            },
            isDefault);
    }
}
