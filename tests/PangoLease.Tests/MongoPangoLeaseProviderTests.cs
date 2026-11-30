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

internal sealed class FakeMongoLeaseStore : IMongoLeaseStore
{
    public MongoLeaseAcquisition? Acquisition { get; init; }

    public bool Renewed { get; init; } = true;

    public bool Released { get; init; } = true;

    public int GuaranteeChecks { get; private set; }

    public ValueTask EnsureGuaranteeAsync(CancellationToken cancellationToken)
    {
        GuaranteeChecks++;
        return ValueTask.CompletedTask;
    }

    public ValueTask<MongoLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Acquisition);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Renewed);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) => ValueTask.FromResult(Released);
}
