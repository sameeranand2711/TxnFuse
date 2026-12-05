using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TxnFuse.Core;
using TxnFuse.Abstractions.Defaults;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Options;

namespace TxnFuse.DependencyInjection;

/// <summary>Registers transaction coordination services.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers TxnFuse services. Configure a connection factory separately or supply one here
    /// before executing factory-owned transactions.
    /// </summary>
    public static IServiceCollection AddTxnFuse(
        this IServiceCollection services,
        Action<TransactionOptions>? configure = null,
        ITransactionConnectionFactory? connectionFactory = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new TransactionOptions();
        configure?.Invoke(options);
        options.Validate();
        services.Replace(ServiceDescriptor.Singleton(options));
        if (connectionFactory is not null)
        {
            services.TryAddSingleton(connectionFactory);
            services.TryAddSingleton<ITransactionConnectionFactory>(connectionFactory);
        }

        services.TryAddSingleton<ITransactionProvider, DefaultTransactionProvider>();
        services.TryAddSingleton<ITransactionRetryPolicy, DefaultTransactionRetryPolicy>();
        services.TryAddSingleton<ITransactionObserver, NullTransactionObserver>();
        services.TryAddSingleton<TransactionCoordinator>();
        services.TryAddSingleton<ITransactionCoordinator>(provider => provider.GetRequiredService<TransactionCoordinator>());
        services.TryAddSingleton<ITransactionExecutor>(provider => provider.GetRequiredService<TransactionCoordinator>());
        return services;
    }
}
