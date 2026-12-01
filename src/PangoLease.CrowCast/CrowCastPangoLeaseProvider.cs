using CrowCast;

namespace PangoLease.CrowCast;

/// <summary>
/// Decorates a PangoLease provider with non-authoritative CrowCast lifecycle broadcasts.
/// </summary>
/// <remarks>
/// Lease decisions are always delegated to the wrapped provider. A missing, delayed, or failed
/// CrowCast publication never changes lease ownership or FIFO reservation order.
/// </remarks>
public sealed class CrowCastPangoLeaseProvider : IPangoLeaseProvider
{
    private readonly IPangoLeaseProvider _inner;
    private readonly PangoLeaseCrowCastPublisher _publisher;

    /// <summary>
    /// Initializes an advisory CrowCast decorator for a lease provider.
    /// </summary>
    public CrowCastPangoLeaseProvider(
        IPangoLeaseProvider inner,
        ICrowCast crowCast,
        PangoLeaseCrowCastOptions? options = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _publisher = new PangoLeaseCrowCastPublisher(crowCast, options);
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLease?> TryAcquireAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var lease = await _inner.TryAcquireAsync(resource, options, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            return null;
        }

        await _publisher.PublishAsync(resource, PangoLeaseCrowCastLifecycle.Acquired, lease.FencingToken).ConfigureAwait(false);
        return new CrowCastPangoLease(lease, _publisher);
    }
}

/// <summary>
/// Decorates a reservation-capable PangoLease provider with advisory CrowCast lifecycle broadcasts.
/// </summary>
public sealed class CrowCastPangoLeaseReservationProvider : IPangoLeaseReservationProvider
{
    private readonly IPangoLeaseReservationProvider _inner;
    private readonly PangoLeaseCrowCastPublisher _publisher;

    /// <summary>
    /// Initializes an advisory CrowCast decorator for a reservation-capable provider.
    /// </summary>
    public CrowCastPangoLeaseReservationProvider(
        IPangoLeaseReservationProvider inner,
        ICrowCast crowCast,
        PangoLeaseCrowCastOptions? options = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _publisher = new PangoLeaseCrowCastPublisher(crowCast, options);
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLease?> TryAcquireAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var lease = await _inner.TryAcquireAsync(resource, options, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            return null;
        }

        await _publisher.PublishAsync(resource, PangoLeaseCrowCastLifecycle.Acquired, lease.FencingToken).ConfigureAwait(false);
        return new CrowCastPangoLease(lease, _publisher);
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLeaseReservation> ReserveAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var reservation = await _inner.ReserveAsync(resource, options, cancellationToken).ConfigureAwait(false);
        await _publisher.PublishAsync(resource, PangoLeaseCrowCastLifecycle.Reserved, fencingToken: null).ConfigureAwait(false);
        return new CrowCastPangoLeaseReservation(reservation, _publisher);
    }
}

internal sealed class PangoLeaseCrowCastPublisher
{
    private readonly ICrowCast _crowCast;
    private readonly TimeProvider _timeProvider;

    public PangoLeaseCrowCastPublisher(ICrowCast crowCast, PangoLeaseCrowCastOptions? options)
    {
        _crowCast = crowCast ?? throw new ArgumentNullException(nameof(crowCast));
        _timeProvider = (options ?? new PangoLeaseCrowCastOptions()).TimeProvider
            ?? throw new ArgumentNullException(nameof(options));
    }

    public async ValueTask PublishAsync(string resource, PangoLeaseCrowCastLifecycle lifecycle, long? fencingToken)
    {
        try
        {
            await _crowCast.PublishToAllAsync(
                new PangoLeaseCrowCastEvent(resource, lifecycle, fencingToken, _timeProvider.GetUtcNow()),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Gossip is observability only. The provider that granted the lease remains authoritative.
        }
    }
}

internal sealed class CrowCastPangoLease : IPangoLease
{
    private readonly IPangoLease _inner;
    private readonly PangoLeaseCrowCastPublisher _publisher;
    private readonly CancellationTokenRegistration _lossRegistration;
    private int _lostPublished;

    public CrowCastPangoLease(IPangoLease inner, PangoLeaseCrowCastPublisher publisher)
    {
        _inner = inner;
        _publisher = publisher;
        _lossRegistration = _inner.LostToken.Register(
            static state => ((CrowCastPangoLease)state!).PublishLoss(),
            this);
    }

    public string Resource => _inner.Resource;

    public bool IsHeld => _inner.IsHeld;

    public long FencingToken => _inner.FencingToken;

    public CancellationToken LostToken => _inner.LostToken;

    public async ValueTask RenewAsync(CancellationToken cancellationToken = default)
    {
        await _inner.RenewAsync(cancellationToken).ConfigureAwait(false);
        await _publisher.PublishAsync(Resource, PangoLeaseCrowCastLifecycle.Renewed, FencingToken).ConfigureAwait(false);
    }

    public async ValueTask ReleaseAsync(CancellationToken cancellationToken = default)
    {
        var wasHeld = _inner.IsHeld;
        await _inner.ReleaseAsync(cancellationToken).ConfigureAwait(false);

        if (wasHeld && !_inner.LostToken.IsCancellationRequested)
        {
            await _publisher.PublishAsync(Resource, PangoLeaseCrowCastLifecycle.Released, FencingToken).ConfigureAwait(false);
        }

        if (!_inner.IsHeld)
        {
            _lossRegistration.Dispose();
        }
    }

    public ValueTask DisposeAsync() => ReleaseAsync();

    private void PublishLoss()
    {
        if (Interlocked.Exchange(ref _lostPublished, 1) == 0)
        {
            _ = _publisher.PublishAsync(Resource, PangoLeaseCrowCastLifecycle.Lost, FencingToken);
        }
    }
}

internal sealed class CrowCastPangoLeaseReservation : IPangoLeaseReservation
{
    private readonly IPangoLeaseReservation _inner;
    private readonly PangoLeaseCrowCastPublisher _publisher;

    public CrowCastPangoLeaseReservation(IPangoLeaseReservation inner, PangoLeaseCrowCastPublisher publisher)
    {
        _inner = inner;
        _publisher = publisher;
    }

    public string Resource => _inner.Resource;

    public bool IsPending => _inner.IsPending;

    public async ValueTask<IPangoLease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        var lease = await _inner.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await _publisher.PublishAsync(Resource, PangoLeaseCrowCastLifecycle.Acquired, lease.FencingToken).ConfigureAwait(false);
        return new CrowCastPangoLease(lease, _publisher);
    }

    public async ValueTask CancelAsync(CancellationToken cancellationToken = default)
    {
        var wasPending = _inner.IsPending;
        await _inner.CancelAsync(cancellationToken).ConfigureAwait(false);
        if (wasPending)
        {
            await _publisher.PublishAsync(Resource, PangoLeaseCrowCastLifecycle.ReservationCanceled, fencingToken: null).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => CancelAsync();
}
