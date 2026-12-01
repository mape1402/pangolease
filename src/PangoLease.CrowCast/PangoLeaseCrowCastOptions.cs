namespace PangoLease.CrowCast;

/// <summary>
/// Configures the timestamps used for advisory CrowCast lifecycle events.
/// </summary>
public sealed class PangoLeaseCrowCastOptions
{
    /// <summary>
    /// Gets the time provider used to timestamp emitted events.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
