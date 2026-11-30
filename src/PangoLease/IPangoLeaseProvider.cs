namespace PangoLease;

/// <summary>
/// Acquires leases for named resources.
/// </summary>
public interface IPangoLeaseProvider
{
    /// <summary>
    /// Attempts to acquire a lease for <paramref name="resource"/>.
    /// </summary>
    /// <returns>A held lease, or <see langword="null"/> when acquisition times out.</returns>
    ValueTask<IPangoLease?> TryAcquireAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default);
}
