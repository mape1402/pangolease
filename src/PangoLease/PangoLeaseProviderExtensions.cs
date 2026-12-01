namespace PangoLease;

/// <summary>
/// Provides waiting acquisition and reservation execution helpers.
/// </summary>
public static class PangoLeaseProviderExtensions
{
    /// <summary>
    /// Acquires a lease or throws <see cref="PangoLeaseAcquisitionTimeoutException"/> after
    /// the provider returns no lease. Providers that honor <see cref="PangoLeaseOptions.AcquisitionTimeout"/>
    /// perform their own waiting; this method gives callers a non-null result contract.
    /// </summary>
    public static async ValueTask<IPangoLease> AcquireAsync(
        this IPangoLeaseProvider provider,
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);

        var lease = await provider.TryAcquireAsync(resource, options, cancellationToken).ConfigureAwait(false);
        return lease ?? throw new PangoLeaseAcquisitionTimeoutException(resource);
    }

    /// <summary>
    /// Acquires a lease from a reservation, links caller cancellation with lost ownership,
    /// and releases the lease after <paramref name="operation"/> completes.
    /// </summary>
    public static async ValueTask ExecuteAsync(
        this IPangoLeaseReservation reservation,
        Func<IPangoLease, CancellationToken, ValueTask> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(operation);

        await using var lease = await reservation.AcquireAsync(cancellationToken).ConfigureAwait(false);
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            lease.LostToken);
        await operation(lease, linkedCancellation.Token).ConfigureAwait(false);
    }
}
