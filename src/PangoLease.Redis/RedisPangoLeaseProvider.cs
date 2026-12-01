using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace PangoLease.Redis;

/// <summary>
/// Coordinates distributed leases through Redis scripts.
/// </summary>
public sealed class RedisPangoLeaseProvider : IPangoLeaseReservationProvider
{
    private readonly IRedisLeaseStore _store;
    private readonly IRedisLeaseReservationStore? _reservationStore;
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
        _reservationStore = store as IRedisLeaseReservationStore;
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

        if (effectiveOptions.AcquisitionTimeout == TimeSpan.Zero)
        {
            return await TryAcquireOnceAsync(resource, effectiveOptions, cancellationToken).ConfigureAwait(false);
        }

        var deadline = effectiveOptions.AcquisitionTimeout == Timeout.InfiniteTimeSpan
            ? (DateTimeOffset?)null
            : _timeProvider.GetUtcNow().Add(effectiveOptions.AcquisitionTimeout);

        while (true)
        {
            var lease = await TryAcquireOnceAsync(resource, effectiveOptions, cancellationToken).ConfigureAwait(false);
            if (lease is not null)
            {
                return lease;
            }

            var remaining = deadline is null ? effectiveOptions.RetryInterval : deadline.Value - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return null;
            }

            await Task.Delay(
                remaining < effectiveOptions.RetryInterval ? remaining : effectiveOptions.RetryInterval,
                _timeProvider,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLeaseReservation> ReserveAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);

        var effectiveOptions = options ?? PangoLeaseOptions.Default;
        effectiveOptions.Validate();
        var reservationStore = _reservationStore ?? throw new NotSupportedException(
            "The configured Redis lease store does not support durable reservations.");
        var reservationId = Guid.NewGuid().ToString("N");
        await reservationStore.ReserveAsync(
            resource,
            reservationId,
            effectiveOptions.ReservationDuration,
            cancellationToken).ConfigureAwait(false);

