namespace TxnFuse.Abstractions.Models;

/// <summary>Creates deterministic diagnostic identities for named transaction configurations.</summary>
public static class TransactionConfigurationKey
{
    /// <summary>Returns a stable string identity for a named or strongly typed configuration key.</summary>
    public static string Create(object key)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (key is string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("The transaction configuration name cannot be empty.", nameof(key));
            }

            return name.Trim();
        }

        if (key is Type type)
        {
            return type.AssemblyQualifiedName ?? type.FullName ?? type.Name;
        }

        throw new ArgumentException(
            "A transaction configuration key must be a non-empty string or a Type.",
            nameof(key));
    }

    /// <summary>Returns a stable string identity for a strongly typed configuration key.</summary>
    public static string Create<T>() => Create(typeof(T));
}
