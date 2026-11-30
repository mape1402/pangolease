using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace PangoLease.MongoDB;

/// <summary>
/// Coordinates distributed leases through atomic MongoDB document updates.
/// </summary>
public sealed class MongoPangoLeaseProvider : IPangoLeaseProvider
{
    private readonly IMongoLeaseStore _store;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a provider backed by an existing MongoDB database.
    /// </summary>
    public MongoPangoLeaseProvider(
        IMongoDatabase database,
        string collectionName = "PangoLeases",
        MongoPangoLeaseProviderOptions? providerOptions = null,
        TimeProvider? timeProvider = null)
        : this(new MongoLeaseStore(database, collectionName, providerOptions), timeProvider)
    {
    }

    /// <summary>
    /// Initializes a provider backed by a MongoDB connection string and database name.
    /// </summary>
    public MongoPangoLeaseProvider(
        string connectionString,
        string databaseName,
        string collectionName = "PangoLeases",
        MongoPangoLeaseProviderOptions? providerOptions = null,
        TimeProvider? timeProvider = null)
        : this(CreateDatabase(connectionString, databaseName), collectionName, providerOptions, timeProvider)
    {
    }

    internal MongoPangoLeaseProvider(IMongoLeaseStore store, TimeProvider? timeProvider = null)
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
        await _store.EnsureGuaranteeAsync(cancellationToken).ConfigureAwait(false);

        var acquisition = await _store
            .TryAcquireAsync(resource, effectiveOptions.LeaseDuration, cancellationToken)
            .ConfigureAwait(false);

        return acquisition is null
            ? null
            : new MongoPangoLease(
                _store,
                acquisition.Value,
                resource,
                effectiveOptions.LeaseDuration,
                _timeProvider);
    }

    private static IMongoDatabase CreateDatabase(string connectionString, string databaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        return new MongoClient(connectionString).GetDatabase(databaseName);
    }
}

internal interface IMongoLeaseStore
{
    ValueTask EnsureGuaranteeAsync(CancellationToken cancellationToken);

