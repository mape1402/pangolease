using PangoLease.Local;

namespace PangoLease.Tests;

public sealed class PangoLeaseReservationTests
{
    [Fact]
    public async Task ReserveAsync_grants_leases_in_reservation_order()
    {
        var provider = new LocalPangoLeaseProvider();
        var options = NewOptions();
        await using var holder = await provider.TryAcquireAsync("orders:queue", options);
        await using var firstReservation = await provider.ReserveAsync("orders:queue", options);
        await using var secondReservation = await provider.ReserveAsync("orders:queue", options);

        var firstTask = firstReservation.AcquireAsync().AsTask();
        var secondTask = secondReservation.AcquireAsync().AsTask();
        await holder!.ReleaseAsync();

        await using var firstLease = await firstTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(firstReservation.IsPending is false);
        Assert.False(secondTask.IsCompleted);

        await firstLease.ReleaseAsync();
        await using var secondLease = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(secondLease.FencingToken > firstLease.FencingToken);
    }

    [Fact]
    public async Task ReserveAsync_prevents_an_immediate_acquisition_from_bypassing_the_queue()
    {
        var provider = new LocalPangoLeaseProvider();
        var options = NewOptions();
        await using var reservation = await provider.ReserveAsync("orders:queue", options);

        var bypassAttempt = await provider.TryAcquireAsync("orders:queue", options);
        await using var lease = await reservation.AcquireAsync();

        Assert.Null(bypassAttempt);
        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task CancelAsync_removes_a_pending_reservation_and_allows_the_next_reservation_to_continue()
    {
        var provider = new LocalPangoLeaseProvider();
        var options = NewOptions();
        await using var holder = await provider.TryAcquireAsync("orders:queue", options);
        await using var canceled = await provider.ReserveAsync("orders:queue", options);
        await using var next = await provider.ReserveAsync("orders:queue", options);

        await canceled.CancelAsync();
        await holder!.ReleaseAsync();
        await using var nextLease = await next.AcquireAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(canceled.IsPending);
        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await canceled.AcquireAsync());
        Assert.True(nextLease.IsHeld);
    }

    [Fact]
    public async Task AcquireAsync_extension_throws_a_typed_timeout_when_no_lease_is_available()
    {
        var provider = new LocalPangoLeaseProvider();
        await using var holder = await provider.TryAcquireAsync("orders:queue");

        var exception = await Assert.ThrowsAsync<PangoLeaseAcquisitionTimeoutException>(
            async () => await provider.AcquireAsync("orders:queue"));

        Assert.Equal("orders:queue", exception.Resource);
    }

    [Fact]
    public async Task AcquireAsync_extension_returns_the_acquired_lease()
    {
        var provider = new LocalPangoLeaseProvider();

        await using var lease = await provider.AcquireAsync("orders:queue");

        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task ExecuteAsync_runs_after_a_reservation_acquires_and_links_lease_ownership()
    {
        var provider = new LocalPangoLeaseProvider();
        await using var reservation = await provider.ReserveAsync("orders:queue", NewOptions());
        IPangoLease? observedLease = null;
        CancellationToken observedToken = default;

        await reservation.ExecuteAsync((lease, cancellationToken) =>
        {
            observedLease = lease;
            observedToken = cancellationToken;
            return ValueTask.CompletedTask;
        });

        Assert.NotNull(observedLease);
        Assert.True(observedLease!.FencingToken > 0);
        Assert.True(observedToken.CanBeCanceled);
        Assert.False(observedLease.IsHeld);
    }

    [Fact]
    public async Task AcquireAsync_cancels_the_reservation_when_waiting_is_canceled()
    {
        var provider = new LocalPangoLeaseProvider();
        var options = NewOptions();
        await using var holder = await provider.TryAcquireAsync("orders:queue", options);
        await using var reservation = await provider.ReserveAsync("orders:queue", options);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await reservation.AcquireAsync(cancellation.Token));
        await holder!.ReleaseAsync();

        await using var lease = await provider.TryAcquireAsync("orders:queue", options);
        Assert.NotNull(lease);
    }

    [Fact]
    public async Task Local_acquisition_waiting_handles_finite_and_infinite_deadlines()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var provider = new LocalPangoLeaseProvider(clock);
        await using var holder = await provider.TryAcquireAsync("orders:queue");

        var finite = provider.TryAcquireAsync(
            "orders:queue",
            new PangoLeaseOptions
            {
                AcquisitionTimeout = TimeSpan.FromMilliseconds(10),
                RetryInterval = TimeSpan.FromSeconds(1)
            }).AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Null(await finite);

