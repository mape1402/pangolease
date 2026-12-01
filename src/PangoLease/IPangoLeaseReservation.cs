namespace PangoLease;

/// <summary>
/// Represents a durable place in a provider-managed acquisition queue.
/// A reservation is not permission to execute protected work; only <see cref="AcquireAsync"/>
/// returns a held lease.
/// </summary>
public interface IPangoLeaseReservation : IAsyncDisposable
{
    /// <summary>
    /// Gets the resource for which this reservation was created.
    /// </summary>
    string Resource { get; }

    /// <summary>
    /// Gets a value indicating whether the reservation is still waiting for a lease.
    /// </summary>
    bool IsPending { get; }

    /// <summary>
    /// Waits asynchronously until this reservation reaches the provider's queue head and obtains a lease.
    /// </summary>
    ValueTask<IPangoLease> AcquireAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels this reservation when it has not already obtained a lease.
    /// </summary>
    ValueTask CancelAsync(CancellationToken cancellationToken = default);
}
