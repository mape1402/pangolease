namespace PangoLease.Local;

internal sealed class LocalPangoLeaseReservation : PangoLeaseReservationBase
{
    private readonly LocalPangoLeaseProvider _provider;
    private readonly LocalLeaseResource _state;
    private readonly PangoLeaseOptions _options;

    public LocalPangoLeaseReservation(
        LocalPangoLeaseProvider provider,
        LocalLeaseResource state,
        string resource,
        PangoLeaseOptions options,
        TimeProvider timeProvider)
        : base(resource, options.RetryInterval, timeProvider)
    {
        _provider = provider;
        _state = state;
        _options = options;
    }

    protected override ValueTask<IPangoLease?> TryAcquireCoreAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(_provider.TryAcquireReservation(this, _state, Resource, _options));

    protected override ValueTask<bool> RenewCoreAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(_provider.RenewReservation(this, _state));

    protected override ValueTask CancelCoreAsync(CancellationToken cancellationToken)
    {
        _provider.CancelReservation(this, _state, Resource);
        return ValueTask.CompletedTask;
    }
}
