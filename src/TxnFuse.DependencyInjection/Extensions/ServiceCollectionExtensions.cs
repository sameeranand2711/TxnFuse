using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TxnFuse.Core;
using TxnFuse.Abstractions.Defaults;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Options;
using TxnFuse.Abstractions.Models;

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

    /// <summary>
    /// Registers one named transaction configuration using a native string keyed service identity.
    /// </summary>
    public static IServiceCollection AddTxnFuseConfiguration(
        this IServiceCollection services,
        string key,
        Action<TransactionConfigurationBuilder> configure,
        bool isDefault = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("The transaction configuration key cannot be empty.", nameof(key));
        }

        ArgumentNullException.ThrowIfNull(configure);
        var builder = new TransactionConfigurationBuilder(key);
        configure(builder);
        builder.Options.Validate();
        return AddNamedConfiguration(services, key, isDefault, builder);
    }

    /// <summary>
    /// Registers one named transaction configuration using a strongly typed key.
    /// Native keyed resolution uses <typeparamref name="TKey"/> as the key.
    /// </summary>
    public static IServiceCollection AddTxnFuseConfiguration<TKey>(
        this IServiceCollection services,
        Action<TransactionConfigurationBuilder> configure,
        bool isDefault = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new TransactionConfigurationBuilder(typeof(TKey));
        configure(builder);
        builder.Options.Validate();
        return AddNamedConfiguration(services, typeof(TKey), isDefault, builder);
    }

    private static IServiceCollection AddNamedConfiguration(
        IServiceCollection services,
        object key,
        bool isDefault,
        TransactionConfigurationBuilder builder)
    {
        TransactionConfigurationRegistry registry = GetOrAddRegistry(services);
        var registration = new TransactionConfigurationRegistration(key, isDefault, builder);
        registry.Register(registration);

        string identity = TransactionConfigurationKey.Create(key);
        TransactionOptions options = CloneOptions(builder.Options);

        services.AddKeyedSingleton(key, options);

        if (builder.ProviderInstance is not null)
        {
            services.AddKeyedSingleton<ITransactionProvider>(key, builder.ProviderInstance);
        }
        else if (builder.ProviderType is not null)
        {
            services.AddKeyedSingleton<ITransactionProvider>(
                key,
                (provider, _) =>
                    (ITransactionProvider)ActivatorUtilities.CreateInstance(
                        provider,
                        builder.ProviderType));
        }

        if (builder.ConnectionFactoryInstance is not null)
        {
            services.AddKeyedSingleton<ITransactionConnectionFactory>(
                key,
                builder.ConnectionFactoryInstance);
        }
        else if (builder.ConnectionFactoryType is not null)
        {
            services.AddKeyedSingleton<ITransactionConnectionFactory>(
                key,
                (provider, _) =>
                    (ITransactionConnectionFactory)ActivatorUtilities.CreateInstance(
                        provider,
                        builder.ConnectionFactoryType));
        }

        if (builder.RetryPolicyInstance is not null)
        {
            services.AddKeyedSingleton<ITransactionRetryPolicy>(key, builder.RetryPolicyInstance);
        }
        else if (builder.RetryPolicyType is not null)
        {
            services.AddKeyedSingleton<ITransactionRetryPolicy>(
                key,
                (provider, _) =>
                    (ITransactionRetryPolicy)ActivatorUtilities.CreateInstance(
                        provider,
                        builder.RetryPolicyType));
        }

        foreach (ITransactionObserver observer in builder.ObserverInstances)
        {
            services.AddKeyedSingleton<ITransactionObserver>(key, observer);
        }

        foreach (Type observerType in builder.ObserverTypes)
        {
            Type capturedType = observerType;
            services.AddKeyedSingleton<ITransactionObserver>(
                key,
                (provider, _) =>
                    (ITransactionObserver)ActivatorUtilities.CreateInstance(provider, capturedType));
        }

        services.AddKeyedSingleton<ITransactionCoordinator>(
            key,
            (provider, _) =>
            {
                ITransactionProvider transactionProvider =
                    provider.GetKeyedService<ITransactionProvider>(key)
                    ?? provider.GetService<ITransactionProvider>()
                    ?? throw new InvalidOperationException(
                        $"Transaction configuration '{identity}' has no ITransactionProvider.");
                ITransactionConnectionFactory connectionFactory =
                    provider.GetKeyedService<ITransactionConnectionFactory>(key)
                    ?? provider.GetService<ITransactionConnectionFactory>()
                    ?? throw new InvalidOperationException(
                        $"Transaction configuration '{identity}' has no ITransactionConnectionFactory.");
                ITransactionRetryPolicy retryPolicy =
                    provider.GetKeyedService<ITransactionRetryPolicy>(key)
                    ?? provider.GetService<ITransactionRetryPolicy>()
                    ?? new DefaultTransactionRetryPolicy();
                TransactionOptions transactionOptions =
                    provider.GetRequiredKeyedService<TransactionOptions>(key);
                ITransactionObserver[] observers =
                    provider.GetKeyedServices<ITransactionObserver>(key).ToArray();

                return new TransactionCoordinator(
                    transactionOptions,
                    transactionProvider,
                    observers,
                    connectionFactory,
                    retryPolicy,
                    identity);
            });

        services.AddKeyedSingleton<ITransactionExecutor>(
            key,
            (provider, _) =>
                (ITransactionExecutor)provider.GetRequiredKeyedService<ITransactionCoordinator>(key));

        if (isDefault)
        {
            services.Replace(ServiceDescriptor.Singleton<ITransactionCoordinator>(
                provider => provider.GetRequiredKeyedService<ITransactionCoordinator>(key)));
            services.Replace(ServiceDescriptor.Singleton<ITransactionExecutor>(
                provider => provider.GetRequiredKeyedService<ITransactionExecutor>(key)));
        }

        services.TryAddSingleton<ITransactionCoordinatorResolver, TransactionCoordinatorResolver>();
        return services;
    }

    private static TransactionConfigurationRegistry GetOrAddRegistry(
        IServiceCollection services)
    {
        for (int index = services.Count - 1; index >= 0; index--)
        {
            ServiceDescriptor descriptor = services[index];
            if (descriptor.ServiceType == typeof(TransactionConfigurationRegistry)
                && descriptor.ImplementationInstance is TransactionConfigurationRegistry registry)
            {
                return registry;
            }
        }

        var newRegistry = new TransactionConfigurationRegistry();
        services.AddSingleton(newRegistry);
        return newRegistry;
    }

    private static TransactionOptions CloneOptions(TransactionOptions source)
    {
        var execution = source.DefaultExecutionOptions;
        return new TransactionOptions
        {
            DefaultIsolationLevel = source.DefaultIsolationLevel,
            DefaultTimeout = source.DefaultTimeout,
            CleanupTimeout = source.CleanupTimeout,
            NotificationTimeout = source.NotificationTimeout,
            EnableSavepoints = source.EnableSavepoints,
            DefaultExecutionOptions = new TransactionExecutionOptions
            {
                AllowReplay = execution.AllowReplay,
                IsOperationReplaySafe = execution.IsOperationReplaySafe,
                MaximumAttempts = execution.MaximumAttempts,
                InitialRetryDelay = execution.InitialRetryDelay,
                MaximumRetryDelay = execution.MaximumRetryDelay,
                UseJitter = execution.UseJitter
            }
        };
    }
}
