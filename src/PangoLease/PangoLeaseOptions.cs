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
    /// Gets the interval between attempts while waiting for a lease or a queued reservation.
    /// Providers may use a shorter server-side wait when their transport supports one.
    /// </summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gets how long a queued reservation remains valid without a successful heartbeat.
    /// This is used only by providers that support <see cref="IPangoLeaseReservationProvider"/>.
    /// </summary>
    public TimeSpan ReservationDuration { get; init; } = TimeSpan.FromMinutes(2);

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

        if (RetryInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RetryInterval),
                "The retry interval must be greater than zero.");
        }

        if (ReservationDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReservationDuration),
                "The reservation duration must be greater than zero.");
        }
    }
}
