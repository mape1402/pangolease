using PangoLease.Redis;
using PangoLease.SqlServer;
using StackExchange.Redis;

var redisConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_REDIS_CONNECTION_STRING");
var sqlServerConnectionString = Environment.GetEnvironmentVariable("PANGOLEASE_SQLSERVER_CONNECTION_STRING");

if (string.IsNullOrWhiteSpace(redisConnectionString) && string.IsNullOrWhiteSpace(sqlServerConnectionString))
{
    Console.WriteLine("Set PANGOLEASE_REDIS_CONNECTION_STRING and/or PANGOLEASE_SQLSERVER_CONNECTION_STRING to run this sample.");
    return;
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
