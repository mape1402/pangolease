using PangoLease.Redis;
using PangoLease.SqlServer;
using StackExchange.Redis;
using Xunit.Sdk;

namespace PangoLease.FunctionalTests;

public sealed class DistributedProviderFunctionalTests
{
    [RedisFact]
    public async Task Redis_allows_one_owner_and_increments_the_fencing_token()
    {
        using var multiplexer = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("PANGOLEASE_REDIS_CONNECTION_STRING")!);
        var provider = new RedisPangoLeaseProvider(multiplexer, $"pangolease:functional:{Guid.NewGuid():N}");
        var resource = "orders:1";
        var first = await provider.TryAcquireAsync(resource);
        var denied = await provider.TryAcquireAsync(resource);

        Assert.NotNull(first);
        Assert.Null(denied);

        await first!.ReleaseAsync();
        await using var second = await provider.TryAcquireAsync(resource);

        Assert.NotNull(second);
        Assert.True(second.FencingToken > first.FencingToken);
    }

    [SqlServerFact]
    public async Task SqlServer_allows_one_owner_and_increments_the_fencing_token()
    {
        var connectionString = Environment.GetEnvironmentVariable("PANGOLEASE_SQLSERVER_CONNECTION_STRING")!;
        await SqlServerPangoLeaseSchema.EnsureCreatedAsync(connectionString);
        var provider = new SqlServerPangoLeaseProvider(connectionString);
        var resource = $"functional:{Guid.NewGuid():N}";
        var first = await provider.TryAcquireAsync(resource);
        var denied = await provider.TryAcquireAsync(resource);

        Assert.NotNull(first);
        Assert.Null(denied);

        await first!.ReleaseAsync();
        await using var second = await provider.TryAcquireAsync(resource);

        Assert.NotNull(second);
        Assert.True(second.FencingToken > first.FencingToken);
    }
}

public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANGOLEASE_REDIS_CONNECTION_STRING")))
        {
            Skip = "Set PANGOLEASE_REDIS_CONNECTION_STRING to run Redis functional tests.";
        }
    }
}

public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANGOLEASE_SQLSERVER_CONNECTION_STRING")))
        {
            Skip = "Set PANGOLEASE_SQLSERVER_CONNECTION_STRING to run SQL Server functional tests.";
        }
    }
}
