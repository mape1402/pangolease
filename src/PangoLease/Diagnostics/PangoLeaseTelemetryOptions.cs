namespace PangoLease.Diagnostics;

/// <summary>
/// Configures the optional PangoLease telemetry decorator.
/// </summary>
public sealed class PangoLeaseTelemetryOptions
{
    /// <summary>
    /// Gets the stable provider label emitted in telemetry. When omitted, the wrapped provider type name is used.
    /// </summary>
    public string? ProviderName { get; init; }

    /// <summary>
    /// Gets a value indicating whether resource names are added to trace activities.
    /// </summary>
    /// <remarks>
    /// This is disabled by default because resource names can contain sensitive information and are high-cardinality.
    /// Resource names are never emitted as metric tags.
    /// </remarks>
    public bool IncludeResourceInActivityTags { get; init; }
}
