using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace PangoLease.Diagnostics;

/// <summary>
/// Names and instruments emitted by the optional PangoLease telemetry decorator.
/// </summary>
/// <remarks>
/// Configure OpenTelemetry or another diagnostics backend with <see cref="ActivitySourceName"/>
/// and <see cref="MeterName"/>. PangoLease does not require an OpenTelemetry dependency.
/// </remarks>
public static class PangoLeaseTelemetry
{
    /// <summary>
    /// Gets the name used for distributed tracing activities.
    /// </summary>
    public const string ActivitySourceName = "PangoLease";

    /// <summary>
    /// Gets the name used for metrics instruments.
    /// </summary>
    public const string MeterName = "PangoLease";

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    internal static readonly Meter Meter = new(MeterName);
    internal static readonly Counter<long> Operations = Meter.CreateCounter<long>(
        "pangolease.operations",
        description: "Number of PangoLease operations grouped by operation, provider, and outcome.");
    internal static readonly Histogram<double> OperationDuration = Meter.CreateHistogram<double>(
        "pangolease.operation.duration",
        unit: "ms",
        description: "Duration of PangoLease operations in milliseconds.");
    internal static readonly UpDownCounter<long> ActiveLeases = Meter.CreateUpDownCounter<long>(
        "pangolease.leases.active",
        unit: "{lease}",
        description: "Leases currently tracked by the telemetry decorator.");
    internal static readonly Counter<long> LostLeases = Meter.CreateCounter<long>(
        "pangolease.leases.lost",
        unit: "{lease}",
        description: "Leases that were lost before they were released.");
}
