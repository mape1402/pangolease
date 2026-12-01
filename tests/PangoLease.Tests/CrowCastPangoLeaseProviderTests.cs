using CrowCast;
using CrowCast.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using PangoLease.CrowCast;
using PangoLease.Local;

namespace PangoLease.Tests;

public sealed class CrowCastPangoLeaseProviderTests
{
    [Fact]
    public async Task TryAcquireAsync_broadcasts_an_advisory_acquisition_without_changing_authority()
    {
        var messages = new List<PangoLeaseCrowCastEvent>();
        var crowCast = CreateCrowCast(messages);
        var clock = new FakeTimeProvider();
        IPangoLeaseProvider provider = new LocalPangoLeaseProvider().WithCrowCast(
            crowCast.Object,
            new PangoLeaseCrowCastOptions { TimeProvider = clock });

        await using var lease = await provider.TryAcquireAsync("orders:1");

        Assert.NotNull(lease);
        var message = Assert.Single(messages);
        Assert.Equal(PangoLeaseCrowCastLifecycle.Acquired, message.Lifecycle);
        Assert.Equal("orders:1", message.Resource);
        Assert.Equal(lease.FencingToken, message.FencingToken);
        Assert.Equal(clock.GetUtcNow(), message.OccurredAtUtc);
    }

