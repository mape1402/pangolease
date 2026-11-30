namespace PangoLease.Redis;

internal sealed class RedisPangoLease : IPangoLease
{
    private readonly object _sync = new();
    private readonly IRedisLeaseStore _store;
    private readonly string _ownerId;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _leaseDuration;
    private readonly CancellationTokenSource _lostTokenSource = new();
    private readonly ITimer _expirationTimer;
    private DateTimeOffset _expiresAt;
    private bool _isHeld = true;

    public RedisPangoLease(
        IRedisLeaseStore store,
        RedisLeaseAcquisition acquisition,
        string resource,
        TimeSpan leaseDuration,
        TimeProvider timeProvider)
    {
        _store = store;
        _ownerId = acquisition.OwnerId;
        Resource = resource;
        FencingToken = acquisition.FencingToken;
        _timeProvider = timeProvider;
        _leaseDuration = leaseDuration;
        _expiresAt = _timeProvider.GetUtcNow().Add(_leaseDuration);
        _expirationTimer = _timeProvider.CreateTimer(
            static lease => ((RedisPangoLease)lease!).ExpireIfDue(),
            this,
            _leaseDuration,
            Timeout.InfiniteTimeSpan);
    }

    public string Resource { get; }

    public bool IsHeld
    {
        get
        {
            lock (_sync)
            {
                return _isHeld;
            }
        }
    }

    public long FencingToken { get; }

    public CancellationToken LostToken => _lostTokenSource.Token;

    public async ValueTask RenewAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfLost();

        var renewed = await _store
            .RenewAsync(Resource, _ownerId, _leaseDuration, cancellationToken)
            .ConfigureAwait(false);

        if (!renewed)
        {
            Complete(lost: true);
            throw new PangoLeaseLostException(Resource);
        }

        lock (_sync)
        {
            ThrowIfLost();
            _expiresAt = _timeProvider.GetUtcNow().Add(_leaseDuration);
            _expirationTimer.Change(_leaseDuration, Timeout.InfiniteTimeSpan);
        }
    }

    public async ValueTask ReleaseAsync(CancellationToken cancellationToken = default)
    {
        if (!IsHeld)
        {
            return;
        }

        var released = await _store
            .ReleaseAsync(Resource, _ownerId, cancellationToken)
            .ConfigureAwait(false);

        Complete(lost: !released);
    }

    public ValueTask DisposeAsync() => ReleaseAsync();

    private void ExpireIfDue()
    {
        lock (_sync)
        {
            if (!_isHeld)
            {
                return;
            }

            var remaining = _expiresAt - _timeProvider.GetUtcNow();

            if (remaining > TimeSpan.Zero)
            {
                _expirationTimer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        Complete(lost: true);
    }

    private void Complete(bool lost)
    {
        var completed = false;

        lock (_sync)
        {
            if (_isHeld)
            {
                _isHeld = false;
                _expirationTimer.Dispose();
                completed = true;
            }
        }

        if (completed && lost)
        {
            _lostTokenSource.Cancel();
        }
    }

    private void ThrowIfLost()
    {
        lock (_sync)
        {
            if (!_isHeld)
            {
                throw new PangoLeaseLostException(Resource);
            }
        }
    }
}
