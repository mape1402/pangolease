using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace PangoLease.Redis;

/// <summary>
/// Coordinates distributed leases through Redis scripts.
/// </summary>
public sealed class RedisPangoLeaseProvider : IPangoLeaseProvider
{
    private readonly IRedisLeaseStore _store;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisPangoLeaseProvider"/> class.
    /// </summary>
    public RedisPangoLeaseProvider(
        IConnectionMultiplexer connectionMultiplexer,
        string keyPrefix = "pangolease",
        TimeProvider? timeProvider = null)
        : this(new RedisLeaseStore(connectionMultiplexer, keyPrefix), timeProvider)
    {
    }

    internal RedisPangoLeaseProvider(IRedisLeaseStore store, TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLease?> TryAcquireAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);

        var effectiveOptions = options ?? PangoLeaseOptions.Default;
        effectiveOptions.Validate();

        var acquisition = await _store
            .TryAcquireAsync(resource, effectiveOptions.LeaseDuration, cancellationToken)
            .ConfigureAwait(false);

        return acquisition is null
            ? null
            : new RedisPangoLease(
                _store,
                acquisition.Value,
                resource,
                effectiveOptions.LeaseDuration,
                _timeProvider);
    }
}

internal interface IRedisLeaseStore
{
    ValueTask<RedisLeaseAcquisition?> TryAcquireAsync(
        string resource,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    ValueTask<bool> RenewAsync(
        string resource,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    ValueTask<bool> ReleaseAsync(
        string resource,
        string ownerId,
        CancellationToken cancellationToken);
}

internal readonly record struct RedisLeaseAcquisition(string OwnerId, long FencingToken);

internal sealed class RedisLeaseStore : IRedisLeaseStore
{
    private const string AcquireScript = """
        if redis.call('exists', KEYS[1]) == 0 then
            local token = redis.call('incr', KEYS[2])
            redis.call('psetex', KEYS[1], ARGV[1], ARGV[2])
            return { 1, token }
        end
        return { 0, 0 }
        """;

    private const string RenewScript = """
        if redis.call('get', KEYS[1]) == ARGV[2] then
            redis.call('pexpire', KEYS[1], ARGV[1])
            return 1
        end
        return 0
        """;

    private const string ReleaseScript = """
        if redis.call('get', KEYS[1]) == ARGV[1] then
            return redis.call('del', KEYS[1])
        end
        return 0
        """;

    private readonly IDatabase _database;
    private readonly string _keyPrefix;

    public RedisLeaseStore(IConnectionMultiplexer connectionMultiplexer, string keyPrefix)
        : this((connectionMultiplexer ?? throw new ArgumentNullException(nameof(connectionMultiplexer))).GetDatabase(), keyPrefix)
    {
    }

    internal RedisLeaseStore(IDatabase database, string keyPrefix)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPrefix);
        _keyPrefix = keyPrefix;
    }

    public async ValueTask<RedisLeaseAcquisition?> TryAcquireAsync(
        string resource,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var ownerId = Guid.NewGuid().ToString("N");
        var result = await _database.ScriptEvaluateAsync(
            AcquireScript,
            GetKeys(resource),
            [ToMilliseconds(leaseDuration), ownerId],
            CommandFlags.None).WaitAsync(cancellationToken).ConfigureAwait(false);

        var values = (RedisResult[]?)result;

        if (values is null || values.Length != 2 || (int)values[0] == 0)
        {
            return null;
        }

        return new RedisLeaseAcquisition(ownerId, (long)values[1]);
    }

    public async ValueTask<bool> RenewAsync(
        string resource,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var result = await _database.ScriptEvaluateAsync(
            RenewScript,
            [GetLeaseKey(resource)],
            [ToMilliseconds(leaseDuration), ownerId],
            CommandFlags.None).WaitAsync(cancellationToken).ConfigureAwait(false);

        return (int)result == 1;
    }

    public async ValueTask<bool> ReleaseAsync(
        string resource,
        string ownerId,
        CancellationToken cancellationToken)
    {
        var result = await _database.ScriptEvaluateAsync(
            ReleaseScript,
            [GetLeaseKey(resource)],
            [ownerId],
            CommandFlags.None).WaitAsync(cancellationToken).ConfigureAwait(false);

        return (int)result == 1;
    }

    private RedisKey[] GetKeys(string resource) => [GetLeaseKey(resource), GetFencingKey(resource)];

    private RedisKey GetLeaseKey(string resource) => $"{_keyPrefix}:{{{GetResourceHash(resource)}}}:lease";

    private RedisKey GetFencingKey(string resource) => $"{_keyPrefix}:{{{GetResourceHash(resource)}}}:fencing";

    private static string GetResourceHash(string resource) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resource)));

    private static long ToMilliseconds(TimeSpan duration) => checked((long)Math.Ceiling(duration.TotalMilliseconds));
}
