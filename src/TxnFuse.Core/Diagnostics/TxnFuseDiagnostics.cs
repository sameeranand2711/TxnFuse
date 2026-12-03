using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace TxnFuse.Core;

/// <summary>Standard .NET tracing and metrics instruments emitted by TxnFuse.</summary>
public static class TxnFuseDiagnostics
{
    /// <summary>Activity source name for transaction spans.</summary>
    public const string SourceName = "TxnFuse";

    /// <summary>Meter name for transaction metrics.</summary>
    public const string MeterName = "TxnFuse";

    /// <summary>Activity source that consumers can subscribe to.</summary>
    public static ActivitySource ActivitySource { get; } = new(SourceName, "1.0.0");

    /// <summary>Meter that consumers can subscribe to.</summary>
    public static Meter Meter { get; } = new(MeterName, "1.0.0");

    internal static Counter<long> Executions { get; } = Meter.CreateCounter<long>("txnfuse.transactions");
    internal static Histogram<double> Duration { get; } = Meter.CreateHistogram<double>("txnfuse.transaction.duration", "ms");
}