        using var cancellation = new CancellationTokenSource();
        var infinite = provider.TryAcquireAsync(
            "orders:queue",
            new PangoLeaseOptions
            {
                AcquisitionTimeout = Timeout.InfiniteTimeSpan,
                RetryInterval = TimeSpan.FromMilliseconds(1)
            },
            cancellation.Token).AsTask();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await infinite);
    }

    [Fact]
    public async Task Local_reservation_waiting_distinguishes_a_non_head_ticket_from_an_occupied_head()
    {
        var provider = new LocalPangoLeaseProvider();
        var options = NewOptions();
        await using var holder = await provider.TryAcquireAsync("orders:queue", options);
        await using var first = await provider.ReserveAsync("orders:queue", options);
        await using var second = await provider.ReserveAsync("orders:queue", options);

        var secondWaiting = second.AcquireAsync().AsTask();
        var firstWaiting = first.AcquireAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(20));

        Assert.False(secondWaiting.IsCompleted);
        Assert.False(firstWaiting.IsCompleted);
        await first.CancelAsync();
        await second.CancelAsync();
        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await firstWaiting);
        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await secondWaiting);
    }

    [Fact]
    public async Task Local_reservation_supports_default_options()
    {
        var provider = new LocalPangoLeaseProvider();
        await using var defaultReservation = await provider.ReserveAsync("orders:default");
        await defaultReservation.CancelAsync();
    }

    [Fact]
    public void Options_reject_non_positive_retry_or_reservation_durations()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PangoLeaseOptions { RetryInterval = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PangoLeaseOptions { ReservationDuration = TimeSpan.Zero }.Validate());
    }

    [Fact]
    public async Task Reservation_base_rejects_concurrent_or_repeated_acquisition_and_cancels_once()
    {
        var reservation = new TestReservation("orders:queue", TimeSpan.FromMilliseconds(5));
        var firstAcquire = reservation.AcquireAsync().AsTask();
        await reservation.Renewed.Task.WaitAsync(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reservation.AcquireAsync());
        await reservation.CancelAsync();
        await reservation.CancelAsync();
        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await firstAcquire);

        Assert.Equal(1, reservation.Cancellations);
        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());
    }

    [Fact]
    public async Task Reservation_base_releases_a_lease_when_canceled_during_atomic_acquisition()
    {
        var lease = new TestLease("orders:queue", 1);
        var reservation = new TestReservation("orders:queue", TimeSpan.FromMilliseconds(1))
        {
            Acquisition = lease
        };
        reservation.BeforeAcquire = () => reservation.CancelAsync();

        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());

        Assert.True(lease.Released);
        Assert.Equal(1, reservation.Cancellations);
    }

    [Fact]
    public void Reservation_base_validates_constructor_arguments_and_lost_exception_exposes_resource()
    {
        Assert.Throws<ArgumentException>(() => new TestReservation("", TimeSpan.FromMilliseconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TestReservation("orders:queue", TimeSpan.Zero));

        var exception = new PangoLeaseReservationLostException("orders:queue");
        Assert.Equal("orders:queue", exception.Resource);
    }

    private static PangoLeaseOptions NewOptions() => new()
    {
        RetryInterval = TimeSpan.FromMilliseconds(5),
        ReservationDuration = TimeSpan.FromSeconds(10)
    };

    private sealed class TestReservation : PangoLeaseReservationBase
    {
        public TestReservation(string resource, TimeSpan retryInterval)
            : base(resource, retryInterval)
        {
        }

        public TaskCompletionSource Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IPangoLease? Acquisition { get; init; }

        public Func<ValueTask>? BeforeAcquire { get; set; }

        public int Cancellations { get; private set; }

        protected override async ValueTask<IPangoLease?> TryAcquireCoreAsync(CancellationToken cancellationToken)
        {
            if (BeforeAcquire is not null)
            {
                await BeforeAcquire().ConfigureAwait(false);
            }

            return Acquisition;
        }

        protected override ValueTask<bool> RenewCoreAsync(CancellationToken cancellationToken)
        {
            Renewed.TrySetResult();
            return ValueTask.FromResult(true);
        }

        protected override ValueTask CancelCoreAsync(CancellationToken cancellationToken)
        {
            Cancellations++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestLease : IPangoLease
    {
        public TestLease(string resource, long fencingToken)
        {
            Resource = resource;
            FencingToken = fencingToken;
        }

        public string Resource { get; }

        public bool IsHeld => !Released;

        public long FencingToken { get; }

        public CancellationToken LostToken => CancellationToken.None;

        public bool Released { get; private set; }

        public ValueTask RenewAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ReleaseAsync(CancellationToken cancellationToken = default)
        {
            Released = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ReleaseAsync();
    }
}
