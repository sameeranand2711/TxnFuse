namespace TxnFuse.Abstractions.Enums;

/// <summary>Describes the application delegate outcome independently of database outcome.</summary>
public enum TransactionOperationStatus
{
    /// <summary>The application delegate succeeded.</summary>
    Succeeded,
    /// <summary>The application delegate failed.</summary>
    Failed,
    /// <summary>The application operation was cancelled.</summary>
    Cancelled
}
