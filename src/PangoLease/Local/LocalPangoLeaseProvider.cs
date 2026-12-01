using System.Collections.Generic;

namespace PangoLease.Local;

/// <summary>
/// Coordinates leases inside a single process.
/// </summary>
public sealed class LocalPangoLeaseProvider : IPangoLeaseReservationProvider
{
    private readonly object _resourcesSync = new();
    private readonly Dictionary<string, LocalLeaseResource> _resources = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private long _nextFencingToken;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalPangoLeaseProvider"/> class.
    /// </summary>
    /// <param name="timeProvider">The clock used to expire leases.</param>
    public LocalPangoLeaseProvider(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLease?> TryAcquireAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);

        var effectiveOptions = options ?? PangoLeaseOptions.Default;
        effectiveOptions.Validate();

        var state = AddReference(resource);

        try
        {
            var deadline = effectiveOptions.AcquisitionTimeout == Timeout.InfiniteTimeSpan
                ? (DateTimeOffset?)null
                : _timeProvider.GetUtcNow().Add(effectiveOptions.AcquisitionTimeout);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                lock (state.ReservationsSync)
                {
                    if (state.Reservations.Count == 0 && state.Gate.Wait(0))
                    {
                        return new LocalPangoLease(
                            this,
                            state,
                            resource,
                            NextFencingToken(),
                            effectiveOptions.LeaseDuration,
                            _timeProvider);
                    }
                }

                var now = _timeProvider.GetUtcNow();
                if (deadline is not null && deadline.Value <= now)
                {
                    ReleaseReference(resource, state);
                    return null;
                }

                var delay = deadline is null
                    ? effectiveOptions.RetryInterval
                    : deadline.Value - now;

                await Task.Delay(
                    delay < effectiveOptions.RetryInterval ? delay : effectiveOptions.RetryInterval,
                    _timeProvider,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            ReleaseReference(resource, state);
            throw;
        }
    }

    internal void CompleteLease(string resource, LocalLeaseResource state)
    {
        state.Gate.Release();
        ReleaseReference(resource, state);
    }

    /// <inheritdoc />
    public ValueTask<IPangoLeaseReservation> ReserveAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveOptions = options ?? PangoLeaseOptions.Default;
        effectiveOptions.Validate();
        var state = AddReference(resource);
        var reservation = new LocalPangoLeaseReservation(this, state, resource, effectiveOptions, _timeProvider);

        lock (state.ReservationsSync)
        {
            state.Reservations.AddLast(reservation);
        }

        return ValueTask.FromResult<IPangoLeaseReservation>(reservation);
    }

    internal IPangoLease? TryAcquireReservation(
        LocalPangoLeaseReservation reservation,
        LocalLeaseResource state,
        string resource,
        PangoLeaseOptions options)
    {
        lock (state.ReservationsSync)
        {
            if (!ReferenceEquals(state.Reservations.First!.Value, reservation) || !state.Gate.Wait(0))
            {
                return null;
            }

            state.Reservations.RemoveFirst();
        }

        return new LocalPangoLease(
            this,
            state,
            resource,
            NextFencingToken(),
            options.LeaseDuration,
            _timeProvider);
    }

    internal bool RenewReservation(LocalPangoLeaseReservation reservation, LocalLeaseResource state)
    {
        lock (state.ReservationsSync)
        {
            return state.Reservations.Contains(reservation);
        }
    }

    internal void CancelReservation(LocalPangoLeaseReservation reservation, LocalLeaseResource state, string resource)
    {
        var removed = false;

        lock (state.ReservationsSync)
        {
            removed = state.Reservations.Remove(reservation);
        }

        if (removed)
        {
            ReleaseReference(resource, state);
        }
    }

    private LocalLeaseResource AddReference(string resource)
    {
        lock (_resourcesSync)
        {
            if (!_resources.TryGetValue(resource, out var state))
            {
                state = new LocalLeaseResource();
                _resources.Add(resource, state);
            }

            state.ReferenceCount++;
            return state;
        }
    }

    private long NextFencingToken()
    {
        return Interlocked.Increment(ref _nextFencingToken);
    }

    private void ReleaseReference(string resource, LocalLeaseResource state)
    {
        lock (_resourcesSync)
        {
            state.ReferenceCount--;

            if (state.ReferenceCount == 0 &&
                _resources.TryGetValue(resource, out var currentState) &&
                ReferenceEquals(currentState, state))
            {
                _resources.Remove(resource);
            }
        }
    }
}

internal sealed class LocalLeaseResource
{
    public SemaphoreSlim Gate { get; } = new(initialCount: 1, maxCount: 1);

    public object ReservationsSync { get; } = new();

    public LinkedList<LocalPangoLeaseReservation> Reservations { get; } = new();

    public int ReferenceCount;
}
