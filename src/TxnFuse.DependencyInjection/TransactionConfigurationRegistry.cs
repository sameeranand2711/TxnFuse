using TxnFuse.Abstractions.Models;

namespace TxnFuse.DependencyInjection;

/// <summary>Tracks explicitly registered named transaction configurations.</summary>
public sealed class TransactionConfigurationRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<object, TransactionConfigurationRegistration> _registrations =
        new();
    private object? _defaultKey;

    internal void Register(TransactionConfigurationRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        lock (_sync)
        {
            if (_registrations.ContainsKey(registration.Key))
            {
                throw new InvalidOperationException(
                    $"A transaction configuration with key '{registration.DisplayName}' is already registered.");
            }

            if (registration.IsDefault)
            {
                if (_defaultKey is not null)
                {
                    throw new InvalidOperationException(
                        $"A default transaction configuration is already registered for " +
                        $"'{TransactionConfigurationKey.Create(_defaultKey)}'; conflicting defaults are rejected.");
                }

                _defaultKey = registration.Key;
            }

            _registrations.Add(registration.Key, registration);
        }
    }

    /// <summary>The configured default key, or null if no explicit default was registered.</summary>
    public object? DefaultKey
    {
        get
        {
            lock (_sync)
            {
                return _defaultKey;
            }
        }
    }

    /// <summary>Gets a registered key identity.</summary>
    public bool Contains(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_sync)
        {
            return _registrations.ContainsKey(key);
        }
    }

    /// <summary>Returns all currently registered keys.</summary>
    public IReadOnlyCollection<object> Keys
    {
        get
        {
            lock (_sync)
            {
                return _registrations.Keys.ToArray();
            }
        }
    }
}

internal sealed class TransactionConfigurationRegistration
{
    public TransactionConfigurationRegistration(
        object key,
        bool isDefault,
        TransactionConfigurationBuilder builder)
    {
        Key = key;
        IsDefault = isDefault;
        Builder = builder;
        DisplayName = TransactionConfigurationKey.Create(key);
    }

    public object Key { get; }
    public bool IsDefault { get; }
    public string DisplayName { get; }
    public TransactionConfigurationBuilder Builder { get; }
}
