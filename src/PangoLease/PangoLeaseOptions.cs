namespace PangoLease;

/// <summary>
/// Configures how a lease is acquired and how long it remains valid.
/// </summary>
public sealed class PangoLeaseOptions
{
    /// <summary>
    /// Gets the default lease options: immediate acquisition and a 30-second lease duration.
    /// </summary>
    public static PangoLeaseOptions Default { get; } = new();

    /// <summary>
    /// Gets the maximum time spent waiting for ownership. The default is immediate acquisition.
    /// Use <see cref="Timeout.InfiniteTimeSpan"/> to wait until the lease is acquired or canceled.
    /// </summary>
    public TimeSpan AcquisitionTimeout { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// Gets the duration granted by acquisition and each successful renewal.
    /// </summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Validates the option values before a provider attempts acquisition.
    /// </summary>
    public void Validate()
    {
        if (AcquisitionTimeout < TimeSpan.Zero && AcquisitionTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(AcquisitionTimeout),
                "The acquisition timeout must be non-negative or infinite.");
        }

        if (LeaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(LeaseDuration),
                "The lease duration must be greater than zero.");
        }
    }
}
