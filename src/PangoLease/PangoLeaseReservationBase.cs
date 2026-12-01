namespace PangoLease;

/// <summary>
/// Base implementation for provider-specific durable reservations.
/// </summary>
public abstract class PangoLeaseReservationBase : IPangoLeaseReservation
{
    private readonly object _sync = new();
    private readonly TimeSpan _retryInterval;
    private readonly TimeProvider _timeProvider;
    private ReservationState _state = ReservationState.Pending;
    private bool _acquiring;
    private bool _backendCancellationStarted;

    /// <summary>
    /// Initializes a new instance of the <see cref="PangoLeaseReservationBase"/> class.
    /// </summary>
    protected PangoLeaseReservationBase(string resource, TimeSpan retryInterval, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        if (retryInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retryInterval));
        }

        Resource = resource;
        _retryInterval = retryInterval;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string Resource { get; }

    /// <inheritdoc />
    public bool IsPending
    {
        get
        {
            lock (_sync)
            {
                return _state == ReservationState.Pending;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_state != ReservationState.Pending)
            {
                throw new PangoLeaseReservationLostException(Resource);
            }

            if (_acquiring)
            {
                throw new InvalidOperationException("A PangoLease reservation can be acquired only once at a time.");
            }

            _acquiring = true;
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfNoLongerPending();

                if (!await RenewCoreAsync(cancellationToken).ConfigureAwait(false))
                {
                    MarkLost();
                    throw new PangoLeaseReservationLostException(Resource);
                }

                var lease = await TryAcquireCoreAsync(cancellationToken).ConfigureAwait(false);
                if (lease is not null)
                {
                    var wasCanceled = false;

                    lock (_sync)
                    {
                        if (_state == ReservationState.Pending)
                        {
                            _state = ReservationState.Acquired;
                        }
                        else
                        {
                            wasCanceled = true;
                        }
                    }

                    if (wasCanceled)
                    {
                        await lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                        throw new PangoLeaseReservationLostException(Resource);
                    }

                    return lease;
                }

                await Task.Delay(_retryInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await CancelAfterFailedAcquireAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            lock (_sync)
            {
                _acquiring = false;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask CancelAsync(CancellationToken cancellationToken = default)
    {
        var shouldCancel = false;

        lock (_sync)
        {
            if (_state == ReservationState.Pending)
            {
                _state = ReservationState.Canceled;
                shouldCancel = !_acquiring;
            }
            else if (_state != ReservationState.Acquired)
            {
                shouldCancel = true;
            }
        }

        if (shouldCancel)
        {
            await CancelBackendOnceAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => CancelAsync();

    /// <summary>
    /// Attempts to atomically transform this reservation into a held lease.
    /// Return <see langword="null"/> while the reservation is still waiting.
    /// </summary>
    protected abstract ValueTask<IPangoLease?> TryAcquireCoreAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Extends the reservation's liveness period. Return <see langword="false"/> if it has expired or was removed.
    /// </summary>
    protected abstract ValueTask<bool> RenewCoreAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Removes the reservation from the provider queue.
    /// </summary>
    protected abstract ValueTask CancelCoreAsync(CancellationToken cancellationToken);

    private async ValueTask CancelAfterFailedAcquireAsync()
    {
        lock (_sync)
        {
            if (_state == ReservationState.Pending)
            {
                _state = ReservationState.Canceled;
            }
        }

        await CancelBackendOnceAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void MarkLost()
    {
        lock (_sync)
        {
            _state = ReservationState.Lost;
        }
    }

    private void ThrowIfNoLongerPending()
    {
        lock (_sync)
        {
            if (_state != ReservationState.Pending)
            {
                throw new PangoLeaseReservationLostException(Resource);
            }
        }
    }

    private async ValueTask CancelBackendOnceAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_backendCancellationStarted)
            {
                return;
            }

            _backendCancellationStarted = true;
        }

        await CancelCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    private enum ReservationState
    {
        Pending,
        Acquired,
        Canceled,
        Lost
    }
}
