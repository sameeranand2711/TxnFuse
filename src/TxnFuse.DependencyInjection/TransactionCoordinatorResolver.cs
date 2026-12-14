using Microsoft.Extensions.DependencyInjection;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Models;

namespace TxnFuse.DependencyInjection;

internal sealed class TransactionCoordinatorResolver(
    IServiceProvider serviceProvider,
    TransactionConfigurationRegistry registry) : ITransactionCoordinatorResolver
{
    public ITransactionCoordinator GetCoordinator(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string identity = TransactionConfigurationKey.Create(key);
        if (!registry.Contains(key))
        {
            throw new InvalidOperationException(
                $"Unknown transaction configuration identity '{identity}'.");
        }

        return serviceProvider.GetKeyedService<ITransactionCoordinator>(key)
            ?? throw new InvalidOperationException(
                $"Transaction configuration '{identity}' does not expose a keyed coordinator.");
    }

    public ITransactionExecutor GetExecutor(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string identity = TransactionConfigurationKey.Create(key);
        if (!registry.Contains(key))
        {
            throw new InvalidOperationException(
                $"Unknown transaction configuration identity '{identity}'.");
        }

        return serviceProvider.GetKeyedService<ITransactionExecutor>(key)
            ?? throw new InvalidOperationException(
                $"Transaction configuration '{identity}' does not expose a keyed executor.");
    }

    public ITransactionCoordinator GetDefaultCoordinator()
    {
        if (registry.DefaultKey is { } key)
        {
            return GetCoordinator(key);
        }

        return serviceProvider.GetService<ITransactionCoordinator>()
            ?? throw new InvalidOperationException(
                "No default transaction configuration is registered.");
    }

    public ITransactionExecutor GetDefaultExecutor()
    {
        if (registry.DefaultKey is { } key)
        {
            return GetExecutor(key);
        }

        return serviceProvider.GetService<ITransactionExecutor>()
            ?? throw new InvalidOperationException(
                "No default transaction configuration is registered.");
    }

    public ITransactionCoordinator GetCoordinator<TKey>() =>
        GetCoordinator(typeof(TKey));

    public ITransactionExecutor GetExecutor<TKey>() =>
        GetExecutor(typeof(TKey));
}
