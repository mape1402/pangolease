namespace PangoLease;

/// <summary>
/// Thrown when <see cref="PangoLeaseProviderExtensions.AcquireAsync"/> cannot acquire a lease
/// before its configured acquisition timeout elapses.
/// </summary>
public sealed class PangoLeaseAcquisitionTimeoutException : TimeoutException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PangoLeaseAcquisitionTimeoutException"/> class.
    /// </summary>
    /// <param name="resource">The resource that could not be acquired.</param>
    public PangoLeaseAcquisitionTimeoutException(string resource)
        : base($"Timed out acquiring the PangoLease resource '{resource}'.")
    {
        Resource = resource;
    }

    /// <summary>
    /// Gets the resource that could not be acquired.
    /// </summary>
    public string Resource { get; }
}
