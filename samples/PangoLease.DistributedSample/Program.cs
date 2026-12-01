using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using PangoLease;
using PangoLease.DependencyInjection;
using PangoLease.MongoDB;
using PangoLease.Postgres;
using PangoLease.Redis;
using PangoLease.SqlServer;
using StackExchange.Redis;

var redisConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_REDIS_CONNECTION_STRING");
var sqlServerConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_SQLSERVER_CONNECTION_STRING");
var postgresConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_POSTGRES_CONNECTION_STRING");
var mongoConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_CONNECTION_STRING");
var mongoDatabaseName = Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_DATABASE") ?? "PangoLeaseSample";
var mongoMajorityReplicaSet = string.Equals(
    Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_MAJORITY_REPLICA_SET"),
    "true",
    StringComparison.OrdinalIgnoreCase);
var useQueue = args.Contains("--queue", StringComparer.OrdinalIgnoreCase);

if (string.IsNullOrWhiteSpace(redisConnectionString)
    && string.IsNullOrWhiteSpace(sqlServerConnectionString)
    && string.IsNullOrWhiteSpace(postgresConnectionString)
    && string.IsNullOrWhiteSpace(mongoConnectionString))
{
    Console.WriteLine("Set PANGOLEASE_MONGODB_CONNECTION_STRING, PANGOLEASE_POSTGRES_CONNECTION_STRING, PANGOLEASE_REDIS_CONNECTION_STRING, and/or PANGOLEASE_SQLSERVER_CONNECTION_STRING to run this sample.");
    return;
}

if (!string.IsNullOrWhiteSpace(mongoConnectionString))
{
    var database = new MongoClient(mongoConnectionString).GetDatabase(mongoDatabaseName);
    var services = new ServiceCollection();
    services.AddPangoLeaseMongoDB(
        database,
        providerOptions: new MongoPangoLeaseProviderOptions
        {
            Guarantee = mongoMajorityReplicaSet
                ? MongoPangoLeaseGuarantee.MajorityReplicaSet
                : MongoPangoLeaseGuarantee.Standard
        });
    using var serviceProvider = services.BuildServiceProvider();
    await RunAsync("MongoDB", serviceProvider.GetRequiredService<IPangoLeaseProvider>(), useQueue);
}

if (!string.IsNullOrWhiteSpace(redisConnectionString))
{
    using var multiplexer = await ConnectionMultiplexer.ConnectAsync(redisConnectionString);
    var services = new ServiceCollection();
    services.AddPangoLeaseRedis(multiplexer);
    using var serviceProvider = services.BuildServiceProvider();
    await RunAsync("Redis", serviceProvider.GetRequiredService<IPangoLeaseProvider>(), useQueue);
}

if (!string.IsNullOrWhiteSpace(sqlServerConnectionString))
{
    await SqlServerPangoLeaseSchema.EnsureCreatedAsync(sqlServerConnectionString);
    var services = new ServiceCollection();
    services.AddPangoLeaseSqlServer(sqlServerConnectionString);
    using var serviceProvider = services.BuildServiceProvider();
    await RunAsync("SQL Server", serviceProvider.GetRequiredService<IPangoLeaseProvider>(), useQueue);
}

if (!string.IsNullOrWhiteSpace(postgresConnectionString))
{
    await PostgresPangoLeaseSchema.EnsureCreatedAsync(postgresConnectionString);
    var services = new ServiceCollection();
    services.AddPangoLeasePostgres(postgresConnectionString);
    using var serviceProvider = services.BuildServiceProvider();
    await RunAsync("PostgreSQL", serviceProvider.GetRequiredService<IPangoLeaseProvider>(), useQueue);
}

static async Task RunAsync(string backend, IPangoLeaseProvider provider, bool useQueue)
{
    const string resource = "samples:distributed-job";
    var options = new PangoLeaseOptions
    {
        LeaseDuration = TimeSpan.FromSeconds(30),
        RetryInterval = TimeSpan.FromMilliseconds(100),
        ReservationDuration = TimeSpan.FromMinutes(2)
    };

    if (useQueue && provider is IPangoLeaseReservationProvider reservationProvider)
    {
        await using var reservation = await reservationProvider.ReserveAsync(resource, options);
        await using var lease = await reservation.AcquireAsync();
        Console.WriteLine($"{backend}: queue head acquired fencing token {lease.FencingToken}.");
        return;
    }

    await using var immediateLease = await provider.TryAcquireAsync(resource, options);
    Console.WriteLine(immediateLease is null
        ? $"{backend}: another participant holds the lease."
        : $"{backend}: acquired fencing token {immediateLease.FencingToken}.");
}
