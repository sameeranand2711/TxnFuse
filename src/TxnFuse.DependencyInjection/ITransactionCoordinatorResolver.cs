using TxnFuse.Abstractions.Interfaces;

namespace TxnFuse.DependencyInjection;

/// <summary>Resolves transaction coordinators and executors by configuration key.</summary>
public interface ITransactionCoordinatorResolver
{
    /// <summary>Resolves a coordinator by string or strongly typed key.</summary>
    ITransactionCoordinator GetCoordinator(object key);

    /// <summary>Resolves an executor by string or strongly typed key.</summary>
    ITransactionExecutor GetExecutor(object key);

    /// <summary>Resolves the explicitly configured default coordinator.</summary>
    ITransactionCoordinator GetDefaultCoordinator();

    /// <summary>Resolves the explicitly configured default executor.</summary>
    ITransactionExecutor GetDefaultExecutor();

    /// <summary>Resolves a coordinator for a strongly typed key.</summary>
    ITransactionCoordinator GetCoordinator<TKey>();

    /// <summary>Resolves an executor for a strongly typed key.</summary>
    ITransactionExecutor GetExecutor<TKey>();
}