    [Fact]
    public async Task Publication_failure_is_fail_open_for_a_granted_lease()
    {
        var crowCast = new Mock<ICrowCast>();
        crowCast.Setup(x => x.PublishToAllAsync(
                It.IsAny<PangoLeaseCrowCastEvent>(),
                It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromException(new InvalidOperationException("gossip unavailable")));
        IPangoLeaseProvider provider = new LocalPangoLeaseProvider().WithCrowCast(crowCast.Object);

        await using var lease = await provider.TryAcquireAsync("orders:1");

        Assert.NotNull(lease);
        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task Renew_and_release_broadcast_lifecycle_events()
    {
        var messages = new List<PangoLeaseCrowCastEvent>();
        var crowCast = CreateCrowCast(messages);
        IPangoLeaseProvider provider = new LocalPangoLeaseProvider().WithCrowCast(crowCast.Object);
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.RenewAsync();
        await lease.ReleaseAsync();
        await lease.ReleaseAsync();

        Assert.Equal(
            new[]
            {
                PangoLeaseCrowCastLifecycle.Acquired,
                PangoLeaseCrowCastLifecycle.Renewed,
                PangoLeaseCrowCastLifecycle.Released
            },
            messages.Select(message => message.Lifecycle));
    }

    [Fact]
    public async Task Lost_ownership_is_broadcast_once()
    {
        var messages = new List<PangoLeaseCrowCastEvent>();
        var crowCast = CreateCrowCast(messages);
        var lease = new TestLease("orders:1", 9);
        IPangoLeaseProvider provider = new TestProvider(lease).WithCrowCast(crowCast.Object);
        var observed = await provider.TryAcquireAsync("orders:1");

        lease.Lose();
        lease.Lose();

        Assert.NotNull(observed);
        Assert.True(observed!.LostToken.IsCancellationRequested);
        Assert.Single(messages.Where(message => message.Lifecycle == PangoLeaseCrowCastLifecycle.Lost));
    }

    [Fact]
    public async Task Reservations_broadcast_creation_acquisition_and_cancellation()
    {
        var messages = new List<PangoLeaseCrowCastEvent>();
        var crowCast = CreateCrowCast(messages);
        IPangoLeaseReservationProvider provider = new LocalPangoLeaseProvider().WithCrowCast(crowCast.Object);
        await using var acquiredReservation = await provider.ReserveAsync("orders:1");
        await using var lease = await acquiredReservation.AcquireAsync();
        await using var canceledReservation = await provider.ReserveAsync("orders:2");

        await canceledReservation.CancelAsync();
        await canceledReservation.CancelAsync();

        Assert.Equal(
            new[]
            {
                PangoLeaseCrowCastLifecycle.Reserved,
                PangoLeaseCrowCastLifecycle.Acquired,
                PangoLeaseCrowCastLifecycle.Reserved,
                PangoLeaseCrowCastLifecycle.ReservationCanceled
            },
            messages.Select(message => message.Lifecycle));
        Assert.False(canceledReservation.IsPending);
    }

    [Fact]
    public async Task Decorators_preserve_a_null_acquisition()
    {
        var crowCast = CreateCrowCast(new List<PangoLeaseCrowCastEvent>());
        IPangoLeaseProvider directProvider = new NullProvider().WithCrowCast(crowCast.Object);
        IPangoLeaseReservationProvider reservationProvider = new LocalPangoLeaseProvider().WithCrowCast(crowCast.Object);
        await using var held = await reservationProvider.TryAcquireAsync("orders:2");

        Assert.Null(await directProvider.TryAcquireAsync("orders:1"));
        Assert.Null(await reservationProvider.TryAcquireAsync("orders:2"));
    }

    [Fact]
    public void Lifecycle_message_registration_is_idempotent_and_validates_its_builder()
    {
        var services = new ServiceCollection();
        var builder = services.AddCrowCast();

        Assert.Same(builder, builder.AddPangoLeaseLifecycleMessages());
        Assert.Same(builder, builder.AddPangoLeaseLifecycleMessages());
        Assert.Throws<ArgumentNullException>(() => PangoLeaseCrowCastExtensions.AddPangoLeaseLifecycleMessages(null!));
    }

    [Fact]
    public void Decorators_reject_null_dependencies()
    {
        var crowCast = new Mock<ICrowCast>();
        Assert.Throws<ArgumentNullException>(() => new CrowCastPangoLeaseProvider(null!, crowCast.Object));
        Assert.Throws<ArgumentNullException>(() => new CrowCastPangoLeaseProvider(new LocalPangoLeaseProvider(), null!));
        Assert.Throws<ArgumentNullException>(() => new CrowCastPangoLeaseReservationProvider(null!, crowCast.Object));
        Assert.Throws<ArgumentNullException>(() => new CrowCastPangoLeaseReservationProvider(new LocalPangoLeaseProvider(), null!));
        Assert.Throws<ArgumentNullException>(() => new CrowCastPangoLeaseProvider(
            new LocalPangoLeaseProvider(),
            crowCast.Object,
            new PangoLeaseCrowCastOptions { TimeProvider = null! }));
    }

    private static Mock<ICrowCast> CreateCrowCast(ICollection<PangoLeaseCrowCastEvent> messages)
    {
        var crowCast = new Mock<ICrowCast>();
        crowCast.Setup(x => x.PublishToAllAsync(
                It.IsAny<PangoLeaseCrowCastEvent>(),
                It.IsAny<CancellationToken>()))
            .Callback<PangoLeaseCrowCastEvent, CancellationToken>((message, _) => messages.Add(message))
            .Returns(ValueTask.CompletedTask);
        return crowCast;
    }

    private sealed class TestProvider : IPangoLeaseProvider
    {
        private readonly IPangoLease _lease;

        public TestProvider(IPangoLease lease) => _lease = lease;

        public ValueTask<IPangoLease?> TryAcquireAsync(
            string resource,
            PangoLeaseOptions? options = null,
            CancellationToken cancellationToken = default) => ValueTask.FromResult<IPangoLease?>(_lease);
    }

    private sealed class NullProvider : IPangoLeaseProvider
    {
        public ValueTask<IPangoLease?> TryAcquireAsync(
            string resource,
            PangoLeaseOptions? options = null,
            CancellationToken cancellationToken = default) => ValueTask.FromResult<IPangoLease?>(null);
    }

    private sealed class TestLease : IPangoLease
    {
        private readonly CancellationTokenSource _lost = new();

        public TestLease(string resource, long fencingToken)
        {
            Resource = resource;
            FencingToken = fencingToken;
        }

        public string Resource { get; }

        public bool IsHeld { get; private set; } = true;

        public long FencingToken { get; }

        public CancellationToken LostToken => _lost.Token;

        public ValueTask RenewAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ReleaseAsync(CancellationToken cancellationToken = default)
        {
            IsHeld = false;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ReleaseAsync();

        public void Lose()
        {
            IsHeld = false;
            _lost.Cancel();
        }
    }
}
