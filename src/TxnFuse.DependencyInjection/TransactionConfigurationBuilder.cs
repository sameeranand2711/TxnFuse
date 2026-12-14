using System.Data;
using TxnFuse.Abstractions.Interfaces;
using TxnFuse.Abstractions.Options;

namespace TxnFuse.DependencyInjection;

/// <summary>Configures one named transaction coordinator and its provider dependencies.</summary>
public sealed class TransactionConfigurationBuilder
{
    internal TransactionConfigurationBuilder(object key)
    {
        Key = key;
        Options = new TransactionOptions();
    }

    internal object Key { get; }
    internal TransactionOptions Options { get; }
    internal ITransactionProvider? ProviderInstance { get; private set; }
    internal Type? ProviderType { get; private set; }
    internal ITransactionConnectionFactory? ConnectionFactoryInstance { get; private set; }
    internal Type? ConnectionFactoryType { get; private set; }
    internal ITransactionRetryPolicy? RetryPolicyInstance { get; private set; }
    internal Type? RetryPolicyType { get; private set; }
    internal List<ITransactionObserver> ObserverInstances { get; } = [];
    internal List<Type> ObserverTypes { get; } = [];

    /// <summary>Configures isolation, timeout, savepoint and execution defaults for this configuration.</summary>
    public TransactionConfigurationBuilder Configure(Action<TransactionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(Options);
        Options.Validate();
        return this;
    }

    /// <summary>Sets the default isolation level for this configuration.</summary>
    public TransactionConfigurationBuilder IsolationLevel(IsolationLevel isolationLevel)
    {
        Options.DefaultIsolationLevel = isolationLevel;
        return this;
    }

    /// <summary>Uses an explicitly supplied provider instance.</summary>
    public TransactionConfigurationBuilder UseProvider(ITransactionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ProviderInstance = provider;
        ProviderType = null;
        return this;
    }

    /// <summary>Uses a dependency-injection-resolved provider implementation.</summary>
    public TransactionConfigurationBuilder UseProvider<TProvider>()
        where TProvider : class, ITransactionProvider
    {
        ProviderInstance = null;
        ProviderType = typeof(TProvider);
        return this;
    }

    /// <summary>Uses an explicitly supplied connection factory instance.</summary>
    public TransactionConfigurationBuilder UseConnectionFactory(ITransactionConnectionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ConnectionFactoryInstance = factory;
        ConnectionFactoryType = null;
        return this;
    }

    /// <summary>Uses a dependency-injection-resolved connection factory implementation.</summary>
    public TransactionConfigurationBuilder UseConnectionFactory<TFactory>()
        where TFactory : class, ITransactionConnectionFactory
    {
        ConnectionFactoryInstance = null;
        ConnectionFactoryType = typeof(TFactory);
        return this;
    }

    /// <summary>Uses an explicitly supplied retry policy instance.</summary>
    public TransactionConfigurationBuilder UseRetryPolicy(ITransactionRetryPolicy retryPolicy)
    {
        ArgumentNullException.ThrowIfNull(retryPolicy);
        RetryPolicyInstance = retryPolicy;
        RetryPolicyType = null;
        return this;
    }

    /// <summary>Uses a dependency-injection-resolved retry policy implementation.</summary>
    public TransactionConfigurationBuilder UseRetryPolicy<TRetryPolicy>()
        where TRetryPolicy : class, ITransactionRetryPolicy
    {
        RetryPolicyInstance = null;
        RetryPolicyType = typeof(TRetryPolicy);
        return this;
    }

    /// <summary>Adds an observer instance to this configuration only.</summary>
    public TransactionConfigurationBuilder AddObserver(ITransactionObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        ObserverInstances.Add(observer);
        return this;
    }

    /// <summary>Adds a dependency-injection-resolved observer implementation.</summary>
    public TransactionConfigurationBuilder AddObserver<TObserver>()
        where TObserver : class, ITransactionObserver
    {
        ObserverTypes.Add(typeof(TObserver));
        return this;
    }
}
