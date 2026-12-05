namespace TxnFuse.Abstractions.Enums;

/// <summary>Identifies which layer is responsible for a transaction resource.</summary>
public enum TransactionOwnership
{
    /// <summary>TxnFuse acquired and is responsible for the resource.</summary>
    Coordinator,
    /// <summary>The consuming caller remains responsible for the resource.</summary>
    Caller
}
