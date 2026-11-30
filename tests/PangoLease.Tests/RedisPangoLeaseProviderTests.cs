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
        Assert.Equal(2, keys!.Length);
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

internal sealed class FakeRedisLeaseStore : IRedisLeaseStore
{
    public RedisLeaseAcquisition? Acquisition { get; init; }

    public bool Renewed { get; init; } = true;

    public bool Released { get; init; } = true;

    public ValueTask<RedisLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Acquisition);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Renewed);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) => ValueTask.FromResult(Released);
}