    ValueTask<MongoLeaseAcquisition?> TryAcquireAsync(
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

internal readonly record struct MongoLeaseAcquisition(string OwnerId, long FencingToken);

internal sealed class MongoLeaseStore : IMongoLeaseStore
{
    private readonly IMongoDatabase _database;
    private readonly IMongoCollection<MongoLeaseDocument> _collection;
    private readonly MongoPangoLeaseGuarantee _guarantee;
    private readonly Func<string> _ownerIdFactory;
    private int _replicaSetValidated;

    public MongoLeaseStore(
        IMongoDatabase database,
        string collectionName,
        MongoPangoLeaseProviderOptions? providerOptions,
        Func<string>? ownerIdFactory = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);

        var effectiveProviderOptions = providerOptions ?? MongoPangoLeaseProviderOptions.Default;
        effectiveProviderOptions.Validate();
        _guarantee = effectiveProviderOptions.Guarantee;
        _ownerIdFactory = ownerIdFactory ?? (static () => Guid.NewGuid().ToString("N"));
        _collection = database.GetCollection<MongoLeaseDocument>(collectionName, new MongoCollectionSettings
        {
            ReadConcern = _guarantee == MongoPangoLeaseGuarantee.MajorityReplicaSet
                ? ReadConcern.Majority
                : ReadConcern.Local,
            WriteConcern = _guarantee == MongoPangoLeaseGuarantee.MajorityReplicaSet
                ? WriteConcern.WMajority
                : WriteConcern.W1
        });
    }

    public async ValueTask EnsureGuaranteeAsync(CancellationToken cancellationToken)
    {
        if (_guarantee != MongoPangoLeaseGuarantee.MajorityReplicaSet || Volatile.Read(ref _replicaSetValidated) == 1)
        {
            return;
        }

        var hello = await _database
            .RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (!hello.TryGetValue("setName", out var setName) || !setName.IsString || string.IsNullOrWhiteSpace(setName.AsString))
        {
            throw new MongoPangoLeaseConfigurationException();
        }

        Volatile.Write(ref _replicaSetValidated, 1);
    }

    public async ValueTask<MongoLeaseAcquisition?> TryAcquireAsync(
        string resource,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var ownerId = _ownerIdFactory();
        var lease = await _collection.FindOneAndUpdateAsync(
            Builders<MongoLeaseDocument>.Filter.Eq(x => x.Resource, resource),
            CreateAcquireUpdate(ownerId, ToMilliseconds(leaseDuration)),
            new FindOneAndUpdateOptions<MongoLeaseDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
            cancellationToken).ConfigureAwait(false);

        return lease is null || !string.Equals(lease.OwnerId, ownerId, StringComparison.Ordinal)
            ? null
            : new MongoLeaseAcquisition(ownerId, lease.FencingToken);
    }

    public async ValueTask<bool> RenewAsync(
        string resource,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var lease = await _collection.FindOneAndUpdateAsync(
            Builders<MongoLeaseDocument>.Filter.And(
                Builders<MongoLeaseDocument>.Filter.Eq(x => x.Resource, resource),
                Builders<MongoLeaseDocument>.Filter.Eq(x => x.OwnerId, ownerId),
                IsUnexpired()),
            CreateExpiryUpdate(ToMilliseconds(leaseDuration)),
            new FindOneAndUpdateOptions<MongoLeaseDocument> { ReturnDocument = ReturnDocument.After },
            cancellationToken).ConfigureAwait(false);

        return lease is not null;
    }

    public async ValueTask<bool> ReleaseAsync(
        string resource,
        string ownerId,
        CancellationToken cancellationToken)
    {
        var result = await _collection.UpdateOneAsync(
            Builders<MongoLeaseDocument>.Filter.And(
                Builders<MongoLeaseDocument>.Filter.Eq(x => x.Resource, resource),
                Builders<MongoLeaseDocument>.Filter.Eq(x => x.OwnerId, ownerId)),
            CreateExpiryUpdate(0),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.MatchedCount == 1;
    }

    private static FilterDefinition<MongoLeaseDocument> IsUnexpired() => new BsonDocument(
        "$expr",
        new BsonDocument("$gt", new BsonArray { "$ExpiresAtUtc", "$$NOW" }));

    private static UpdateDefinition<MongoLeaseDocument> CreateAcquireUpdate(string ownerId, long leaseDurationMilliseconds) =>
        new PipelineUpdateDefinition<MongoLeaseDocument>(new BsonDocument[]
        {
            new BsonDocument("$set", new BsonDocument
            {
                { "OwnerId", Conditional(CreateCanAcquireExpression(), ownerId, "$OwnerId") },
                { "ExpiresAtUtc", Conditional(CreateCanAcquireExpression(), CreateExpiryExpression(leaseDurationMilliseconds), "$ExpiresAtUtc") },
                { "FencingToken", Conditional(CreateCanAcquireExpression(), CreateNextFencingTokenExpression(), "$FencingToken") }
            })
        });

    private static UpdateDefinition<MongoLeaseDocument> CreateExpiryUpdate(long leaseDurationMilliseconds) =>
        new PipelineUpdateDefinition<MongoLeaseDocument>(new BsonDocument[]
        {
            new BsonDocument("$set", new BsonDocument("ExpiresAtUtc", CreateExpiryExpression(leaseDurationMilliseconds)))
        });

    private static BsonDocument CreateCanAcquireExpression() => new(
        "$or",
        new BsonArray
        {
            new BsonDocument("$eq", new BsonArray
            {
                new BsonDocument("$ifNull", new BsonArray { "$ExpiresAtUtc", BsonNull.Value }),
                BsonNull.Value
            }),
            new BsonDocument("$lte", new BsonArray { "$ExpiresAtUtc", "$$NOW" })
        });

    private static BsonDocument Conditional(BsonValue condition, BsonValue whenTrue, BsonValue whenFalse) => new(
        "$cond",
        new BsonArray { condition, whenTrue, whenFalse });

    private static BsonDocument CreateExpiryExpression(long leaseDurationMilliseconds) => new(
        "$add",
        new BsonArray { "$$NOW", leaseDurationMilliseconds });

    private static BsonDocument CreateNextFencingTokenExpression() => new(
        "$add",
        new BsonArray
        {
            new BsonDocument("$ifNull", new BsonArray { "$FencingToken", 0L }),
            1L
        });

    private static long ToMilliseconds(TimeSpan duration) => checked((long)Math.Ceiling(duration.TotalMilliseconds));
}

internal sealed class MongoLeaseDocument
{
    [BsonId]
    public string Resource { get; init; } = string.Empty;

    public string OwnerId { get; init; } = string.Empty;

    public DateTime ExpiresAtUtc { get; init; }

    public long FencingToken { get; init; }
}
