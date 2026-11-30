namespace PangoLease.Local;

internal sealed class LocalPangoLease : IPangoLease
{
    private readonly object _sync = new();
    private readonly LocalPangoLeaseProvider _provider;
    private readonly LocalLeaseResource _state;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _leaseDuration;
    private readonly CancellationTokenSource _lostTokenSource = new();
    private readonly ITimer _expirationTimer;
    private DateTimeOffset _expiresAt;
    private bool _isHeld = true;

    public LocalPangoLease(
        LocalPangoLeaseProvider provider,
        LocalLeaseResource state,
        string resource,
        long fencingToken,
        TimeSpan leaseDuration,
        TimeProvider timeProvider)
    {
        _provider = provider;
        _state = state;
        _timeProvider = timeProvider;
        _leaseDuration = leaseDuration;
        Resource = resource;
        FencingToken = fencingToken;
        _expiresAt = _timeProvider.GetUtcNow().Add(_leaseDuration);
        _expirationTimer = _timeProvider.CreateTimer(
            static lease => ((LocalPangoLease)lease!).ExpireIfDue(),
            this,
            _leaseDuration,
            Timeout.InfiniteTimeSpan);
    }

    public string Resource { get; }

    public long FencingToken { get; }

    public CancellationToken LostToken => _lostTokenSource.Token;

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

    public ValueTask RenewAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            ThrowIfLost();
            _expiresAt = _timeProvider.GetUtcNow().Add(_leaseDuration);
            _expirationTimer.Change(_leaseDuration, Timeout.InfiniteTimeSpan);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ReleaseAsync(CancellationToken cancellationToken = default)
    {
        Complete(lost: false);
        return ValueTask.CompletedTask;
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

        if (!completed)
        {
            return;
        }

        if (lost)
        {
            _lostTokenSource.Cancel();
        }

        _provider.CompleteLease(Resource, _state);
    }

    private void ThrowIfLost()
    {
        if (!_isHeld)
        {
            throw new PangoLeaseLostException(Resource);
        }
    }
}
