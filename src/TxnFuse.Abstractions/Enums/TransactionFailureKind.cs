namespace TxnFuse.Abstractions.Enums;

/// <summary>Classifies provider failures without assuming that every commit error rolled back.</summary>
public enum TransactionFailureKind
{
    /// <summary>The provider-specific result is not known.</summary>
    Unknown,
    /// <summary>The provider classifies the operation failure as transient.</summary>
    Transient,
    /// <summary>The provider classifies the operation failure as permanent.</summary>
    Permanent,
    /// <summary>The provider guarantees that the failed commit did not commit.</summary>
    DefinitiveNonCommit
}
