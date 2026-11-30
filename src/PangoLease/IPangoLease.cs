namespace PangoLease;

/// <summary>
/// Represents temporary ownership of a resource.
/// </summary>
public interface IPangoLease : IAsyncDisposable
{
    /// <summary>
    /// Gets the resource protected by this lease.
    /// </summary>
    string Resource { get; }

    /// <summary>
    /// Gets a value indicating whether this handle still owns the resource.
    /// </summary>
    bool IsHeld { get; }

    /// <summary>
    /// Gets the monotonically increasing ownership token for the resource.
    /// </summary>
    long FencingToken { get; }

    /// <summary>
    /// Gets a token canceled when ownership is lost before release.
    /// </summary>
    CancellationToken LostToken { get; }

    /// <summary>
    /// Extends the lease for its configured duration.
    /// </summary>
    ValueTask RenewAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases ownership of the resource.
    /// </summary>
    ValueTask ReleaseAsync(CancellationToken cancellationToken = default);
}
