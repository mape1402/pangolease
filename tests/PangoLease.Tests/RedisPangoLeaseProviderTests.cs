using Microsoft.Extensions.Time.Testing;
using Moq;
using PangoLease.Redis;
using StackExchange.Redis;

namespace PangoLease.Tests;

public sealed class RedisPangoLeaseProviderTests
{
    [Fact]
    public async Task TryAcquireAsync_returns_a_held_lease_with_the_store_fencing_token()
    {
        var store = new FakeRedisLeaseStore { Acquisition = new("owner", 42) };
        var provider = new RedisPangoLeaseProvider(store);

        await using var lease = await provider.TryAcquireAsync("orders:1");

        Assert.NotNull(lease);
        Assert.True(lease.IsHeld);
        Assert.Equal(42, lease.FencingToken);
    }

    [Fact]
    public async Task TryAcquireAsync_returns_null_when_redis_denies_the_lease()
    {
        var provider = new RedisPangoLeaseProvider(new FakeRedisLeaseStore());

        var lease = await provider.TryAcquireAsync("orders:1");

        Assert.Null(lease);
    }

    [Fact]
    public async Task TryAcquireAsync_retries_until_redis_grants_or_the_caller_cancels()
    {
        var successfulStore = new FakeRedisLeaseStore();
        successfulStore.Acquisitions.Enqueue(null);
        successfulStore.Acquisitions.Enqueue(new RedisLeaseAcquisition("owner", 43));
        var provider = new RedisPangoLeaseProvider(successfulStore);
        var options = new PangoLeaseOptions
        {
            AcquisitionTimeout = TimeSpan.FromSeconds(1),
            RetryInterval = TimeSpan.FromMilliseconds(1)
        };

        await using var lease = await provider.TryAcquireAsync("orders:1", options);

        Assert.Equal(43, lease!.FencingToken);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        var waitingProvider = new RedisPangoLeaseProvider(new FakeRedisLeaseStore());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await waitingProvider.TryAcquireAsync(
                "orders:2",
                new PangoLeaseOptions
                {
                    AcquisitionTimeout = Timeout.InfiniteTimeSpan,
                    RetryInterval = TimeSpan.FromMilliseconds(1)
                },
                cancellation.Token));
    }

    [Fact]
    public async Task TryAcquireAsync_returns_null_at_the_bounded_redis_deadline()
    {
        var clock = new FakeTimeProvider();
        var provider = new RedisPangoLeaseProvider(new FakeRedisLeaseStore(), clock);
        var pending = provider.TryAcquireAsync(
            "orders:1",
            new PangoLeaseOptions
            {
                AcquisitionTimeout = TimeSpan.FromMilliseconds(10),
                RetryInterval = TimeSpan.FromSeconds(1)
            }).AsTask();

        clock.Advance(TimeSpan.FromMilliseconds(10));

        Assert.Null(await pending);
    }

    [Fact]
    public async Task RenewAsync_marks_the_lease_lost_when_redis_rejects_the_owner()
    {
        var store = new FakeRedisLeaseStore { Acquisition = new("owner", 42), Renewed = false };
        var provider = new RedisPangoLeaseProvider(store);
        var lease = await provider.TryAcquireAsync("orders:1");

        await Assert.ThrowsAsync<PangoLeaseLostException>(async () => await lease!.RenewAsync());

        Assert.False(lease!.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReleaseAsync_marks_the_lease_lost_when_redis_no_longer_has_the_owner()
    {
        var store = new FakeRedisLeaseStore { Acquisition = new("owner", 42), Released = false };
        var provider = new RedisPangoLeaseProvider(store);
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Expiration_cancels_the_lost_token()
    {
        var clock = new FakeTimeProvider();
        var store = new FakeRedisLeaseStore { Acquisition = new("owner", 42) };
        var provider = new RedisPangoLeaseProvider(store, clock);
        var lease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.False(lease!.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task RenewAsync_extends_a_redis_lease()
    {
        var clock = new FakeTimeProvider();
        var provider = new RedisPangoLeaseProvider(new FakeRedisLeaseStore { Acquisition = new("owner", 42) }, clock);
        await using var lease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(5));
        await lease!.RenewAsync();
        clock.Advance(TimeSpan.FromSeconds(6));

        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task ReleaseAsync_is_idempotent_for_a_redis_lease()
    {
        var provider = new RedisPangoLeaseProvider(new FakeRedisLeaseStore { Acquisition = new("owner", 42) });
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.ReleaseAsync();
        await lease.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.False(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReserveAsync_creates_a_durable_reservation_and_acquires_its_fencing_token()
    {
        var store = new FakeRedisLeaseStore { ReservationAcquisition = new("reservation", 84) };
        var provider = new RedisPangoLeaseProvider(store);
        var options = new PangoLeaseOptions { RetryInterval = TimeSpan.FromMilliseconds(1) };

        await using var reservation = await provider.ReserveAsync("orders:1", options);
        await using var lease = await reservation.AcquireAsync();

        Assert.Equal(1, store.ReservationsCreated);
        Assert.Equal(84, lease.FencingToken);
        Assert.False(reservation.IsPending);
    }

    [Fact]
    public async Task Reservation_acquisition_reports_loss_and_cancels_when_redis_no_longer_knows_the_ticket()
    {
        var store = new FakeRedisLeaseStore { ReservationRenewed = false };
        var provider = new RedisPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync("orders:1");

        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());

        Assert.Equal(1, store.ReservationsCanceled);
    }

    [Fact]
    public async Task Reservation_acquisition_handles_a_waiting_redis_ticket_before_it_is_lost()
    {
        var store = new FakeRedisLeaseStore { ReservationRenewed = false };
        store.ReservationRenewals.Enqueue(true);
        var provider = new RedisPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync(
            "orders:1",
            new PangoLeaseOptions { RetryInterval = TimeSpan.FromMilliseconds(1) });

        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());
    }

    [Fact]
    public async Task ReserveAsync_reports_when_a_custom_redis_store_has_no_reservation_capability()
    {
        var provider = new RedisPangoLeaseProvider(new LeaseOnlyRedisStore());

        await Assert.ThrowsAsync<NotSupportedException>(async () => await provider.ReserveAsync("orders:1"));
    }

    [Fact]
    public async Task RedisLeaseStore_acquires_with_hashed_cluster_keys_and_a_fencing_token()
    {
        var database = new Mock<IDatabase>();
        RedisKey[]? keys = null;
        RedisValue[]? values = null;
        database
            .Setup(x => x.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
            .Callback<string, RedisKey[], RedisValue[], CommandFlags>((_, suppliedKeys, suppliedValues, _) =>
            {
                keys = suppliedKeys;
                values = suppliedValues;
            })
            .ReturnsAsync(RedisResult.Create([
                RedisResult.Create((RedisValue)1),
                RedisResult.Create((RedisValue)7)]));
        var store = new RedisLeaseStore(database.Object, "pangolease-test");

        var lease = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.NotNull(lease);
        Assert.Equal(7, lease.Value.FencingToken);
        Assert.Equal(4, keys!.Length);
        Assert.Contains("{", keys[0].ToString());
        Assert.Equal(2, values!.Length);
        Assert.Equal(15_000, (long)values[0]);
    }

    [Fact]
    public async Task RedisLeaseStore_returns_null_for_an_existing_or_malformed_result()
    {
        var database = new Mock<IDatabase>();
        database
            .SetupSequence(x => x.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
            .ReturnsAsync(RedisResult.Create([
                RedisResult.Create((RedisValue)0),
                RedisResult.Create((RedisValue)0)]))
            .ReturnsAsync(RedisResult.Create([RedisResult.Create((RedisValue)1)]));
        var store = new RedisLeaseStore(database.Object, "pangolease-test");

        var denied = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);
        var malformed = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.Null(denied);
        Assert.Null(malformed);
    }

    [Fact]
    public async Task RedisLeaseStore_renews_and_releases_only_when_redis_confirms_the_owner()
    {
        var database = new Mock<IDatabase>();
        database
            .SetupSequence(x => x.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
            .ReturnsAsync(RedisResult.Create((RedisValue)1))
            .ReturnsAsync(RedisResult.Create((RedisValue)0));
        var store = new RedisLeaseStore(database.Object, "pangolease-test");

        var renewed = await store.RenewAsync("orders:1", "owner", TimeSpan.FromSeconds(15), CancellationToken.None);
        var released = await store.ReleaseAsync("orders:1", "owner", CancellationToken.None);

        Assert.True(renewed);
        Assert.False(released);
    }

    [Fact]
    public async Task RedisLeaseStore_uses_atomic_scripts_for_reservation_lifecycle()
    {
        var database = new Mock<IDatabase>();
        database
            .SetupSequence(x => x.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
            .ReturnsAsync(RedisResult.Create((RedisValue)1))
            .ReturnsAsync(RedisResult.Create([
                RedisResult.Create((RedisValue)1),
                RedisResult.Create((RedisValue)9)]))
            .ReturnsAsync(RedisResult.Create((RedisValue)1))
            .ReturnsAsync(RedisResult.Create((RedisValue)1));
        var store = new RedisLeaseStore(database.Object, "pangolease-test");

        await store.ReserveAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var acquisition = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var renewed = await store.RenewReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        await store.CancelReservationAsync("orders:1", "reservation", CancellationToken.None);

        Assert.Equal(new RedisLeaseAcquisition("reservation", 9), acquisition);
        Assert.True(renewed);
        database.Verify(x => x.ScriptEvaluateAsync(
            It.IsAny<string>(),
            It.IsAny<RedisKey[]>(),
            It.IsAny<RedisValue[]>(),
            CommandFlags.None), Times.Exactly(4));
    }

    [Fact]
    public async Task RedisLeaseStore_denies_malformed_or_missing_reservation_results()
    {
        var database = new Mock<IDatabase>();
        database
            .SetupSequence(x => x.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
            .ReturnsAsync((RedisResult)null!)
            .ReturnsAsync(RedisResult.Create([RedisResult.Create((RedisValue)1)]))
            .ReturnsAsync(RedisResult.Create([
                RedisResult.Create((RedisValue)0),
                RedisResult.Create((RedisValue)0)]));
        var store = new RedisLeaseStore(database.Object, "pangolease-test");

        var missing = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var malformed = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var denied = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.Null(missing);
        Assert.Null(malformed);
        Assert.Null(denied);
    }

    [Fact]
    public async Task RedisProvider_uses_the_connection_multiplexer_constructor()
    {
        var database = new Mock<IDatabase>();
        database
            .SetupSequence(x => x.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
            .ReturnsAsync(RedisResult.Create([
                RedisResult.Create((RedisValue)1),
                RedisResult.Create((RedisValue)1)]))
            .ReturnsAsync(RedisResult.Create((RedisValue)1));
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(database.Object);
        var provider = new RedisPangoLeaseProvider(multiplexer.Object);

        await using var lease = await provider.TryAcquireAsync("orders:1");

        Assert.NotNull(lease);
    }

    [Fact]
    public async Task RedisLease_ignores_stale_expiration_callbacks_and_rejects_renewal_after_release()
    {
        var clock = new ManualTimeProvider();
        var provider = new RedisPangoLeaseProvider(new FakeRedisLeaseStore { Acquisition = new("owner", 1) }, clock);
        var lease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(5));
        await lease!.RenewAsync();
        clock.FireLatestTimer();
        Assert.True(lease.IsHeld);

        await lease.ReleaseAsync();
        clock.FireLatestTimer();
        await Assert.ThrowsAsync<PangoLeaseLostException>(async () => await lease.RenewAsync());
    }

    [Fact]
    public void Redis_constructors_reject_null_dependencies_and_empty_prefixes()
    {
        Assert.Throws<ArgumentNullException>(() => new RedisPangoLeaseProvider((IRedisLeaseStore)null!));
        Assert.Throws<ArgumentNullException>(() => new RedisLeaseStore((IConnectionMultiplexer)null!, "prefix"));
        Assert.Throws<ArgumentNullException>(() => new RedisLeaseStore((IDatabase)null!, "prefix"));
        Assert.Throws<ArgumentException>(() => new RedisLeaseStore(new Mock<IDatabase>().Object, ""));
    }
}

internal sealed class FakeRedisLeaseStore : IRedisLeaseStore, IRedisLeaseReservationStore
{
    public RedisLeaseAcquisition? Acquisition { get; init; }

    public Queue<RedisLeaseAcquisition?> Acquisitions { get; } = new();

    public bool Renewed { get; init; } = true;

    public bool Released { get; init; } = true;

    public RedisLeaseAcquisition? ReservationAcquisition { get; init; }

    public bool ReservationRenewed { get; init; } = true;

    public Queue<bool> ReservationRenewals { get; } = new();

    public int ReservationsCreated { get; private set; }

    public int ReservationsCanceled { get; private set; }

    public ValueTask<RedisLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Acquisitions.Count > 0 ? Acquisitions.Dequeue() : Acquisition);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Renewed);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) => ValueTask.FromResult(Released);

    public ValueTask ReserveAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken)
    {
        ReservationsCreated++;
        return ValueTask.CompletedTask;
    }

    public ValueTask<RedisLeaseAcquisition?> TryAcquireReservationAsync(string resource, string reservationId, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ReservationAcquisition);

    public ValueTask<bool> RenewReservationAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ReservationRenewals.Count > 0 ? ReservationRenewals.Dequeue() : ReservationRenewed);

    public ValueTask CancelReservationAsync(string resource, string reservationId, CancellationToken cancellationToken)
    {
        ReservationsCanceled++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class LeaseOnlyRedisStore : IRedisLeaseStore
{
    public ValueTask<RedisLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult<RedisLeaseAcquisition?>(null);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);
}
