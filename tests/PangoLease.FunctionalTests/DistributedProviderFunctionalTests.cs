using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Npgsql;
using PangoLease.DependencyInjection;
using PangoLease.MongoDB;
using PangoLease.Postgres;
using PangoLease.Redis;
using PangoLease.SqlServer;
using StackExchange.Redis;
using Xunit.Sdk;

namespace PangoLease.FunctionalTests;

public sealed class DistributedProviderFunctionalTests
{
    [MongoFact]
    public async Task MongoDB_allows_one_owner_renews_and_increments_the_fencing_token()
    {
        var database = new MongoClient(Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_CONNECTION_STRING")!)
            .GetDatabase($"pangolease_functional_{Guid.NewGuid():N}");
        var provider = new MongoPangoLeaseProvider(database, $"leases_{Guid.NewGuid():N}");
        var resource = "orders:1";
        var first = await provider.TryAcquireAsync(resource);
        var denied = await provider.TryAcquireAsync(resource);

        Assert.NotNull(first);
        Assert.Null(denied);

        await first!.RenewAsync();
        await first.ReleaseAsync();
        await using var second = await provider.TryAcquireAsync(resource);

        Assert.NotNull(second);
        Assert.True(second.FencingToken > first.FencingToken);
    }

    [MongoReplicaSetFact]
    public async Task MongoDB_majority_replica_set_mode_acquires_a_real_lease()
    {
        var database = new MongoClient(Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_REPLICA_SET_CONNECTION_STRING")!)
            .GetDatabase($"pangolease_functional_{Guid.NewGuid():N}");
        var provider = new MongoPangoLeaseProvider(
            database,
            $"leases_{Guid.NewGuid():N}",
            new MongoPangoLeaseProviderOptions { Guarantee = MongoPangoLeaseGuarantee.MajorityReplicaSet });

        await using var lease = await provider.TryAcquireAsync("orders:1");

        Assert.NotNull(lease);
        Assert.True(lease.IsHeld);
    }

    [MongoFact]
    public async Task MongoDB_reservations_are_fifo_and_block_unreserved_bypass_attempts()
    {
        var database = new MongoClient(Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_CONNECTION_STRING")!)
            .GetDatabase($"pangolease_functional_{Guid.NewGuid():N}");
        var provider = new MongoPangoLeaseProvider(database, $"leases_{Guid.NewGuid():N}");
        var resource = "orders:queue";
        await using var holder = await provider.TryAcquireAsync(resource);
        await using var firstReservation = await provider.ReserveAsync(resource, QueueOptions());
        await using var secondReservation = await provider.ReserveAsync(resource, QueueOptions());

        Assert.Null(await provider.TryAcquireAsync(resource));
        var firstTask = firstReservation.AcquireAsync().AsTask();
        var secondTask = secondReservation.AcquireAsync().AsTask();
        await holder!.ReleaseAsync();

        await using var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(secondTask.IsCompleted);
        await first.ReleaseAsync();
        await using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(second.FencingToken > first.FencingToken);
    }

    [MongoStandaloneFact]
    public async Task MongoDB_majority_replica_set_mode_rejects_a_real_standalone_server()
    {
        var database = new MongoClient(Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_STANDALONE_CONNECTION_STRING")!)
            .GetDatabase($"pangolease_functional_{Guid.NewGuid():N}");
        var provider = new MongoPangoLeaseProvider(
            database,
            providerOptions: new MongoPangoLeaseProviderOptions
            {
                Guarantee = MongoPangoLeaseGuarantee.MajorityReplicaSet
            });

        await Assert.ThrowsAsync<MongoPangoLeaseConfigurationException>(
            async () => await provider.TryAcquireAsync("orders:1").AsTask());
    }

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

    [RedisFact]
    public async Task Redis_reservations_are_fifo_and_block_unreserved_bypass_attempts()
    {
        using var multiplexer = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("PANGOLEASE_REDIS_CONNECTION_STRING")!);
        var provider = new RedisPangoLeaseProvider(multiplexer, $"pangolease:functional:{Guid.NewGuid():N}");
        var resource = "orders:queue";
        await using var holder = await provider.TryAcquireAsync(resource);
        await using var firstReservation = await provider.ReserveAsync(resource, QueueOptions());
        await using var secondReservation = await provider.ReserveAsync(resource, QueueOptions());

        Assert.Null(await provider.TryAcquireAsync(resource));
        var firstTask = firstReservation.AcquireAsync().AsTask();
        var secondTask = secondReservation.AcquireAsync().AsTask();
        await holder!.ReleaseAsync();

        await using var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(secondTask.IsCompleted);
        await first.ReleaseAsync();
        await using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));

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

    [SqlServerFact]
    public async Task SqlServer_reservations_are_fifo_and_block_unreserved_bypass_attempts()
    {
        var connectionString = Environment.GetEnvironmentVariable("PANGOLEASE_SQLSERVER_CONNECTION_STRING")!;
        await SqlServerPangoLeaseSchema.EnsureCreatedAsync(connectionString);
        var provider = new SqlServerPangoLeaseProvider(connectionString);
        var resource = $"functional:{Guid.NewGuid():N}";
        await using var holder = await provider.TryAcquireAsync(resource);
        await using var firstReservation = await provider.ReserveAsync(resource, QueueOptions());
        await using var secondReservation = await provider.ReserveAsync(resource, QueueOptions());

        Assert.Null(await provider.TryAcquireAsync(resource));
        var firstTask = firstReservation.AcquireAsync().AsTask();
        var secondTask = secondReservation.AcquireAsync().AsTask();
        await holder!.ReleaseAsync();

        await using var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(secondTask.IsCompleted);
        await first.ReleaseAsync();
        await using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(second.FencingToken > first.FencingToken);
    }

    [PostgresFact]
    public async Task Postgres_allows_one_owner_renews_and_increments_the_fencing_token()
    {
        var connectionString = Environment.GetEnvironmentVariable("PANGOLEASE_POSTGRES_CONNECTION_STRING")!;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await PostgresPangoLeaseSchema.EnsureCreatedAsync(dataSource);
        using var serviceProvider = CreatePostgresServiceProvider(dataSource);
        var provider = serviceProvider.GetRequiredService<IPangoLeaseReservationProvider>();
        var resource = $"functional:{Guid.NewGuid():N}";
        var first = await provider.TryAcquireAsync(resource);
        var denied = await provider.TryAcquireAsync(resource);

        Assert.NotNull(first);
        Assert.Null(denied);

        await first!.RenewAsync();
        await first.ReleaseAsync();
        await using var second = await provider.TryAcquireAsync(resource);

        Assert.NotNull(second);
        Assert.True(second.FencingToken > first.FencingToken);
    }

    [PostgresFact]
    public async Task Postgres_reservations_are_fifo_and_block_unreserved_bypass_attempts()
    {
        var connectionString = Environment.GetEnvironmentVariable("PANGOLEASE_POSTGRES_CONNECTION_STRING")!;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await PostgresPangoLeaseSchema.EnsureCreatedAsync(dataSource);
        using var serviceProvider = CreatePostgresServiceProvider(dataSource);
        var provider = serviceProvider.GetRequiredService<IPangoLeaseReservationProvider>();
        var resource = $"functional:{Guid.NewGuid():N}";
        await using var holder = await provider.TryAcquireAsync(resource);
        await using var firstReservation = await provider.ReserveAsync(resource, QueueOptions());
        await using var secondReservation = await provider.ReserveAsync(resource, QueueOptions());

        Assert.Null(await provider.TryAcquireAsync(resource));
        var firstTask = firstReservation.AcquireAsync().AsTask();
        var secondTask = secondReservation.AcquireAsync().AsTask();
        await holder!.ReleaseAsync();

        await using var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(secondTask.IsCompleted);
        await first.ReleaseAsync();
        await using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(second.FencingToken > first.FencingToken);
    }

    private static PangoLeaseOptions QueueOptions() => new()
    {
        RetryInterval = TimeSpan.FromMilliseconds(25),
        ReservationDuration = TimeSpan.FromSeconds(20)
    };

    private static ServiceProvider CreatePostgresServiceProvider(NpgsqlDataSource dataSource)
    {
        var services = new ServiceCollection();
        services.AddSingleton(dataSource);
        services.AddPangoLeasePostgres();
        return services.BuildServiceProvider();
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

public sealed class MongoFactAttribute : FactAttribute
{
    public MongoFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_CONNECTION_STRING")))
        {
            Skip = "Set PANGOLEASE_MONGODB_CONNECTION_STRING to run MongoDB functional tests.";
        }
    }
}

public sealed class MongoReplicaSetFactAttribute : FactAttribute
{
    public MongoReplicaSetFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_REPLICA_SET_CONNECTION_STRING")))
        {
            Skip = "Set PANGOLEASE_MONGODB_REPLICA_SET_CONNECTION_STRING to run MongoDB replica set functional tests.";
        }
    }
}

public sealed class MongoStandaloneFactAttribute : FactAttribute
{
    public MongoStandaloneFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_STANDALONE_CONNECTION_STRING")))
        {
            Skip = "Set PANGOLEASE_MONGODB_STANDALONE_CONNECTION_STRING to run MongoDB standalone guarantee tests.";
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

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANGOLEASE_POSTGRES_CONNECTION_STRING")))
        {
            Skip = "Set PANGOLEASE_POSTGRES_CONNECTION_STRING to run PostgreSQL functional tests.";
        }
    }
}
