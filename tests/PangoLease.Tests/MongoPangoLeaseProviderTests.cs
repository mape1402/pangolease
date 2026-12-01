using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using PangoLease.MongoDB;

namespace PangoLease.Tests;

public sealed class MongoPangoLeaseProviderTests
{
    [Fact]
    public async Task TryAcquireAsync_returns_a_held_lease_with_the_store_fencing_token()
    {
        var store = new FakeMongoLeaseStore { Acquisition = new("owner", 31) };
        var provider = new MongoPangoLeaseProvider(store);

        await using var lease = await provider.TryAcquireAsync("orders:1");

        Assert.NotNull(lease);
        Assert.True(lease.IsHeld);
        Assert.Equal(31, lease.FencingToken);
        Assert.Equal(1, store.GuaranteeChecks);
    }

    [Fact]
    public async Task TryAcquireAsync_returns_null_when_mongodb_denies_the_lease()
    {
        var provider = new MongoPangoLeaseProvider(new FakeMongoLeaseStore());

        var lease = await provider.TryAcquireAsync("orders:1");

        Assert.Null(lease);
    }

    [Fact]
    public async Task TryAcquireAsync_retries_until_mongodb_grants_or_the_caller_cancels()
    {
        var successfulStore = new FakeMongoLeaseStore();
        successfulStore.Acquisitions.Enqueue(null);
        successfulStore.Acquisitions.Enqueue(new MongoLeaseAcquisition("owner", 43));
        var provider = new MongoPangoLeaseProvider(successfulStore);
        var options = new PangoLeaseOptions
        {
            AcquisitionTimeout = TimeSpan.FromSeconds(1),
            RetryInterval = TimeSpan.FromMilliseconds(1)
        };

        await using var lease = await provider.TryAcquireAsync("orders:1", options);

        Assert.Equal(43, lease!.FencingToken);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        var waitingProvider = new MongoPangoLeaseProvider(new FakeMongoLeaseStore());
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
    public async Task TryAcquireAsync_returns_null_at_the_bounded_mongodb_deadline()
    {
        var clock = new FakeTimeProvider();
        var provider = new MongoPangoLeaseProvider(new FakeMongoLeaseStore(), clock);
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
    public async Task RenewAsync_marks_the_lease_lost_when_mongodb_rejects_the_owner()
    {
        var store = new FakeMongoLeaseStore { Acquisition = new("owner", 31), Renewed = false };
        var provider = new MongoPangoLeaseProvider(store);
        var lease = await provider.TryAcquireAsync("orders:1");

        await Assert.ThrowsAsync<PangoLeaseLostException>(async () => await lease!.RenewAsync());

        Assert.False(lease!.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReleaseAsync_marks_the_lease_lost_when_mongodb_no_longer_has_the_owner()
    {
        var store = new FakeMongoLeaseStore { Acquisition = new("owner", 31), Released = false };
        var provider = new MongoPangoLeaseProvider(store);
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Expiration_cancels_the_lost_token()
    {
        var clock = new FakeTimeProvider();
        var provider = new MongoPangoLeaseProvider(new FakeMongoLeaseStore { Acquisition = new("owner", 31) }, clock);
        var lease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.False(lease!.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task RenewAsync_extends_a_mongodb_lease()
    {
        var clock = new FakeTimeProvider();
        var provider = new MongoPangoLeaseProvider(new FakeMongoLeaseStore { Acquisition = new("owner", 31) }, clock);
        await using var lease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(5));
        await lease!.RenewAsync();
        clock.Advance(TimeSpan.FromSeconds(6));

        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task ReleaseAsync_is_idempotent_for_a_mongodb_lease()
    {
        var provider = new MongoPangoLeaseProvider(new FakeMongoLeaseStore { Acquisition = new("owner", 31) });
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.ReleaseAsync();
        await lease.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.False(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReserveAsync_creates_a_durable_reservation_and_acquires_its_fencing_token()
    {
        var store = new FakeMongoLeaseStore { ReservationAcquisition = new("reservation", 84) };
        var provider = new MongoPangoLeaseProvider(store);
        var options = new PangoLeaseOptions { RetryInterval = TimeSpan.FromMilliseconds(1) };

        await using var reservation = await provider.ReserveAsync("orders:1", options);
        await using var lease = await reservation.AcquireAsync();

        Assert.Equal(1, store.ReservationsCreated);
        Assert.Equal(84, lease.FencingToken);
        Assert.False(reservation.IsPending);
        Assert.Equal(1, store.GuaranteeChecks);
    }

    [Fact]
    public async Task Reservation_acquisition_reports_loss_when_mongodb_no_longer_knows_the_ticket()
    {
        var store = new FakeMongoLeaseStore { ReservationRenewed = false };
        var provider = new MongoPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync("orders:1");

        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());

        Assert.Equal(1, store.ReservationsCanceled);
    }

    [Fact]
    public async Task Reservation_acquisition_handles_a_waiting_mongodb_ticket_before_it_is_lost()
    {
        var store = new FakeMongoLeaseStore { ReservationRenewed = false };
        store.ReservationRenewals.Enqueue(true);
        var provider = new MongoPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync(
            "orders:1",
            new PangoLeaseOptions { RetryInterval = TimeSpan.FromMilliseconds(1) });

        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());
    }

    [Fact]
    public async Task ReserveAsync_reports_when_a_custom_mongodb_store_has_no_reservation_capability()
    {
        var provider = new MongoPangoLeaseProvider(new LeaseOnlyMongoStore());

        await Assert.ThrowsAsync<NotSupportedException>(async () => await provider.ReserveAsync("orders:1"));
    }

    [Fact]
    public async Task MongoLeaseStore_acquires_when_the_atomic_update_returns_the_new_owner()
    {
        var (database, collection) = CreateStoreMocks();
        collection
            .Setup(x => x.FindOneAndUpdateAsync<MongoLeaseDocument>(
                It.IsAny<FilterDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateDefinition<MongoLeaseDocument>>(),
                It.IsAny<FindOneAndUpdateOptions<MongoLeaseDocument, MongoLeaseDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MongoLeaseDocument { Resource = "orders:1", OwnerId = "owner", FencingToken = 14 });
        var store = new MongoLeaseStore(database.Object, "leases", null, () => "owner");

        var acquisition = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.Equal(new MongoLeaseAcquisition("owner", 14), acquisition);
        collection.Verify(x => x.FindOneAndUpdateAsync<MongoLeaseDocument>(
            It.IsAny<FilterDefinition<MongoLeaseDocument>>(),
            It.IsAny<UpdateDefinition<MongoLeaseDocument>>(),
            It.IsAny<FindOneAndUpdateOptions<MongoLeaseDocument, MongoLeaseDocument>>(),
            CancellationToken.None));
    }

    [Fact]
    public async Task MongoLeaseStore_denies_when_the_atomic_update_returns_another_or_no_owner()
    {
        var (database, collection) = CreateStoreMocks();
        collection
            .SetupSequence(x => x.FindOneAndUpdateAsync<MongoLeaseDocument>(
                It.IsAny<FilterDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateDefinition<MongoLeaseDocument>>(),
                It.IsAny<FindOneAndUpdateOptions<MongoLeaseDocument, MongoLeaseDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MongoLeaseDocument { OwnerId = "other" })
            .Returns(Task.FromResult<MongoLeaseDocument>(null!));
        var store = new MongoLeaseStore(database.Object, "leases", null, () => "owner");

        var occupied = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);
        var missing = await store.TryAcquireAsync("orders:2", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.Null(occupied);
        Assert.Null(missing);
    }

    [Fact]
    public async Task MongoLeaseStore_renews_and_releases_only_when_mongodb_confirms_the_owner()
    {
        var (database, collection) = CreateStoreMocks();
        collection
            .SetupSequence(x => x.FindOneAndUpdateAsync<MongoLeaseDocument>(
                It.IsAny<FilterDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateDefinition<MongoLeaseDocument>>(),
                It.IsAny<FindOneAndUpdateOptions<MongoLeaseDocument, MongoLeaseDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MongoLeaseDocument { OwnerId = "owner" })
            .Returns(Task.FromResult<MongoLeaseDocument>(null!));
        collection
            .SetupSequence(x => x.UpdateOneAsync(
                It.IsAny<FilterDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null))
            .ReturnsAsync(new UpdateResult.Acknowledged(0, 0, null));
        var store = new MongoLeaseStore(database.Object, "leases", null);

        var renewed = await store.RenewAsync("orders:1", "owner", TimeSpan.FromSeconds(15), CancellationToken.None);
        var deniedRenewal = await store.RenewAsync("orders:1", "owner", TimeSpan.FromSeconds(15), CancellationToken.None);
        var released = await store.ReleaseAsync("orders:1", "owner", CancellationToken.None);
        var deniedRelease = await store.ReleaseAsync("orders:1", "owner", CancellationToken.None);

        Assert.True(renewed);
        Assert.False(deniedRenewal);
        Assert.True(released);
        Assert.False(deniedRelease);
    }

    [Fact]
    public async Task MongoLeaseStore_manages_reservation_lifecycle_with_atomic_document_updates()
    {
        var (database, collection) = CreateStoreMocks();
        collection
            .SetupSequence(x => x.FindOneAndUpdateAsync<MongoLeaseDocument>(
                It.IsAny<FilterDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateDefinition<MongoLeaseDocument>>(),
                It.IsAny<FindOneAndUpdateOptions<MongoLeaseDocument, MongoLeaseDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MongoLeaseDocument())
            .ReturnsAsync(new MongoLeaseDocument { OwnerId = "reservation", FencingToken = 11 });
        collection
            .SetupSequence(x => x.UpdateOneAsync(
                It.IsAny<FilterDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        var store = new MongoLeaseStore(database.Object, "leases", null);

        await store.ReserveAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var acquisition = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var renewed = await store.RenewReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        await store.CancelReservationAsync("orders:1", "reservation", CancellationToken.None);

        Assert.Equal(new MongoLeaseAcquisition("reservation", 11), acquisition);
        Assert.True(renewed);
    }

    [Fact]
    public async Task MongoLeaseStore_denies_a_reservation_when_its_atomic_result_is_missing_or_owned_by_another_ticket()
    {
        var (database, collection) = CreateStoreMocks();
        collection
            .SetupSequence(x => x.FindOneAndUpdateAsync<MongoLeaseDocument>(
                It.IsAny<FilterDefinition<MongoLeaseDocument>>(),
                It.IsAny<UpdateDefinition<MongoLeaseDocument>>(),
                It.IsAny<FindOneAndUpdateOptions<MongoLeaseDocument, MongoLeaseDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MongoLeaseDocument { OwnerId = "other" })
            .Returns(Task.FromResult<MongoLeaseDocument>(null!));
        var store = new MongoLeaseStore(database.Object, "leases", null);

        var otherOwner = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var missing = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.Null(otherOwner);
        Assert.Null(missing);
    }

    [Fact]
    public async Task MongoLeaseStore_requires_a_replica_set_for_majority_guarantees()
    {
        var (database, _) = CreateStoreMocks();
        database
            .Setup(x => x.RunCommandAsync<BsonDocument>(
                It.IsAny<Command<BsonDocument>>(),
                It.IsAny<ReadPreference>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BsonDocument("ok", 1));
        var store = new MongoLeaseStore(
            database.Object,
            "leases",
            new MongoPangoLeaseProviderOptions { Guarantee = MongoPangoLeaseGuarantee.MajorityReplicaSet });

        await Assert.ThrowsAsync<MongoPangoLeaseConfigurationException>(
            async () => await store.EnsureGuaranteeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MongoLeaseStore_accepts_a_replica_set_for_majority_guarantees()
    {
        var (database, _) = CreateStoreMocks();
        database
            .Setup(x => x.RunCommandAsync<BsonDocument>(
                It.IsAny<Command<BsonDocument>>(),
                It.IsAny<ReadPreference>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BsonDocument("setName", "rs0"));
        var store = new MongoLeaseStore(
            database.Object,
            "leases",
            new MongoPangoLeaseProviderOptions { Guarantee = MongoPangoLeaseGuarantee.MajorityReplicaSet });

        await store.EnsureGuaranteeAsync(CancellationToken.None);
        await store.EnsureGuaranteeAsync(CancellationToken.None);

        database.Verify(x => x.RunCommandAsync<BsonDocument>(
            It.IsAny<Command<BsonDocument>>(),
            It.IsAny<ReadPreference>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MongoLeaseStore_allows_standard_guarantees_without_a_topology_check()
    {
        var (database, _) = CreateStoreMocks();
        var store = new MongoLeaseStore(database.Object, "leases", null);

        await store.EnsureGuaranteeAsync(CancellationToken.None);

        database.Verify(x => x.RunCommandAsync<BsonDocument>(
            It.IsAny<Command<BsonDocument>>(),
            It.IsAny<ReadPreference>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MongoLease_ignores_stale_expiration_callbacks_and_rejects_renewal_after_release()
    {
        var clock = new ManualTimeProvider();
        var provider = new MongoPangoLeaseProvider(new FakeMongoLeaseStore { Acquisition = new("owner", 1) }, clock);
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
    public void Mongo_constructors_validate_dependencies_options_and_connection_values()
    {
        var database = new Mock<IMongoDatabase>();

        Assert.Throws<ArgumentNullException>(() => new MongoPangoLeaseProvider((IMongoLeaseStore)null!));
        Assert.Throws<ArgumentNullException>(() => new MongoLeaseStore(null!, "leases", null));
        Assert.Throws<ArgumentException>(() => new MongoLeaseStore(database.Object, "", null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MongoLeaseStore(
            database.Object,
            "leases",
            new MongoPangoLeaseProviderOptions { Guarantee = (MongoPangoLeaseGuarantee)42 }));
        Assert.Throws<ArgumentException>(() => new MongoPangoLeaseProvider("", "pangolease"));
        Assert.Throws<ArgumentException>(() => new MongoPangoLeaseProvider("mongodb://localhost:27017", ""));
        _ = new MongoPangoLeaseProvider("mongodb://localhost:27017", "pangolease");
        Assert.Equal(default, new MongoLeaseDocument().ExpiresAtUtc);
        var reservation = new MongoLeaseReservationDocument
        {
            ReservationId = "reservation",
            Sequence = 1,
            ExpiresAtUtc = DateTime.UnixEpoch
        };
        var leaseDocument = new MongoLeaseDocument
        {
            NextReservationSequence = 1,
            Reservations = [reservation]
        };
        Assert.Equal("reservation", leaseDocument.Reservations.Single().ReservationId);
    }

    private static (Mock<IMongoDatabase> Database, Mock<IMongoCollection<MongoLeaseDocument>> Collection) CreateStoreMocks()
    {
        var database = new Mock<IMongoDatabase>();
        var collection = new Mock<IMongoCollection<MongoLeaseDocument>>();
        database
            .Setup(x => x.GetCollection<MongoLeaseDocument>("leases", It.IsAny<MongoCollectionSettings>()))
            .Returns(collection.Object);
        return (database, collection);
    }
}

internal sealed class FakeMongoLeaseStore : IMongoLeaseStore, IMongoLeaseReservationStore
{
    public MongoLeaseAcquisition? Acquisition { get; init; }

    public Queue<MongoLeaseAcquisition?> Acquisitions { get; } = new();

    public bool Renewed { get; init; } = true;

    public bool Released { get; init; } = true;

    public MongoLeaseAcquisition? ReservationAcquisition { get; init; }

    public bool ReservationRenewed { get; init; } = true;

    public Queue<bool> ReservationRenewals { get; } = new();

    public int ReservationsCreated { get; private set; }

    public int ReservationsCanceled { get; private set; }

    public int GuaranteeChecks { get; private set; }

    public ValueTask EnsureGuaranteeAsync(CancellationToken cancellationToken)
    {
        GuaranteeChecks++;
        return ValueTask.CompletedTask;
    }

    public ValueTask<MongoLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Acquisitions.Count > 0 ? Acquisitions.Dequeue() : Acquisition);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Renewed);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) => ValueTask.FromResult(Released);

    public ValueTask ReserveAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken)
    {
        ReservationsCreated++;
        return ValueTask.CompletedTask;
    }

    public ValueTask<MongoLeaseAcquisition?> TryAcquireReservationAsync(string resource, string reservationId, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ReservationAcquisition);

    public ValueTask<bool> RenewReservationAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ReservationRenewals.Count > 0 ? ReservationRenewals.Dequeue() : ReservationRenewed);

    public ValueTask CancelReservationAsync(string resource, string reservationId, CancellationToken cancellationToken)
    {
        ReservationsCanceled++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class LeaseOnlyMongoStore : IMongoLeaseStore
{
    public ValueTask EnsureGuaranteeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask<MongoLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult<MongoLeaseAcquisition?>(null);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);
}
