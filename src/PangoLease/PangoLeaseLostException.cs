namespace PangoLease;

/// <summary>
/// Thrown when an operation requires a lease that is no longer held.
/// </summary>
public sealed class PangoLeaseLostException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PangoLeaseLostException"/> class.
    /// </summary>
    public PangoLeaseLostException(string resource)
        : base($"The lease for resource '{resource}' is no longer held.")
    {
        Resource = resource;
    }

    /// <summary>
    /// Gets the resource whose ownership was lost.
    /// </summary>
    public string Resource { get; }
}
