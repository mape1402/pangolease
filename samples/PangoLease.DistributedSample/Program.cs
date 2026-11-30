using MongoDB.Driver;
using PangoLease.MongoDB;
using PangoLease.Redis;
using PangoLease.SqlServer;
using StackExchange.Redis;

var redisConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_REDIS_CONNECTION_STRING");
var sqlServerConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_SQLSERVER_CONNECTION_STRING");
var mongoConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_CONNECTION_STRING");
var mongoDatabaseName = Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_DATABASE") ?? "PangoLeaseSample";
var mongoMajorityReplicaSet = string.Equals(
    Environment.GetEnvironmentVariable("PANGOLEASE_MONGODB_MAJORITY_REPLICA_SET"),
    "true",
    StringComparison.OrdinalIgnoreCase);

if (string.IsNullOrWhiteSpace(redisConnectionString)
    && string.IsNullOrWhiteSpace(sqlServerConnectionString)
    && string.IsNullOrWhiteSpace(mongoConnectionString))
{
    Console.WriteLine("Set PANGOLEASE_MONGODB_CONNECTION_STRING, PANGOLEASE_REDIS_CONNECTION_STRING, and/or PANGOLEASE_SQLSERVER_CONNECTION_STRING to run this sample.");
    return;
}

if (!string.IsNullOrWhiteSpace(mongoConnectionString))
{
    var database = new MongoClient(mongoConnectionString).GetDatabase(mongoDatabaseName);
    var provider = new MongoPangoLeaseProvider(
        database,
        providerOptions: new MongoPangoLeaseProviderOptions
        {
            Guarantee = mongoMajorityReplicaSet
                ? MongoPangoLeaseGuarantee.MajorityReplicaSet
                : MongoPangoLeaseGuarantee.Standard
        });
    await using var lease = await provider.TryAcquireAsync("samples:distributed-job");
    Console.WriteLine(lease is null
        ? "MongoDB: another participant holds the lease."
        : $"MongoDB: acquired fencing token {lease.FencingToken}.");
}

if (!string.IsNullOrWhiteSpace(redisConnectionString))
{
    using var multiplexer = await ConnectionMultiplexer.ConnectAsync(redisConnectionString);
    var provider = new RedisPangoLeaseProvider(multiplexer);
    await using var lease = await provider.TryAcquireAsync("samples:distributed-job");
    Console.WriteLine(lease is null
        ? "Redis: another participant holds the lease."
        : $"Redis: acquired fencing token {lease.FencingToken}.");
}

if (!string.IsNullOrWhiteSpace(sqlServerConnectionString))
{
    await SqlServerPangoLeaseSchema.EnsureCreatedAsync(sqlServerConnectionString);
    var provider = new SqlServerPangoLeaseProvider(sqlServerConnectionString);
    await using var lease = await provider.TryAcquireAsync("samples:distributed-job");
    Console.WriteLine(lease is null
        ? "SQL Server: another participant holds the lease."
        : $"SQL Server: acquired fencing token {lease.FencingToken}.");
}
