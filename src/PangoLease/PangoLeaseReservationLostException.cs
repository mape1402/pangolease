namespace PangoLease;

/// <summary>
/// Thrown when a queued reservation expires, is canceled, or can no longer be found by its provider.
/// </summary>
public sealed class PangoLeaseReservationLostException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PangoLeaseReservationLostException"/> class.
    /// </summary>
    /// <param name="resource">The resource associated with the reservation.</param>
    public PangoLeaseReservationLostException(string resource)
        : base($"The PangoLease reservation for resource '{resource}' is no longer valid.")
    {
        Resource = resource;
    }

    /// <summary>
    /// Gets the resource associated with the lost reservation.
    /// </summary>
    public string Resource { get; }
}
