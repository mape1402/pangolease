namespace PangoLease;

/// <summary>
/// Adds durable, provider-authoritative FIFO reservations to a lease provider.
/// </summary>
public interface IPangoLeaseReservationProvider : IPangoLeaseProvider
{
    /// <summary>
    /// Creates a reservation in the provider's acquisition queue.
    /// </summary>
    /// <remarks>
    /// A returned reservation is not a lease and must be acquired before protected work starts.
    /// Dispose or cancel it when it is no longer needed.
    /// </remarks>
    ValueTask<IPangoLeaseReservation> ReserveAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default);
}