        return new RedisPangoLeaseReservation(
            reservationStore,
            resource,
            reservationId,
            effectiveOptions,
            _timeProvider);
    }

    private async ValueTask<IPangoLease?> TryAcquireOnceAsync(
        string resource,
        PangoLeaseOptions options,
        CancellationToken cancellationToken)
    {
        var acquisition = await _store
            .TryAcquireAsync(resource, options.LeaseDuration, cancellationToken)
            .ConfigureAwait(false);

        return acquisition is null
            ? null
            : new RedisPangoLease(
                _store,
                acquisition.Value,
                resource,
                options.LeaseDuration,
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

internal interface IRedisLeaseReservationStore
{
    ValueTask ReserveAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken);

    ValueTask<RedisLeaseAcquisition?> TryAcquireReservationAsync(
        string resource,
        string reservationId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    ValueTask<bool> RenewReservationAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken);

    ValueTask CancelReservationAsync(
        string resource,
        string reservationId,
        CancellationToken cancellationToken);
}

internal readonly record struct RedisLeaseAcquisition(string OwnerId, long FencingToken);

internal sealed class RedisLeaseStore : IRedisLeaseStore, IRedisLeaseReservationStore
{
    private const string AcquireScript = """
        local time = redis.call('time')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        local expired = redis.call('zrangebyscore', KEYS[4], '-inf', now)
        for _, reservationId in ipairs(expired) do
            redis.call('zrem', KEYS[3], reservationId)
        end
        redis.call('zremrangebyscore', KEYS[4], '-inf', now)
        if redis.call('zcard', KEYS[3]) == 0 and redis.call('exists', KEYS[1]) == 0 then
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

    private const string ReserveScript = """
        local time = redis.call('time')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        local expired = redis.call('zrangebyscore', KEYS[2], '-inf', now)
        for _, reservationId in ipairs(expired) do
            redis.call('zrem', KEYS[1], reservationId)
        end
        redis.call('zremrangebyscore', KEYS[2], '-inf', now)
        local sequence = redis.call('incr', KEYS[3])
        redis.call('zadd', KEYS[1], sequence, ARGV[1])
        redis.call('zadd', KEYS[2], now + ARGV[2], ARGV[1])
        return sequence
        """;

    private const string AcquireReservationScript = """
        local time = redis.call('time')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        local expired = redis.call('zrangebyscore', KEYS[4], '-inf', now)
        for _, reservationId in ipairs(expired) do
            redis.call('zrem', KEYS[3], reservationId)
        end
        redis.call('zremrangebyscore', KEYS[4], '-inf', now)
        local head = redis.call('zrange', KEYS[3], 0, 0)
        if #head == 1 and head[1] == ARGV[1] and redis.call('exists', KEYS[1]) == 0 then
            local token = redis.call('incr', KEYS[2])
            redis.call('psetex', KEYS[1], ARGV[2], ARGV[1])
            redis.call('zrem', KEYS[3], ARGV[1])
            redis.call('zrem', KEYS[4], ARGV[1])
            return { 1, token }
        end
        return { 0, 0 }
        """;

    private const string RenewReservationScript = """
        local time = redis.call('time')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        local expiry = redis.call('zscore', KEYS[2], ARGV[1])
        if expiry and tonumber(expiry) > now then
            redis.call('zadd', KEYS[2], now + ARGV[2], ARGV[1])
            return 1
        end
        if expiry then
            redis.call('zrem', KEYS[1], ARGV[1])
            redis.call('zrem', KEYS[2], ARGV[1])
        end
        return 0
        """;

    private const string CancelReservationScript = """
        redis.call('zrem', KEYS[1], ARGV[1])
        redis.call('zrem', KEYS[2], ARGV[1])
        return 1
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
            GetAcquireKeys(resource),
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

    public async ValueTask ReserveAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken)
    {
        await _database.ScriptEvaluateAsync(
            ReserveScript,
            GetReservationKeys(resource),
            [reservationId, ToMilliseconds(reservationDuration)],
            CommandFlags.None).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<RedisLeaseAcquisition?> TryAcquireReservationAsync(
        string resource,
        string reservationId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var result = await _database.ScriptEvaluateAsync(
            AcquireReservationScript,
            GetReservationAcquireKeys(resource),
            [reservationId, ToMilliseconds(leaseDuration)],
            CommandFlags.None).WaitAsync(cancellationToken).ConfigureAwait(false);

        var values = (RedisResult[]?)result;
        return values is null || values.Length != 2 || (int)values[0] == 0
            ? null
            : new RedisLeaseAcquisition(reservationId, (long)values[1]);
    }

    public async ValueTask<bool> RenewReservationAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken)
    {
        var result = await _database.ScriptEvaluateAsync(
            RenewReservationScript,
            GetReservationKeys(resource)[..2],
            [reservationId, ToMilliseconds(reservationDuration)],
            CommandFlags.None).WaitAsync(cancellationToken).ConfigureAwait(false);
        return (int)result == 1;
    }

    public async ValueTask CancelReservationAsync(
        string resource,
        string reservationId,
        CancellationToken cancellationToken)
    {
        await _database.ScriptEvaluateAsync(
            CancelReservationScript,
            GetReservationKeys(resource)[..2],
            [reservationId],
            CommandFlags.None).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private RedisKey[] GetAcquireKeys(string resource) =>
    [GetLeaseKey(resource), GetFencingKey(resource), GetQueueKey(resource), GetReservationExpiryKey(resource)];

    private RedisKey[] GetReservationKeys(string resource) =>
    [GetQueueKey(resource), GetReservationExpiryKey(resource), GetReservationSequenceKey(resource)];

    private RedisKey[] GetReservationAcquireKeys(string resource) =>
    [GetLeaseKey(resource), GetFencingKey(resource), GetQueueKey(resource), GetReservationExpiryKey(resource)];

    private RedisKey GetLeaseKey(string resource) => $"{_keyPrefix}:{{{GetResourceHash(resource)}}}:lease";

    private RedisKey GetFencingKey(string resource) => $"{_keyPrefix}:{{{GetResourceHash(resource)}}}:fencing";

    private RedisKey GetQueueKey(string resource) => $"{_keyPrefix}:{{{GetResourceHash(resource)}}}:reservations";

    private RedisKey GetReservationExpiryKey(string resource) => $"{_keyPrefix}:{{{GetResourceHash(resource)}}}:reservation-expiry";

    private RedisKey GetReservationSequenceKey(string resource) => $"{_keyPrefix}:{{{GetResourceHash(resource)}}}:reservation-sequence";

    private static string GetResourceHash(string resource) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resource)));

    private static long ToMilliseconds(TimeSpan duration) => checked((long)Math.Ceiling(duration.TotalMilliseconds));
}

internal sealed class RedisPangoLeaseReservation : PangoLeaseReservationBase
{
    private readonly IRedisLeaseReservationStore _store;
    private readonly string _reservationId;
    private readonly PangoLeaseOptions _options;
    private readonly TimeProvider _timeProvider;

    public RedisPangoLeaseReservation(
        IRedisLeaseReservationStore store,
        string resource,
        string reservationId,
        PangoLeaseOptions options,
        TimeProvider timeProvider)
        : base(resource, options.RetryInterval, timeProvider)
    {
        _store = store;
        _reservationId = reservationId;
        _options = options;
        _timeProvider = timeProvider;
    }

    protected override async ValueTask<IPangoLease?> TryAcquireCoreAsync(CancellationToken cancellationToken)
    {
        var acquisition = await _store.TryAcquireReservationAsync(
            Resource,
            _reservationId,
            _options.LeaseDuration,
            cancellationToken).ConfigureAwait(false);
        return acquisition is null
            ? null
            : new RedisPangoLease(
                (IRedisLeaseStore)_store,
                acquisition.Value,
                Resource,
                _options.LeaseDuration,
                _timeProvider);
    }

    protected override ValueTask<bool> RenewCoreAsync(CancellationToken cancellationToken) => _store.RenewReservationAsync(
        Resource,
        _reservationId,
        _options.ReservationDuration,
        cancellationToken);

    protected override ValueTask CancelCoreAsync(CancellationToken cancellationToken) => _store.CancelReservationAsync(
        Resource,
        _reservationId,
        cancellationToken);
}
