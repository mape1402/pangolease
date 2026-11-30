using Microsoft.Extensions.Time.Testing;
using PangoLease.Local;

namespace PangoLease.Tests;

public sealed class LocalPangoLeaseLifecycleTests
{
    [Fact]
    public async Task ReleaseAsync_allows_the_next_owner_to_acquire_the_resource()
    {
        var provider = new LocalPangoLeaseProvider();
        var firstLease = await provider.TryAcquireAsync("billing:close-month");

        await firstLease!.ReleaseAsync();
        await using var secondLease = await provider.TryAcquireAsync("billing:close-month");

        Assert.True(secondLease!.IsHeld);
        Assert.Equal(2, secondLease.FencingToken);
    }

    [Fact]
    public async Task ReleaseAsync_is_idempotent_and_does_not_signal_loss()
    {
        var provider = new LocalPangoLeaseProvider();
        var lease = await provider.TryAcquireAsync("billing:close-month");

        await lease!.ReleaseAsync();
        await lease.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.False(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task DisposeAsync_releases_the_resource()
    {
        var provider = new LocalPangoLeaseProvider();
        var lease = await provider.TryAcquireAsync("billing:close-month");

        await lease!.DisposeAsync();
        await using var nextLease = await provider.TryAcquireAsync("billing:close-month");

        Assert.NotNull(nextLease);
    }

    [Fact]
    public async Task Expiration_marks_the_lease_as_lost_and_cancels_its_token()
    {
        var clock = new FakeTimeProvider();
        var provider = new LocalPangoLeaseProvider(clock);
        var options = new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(30) };
        var lease = await provider.TryAcquireAsync("billing:close-month", options);

        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.False(lease!.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task RenewAsync_extends_the_lease_duration()
    {
        var clock = new FakeTimeProvider();
        var provider = new LocalPangoLeaseProvider(clock);
        var options = new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(30) };
        await using var lease = await provider.TryAcquireAsync("billing:close-month", options);

        clock.Advance(TimeSpan.FromSeconds(20));
        await lease!.RenewAsync();
        clock.Advance(TimeSpan.FromSeconds(20));

        Assert.True(lease.IsHeld);

        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.False(lease.IsHeld);
    }

    [Fact]
    public async Task RenewAsync_throws_after_the_lease_is_lost()
    {
        var clock = new FakeTimeProvider();
        var provider = new LocalPangoLeaseProvider(clock);
        var options = new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(30) };
        var lease = await provider.TryAcquireAsync("billing:close-month", options);
        clock.Advance(TimeSpan.FromSeconds(30));

        var exception = await Assert.ThrowsAsync<PangoLeaseLostException>(
            async () => await lease!.RenewAsync());

        Assert.Equal("billing:close-month", exception.Resource);
    }

    [Fact]
    public async Task RenewAsync_honors_cancellation()
    {
        var provider = new LocalPangoLeaseProvider();
        await using var lease = await provider.TryAcquireAsync("billing:close-month");
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await lease!.RenewAsync(cancellationSource.Token));
    }

    [Fact]
    public async Task A_stale_expiration_callback_respects_a_renewed_deadline()
    {
        var clock = new ManualTimeProvider();
        var provider = new LocalPangoLeaseProvider(clock);
        var options = new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(30) };
        await using var lease = await provider.TryAcquireAsync("billing:close-month", options);

        clock.Advance(TimeSpan.FromSeconds(20));
        await lease!.RenewAsync();
        clock.FireLatestTimer();

        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task A_stale_expiration_callback_does_nothing_after_release()
    {
        var clock = new ManualTimeProvider();
        var provider = new LocalPangoLeaseProvider(clock);
        var lease = await provider.TryAcquireAsync("billing:close-month");

        await lease!.ReleaseAsync();
        clock.FireLatestTimer();

        Assert.False(lease.IsHeld);
        Assert.False(lease.LostToken.IsCancellationRequested);
    }
}

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _utcNow = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan amount) => _utcNow = _utcNow.Add(amount);

    public void FireLatestTimer() => _timers[^1].Fire();

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new ManualTimer(callback, state);
        _timers.Add(timer);
        return timer;
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private bool _disposed;

        public ManualTimer(TimerCallback callback, object? state)
        {
            _callback = callback;
            _state = state;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void Fire() => _callback(_state);
    }
}
