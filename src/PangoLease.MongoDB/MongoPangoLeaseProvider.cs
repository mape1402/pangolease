using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace PangoLease.MongoDB;

/// <summary>
/// Coordinates distributed leases through atomic MongoDB document updates.
/// </summary>
public sealed class MongoPangoLeaseProvider : IPangoLeaseReservationProvider
{
    private readonly IMongoLeaseStore _store;
    private readonly IMongoLeaseReservationStore? _reservationStore;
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
        _reservationStore = store as IMongoLeaseReservationStore;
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
        await _store.EnsureGuaranteeAsync(cancellationToken).ConfigureAwait(false);
        var reservationStore = _reservationStore ?? throw new NotSupportedException(
            "The configured MongoDB lease store does not support durable reservations.");
        var reservationId = Guid.NewGuid().ToString("N");
        await reservationStore.ReserveAsync(
            resource,
            reservationId,
            effectiveOptions.ReservationDuration,
            cancellationToken).ConfigureAwait(false);

        return new MongoPangoLeaseReservation(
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
            : new MongoPangoLease(
                _store,
                acquisition.Value,
                resource,
                options.LeaseDuration,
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

internal interface IMongoLeaseReservationStore
{
    ValueTask ReserveAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken);

    ValueTask<MongoLeaseAcquisition?> TryAcquireReservationAsync(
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

internal readonly record struct MongoLeaseAcquisition(string OwnerId, long FencingToken);

internal sealed class MongoLeaseStore : IMongoLeaseStore, IMongoLeaseReservationStore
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

    public async ValueTask ReserveAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken)
    {
        await _collection.FindOneAndUpdateAsync(
            Builders<MongoLeaseDocument>.Filter.Eq(x => x.Resource, resource),
            CreateReserveUpdate(reservationId, ToMilliseconds(reservationDuration)),
            new FindOneAndUpdateOptions<MongoLeaseDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<MongoLeaseAcquisition?> TryAcquireReservationAsync(
        string resource,
        string reservationId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var lease = await _collection.FindOneAndUpdateAsync(
            Builders<MongoLeaseDocument>.Filter.Eq(x => x.Resource, resource),
            CreateAcquireReservationUpdate(reservationId, ToMilliseconds(leaseDuration)),
            new FindOneAndUpdateOptions<MongoLeaseDocument> { ReturnDocument = ReturnDocument.After },
            cancellationToken).ConfigureAwait(false);

        return lease is null || !string.Equals(lease.OwnerId, reservationId, StringComparison.Ordinal)
            ? null
            : new MongoLeaseAcquisition(reservationId, lease.FencingToken);
    }

    public async ValueTask<bool> RenewReservationAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken)
    {
        var result = await _collection.UpdateOneAsync(
            HasLiveReservation(resource, reservationId),
            CreateRenewReservationUpdate(reservationId, ToMilliseconds(reservationDuration)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1;
    }

    public async ValueTask CancelReservationAsync(
        string resource,
        string reservationId,
        CancellationToken cancellationToken)
    {
        await _collection.UpdateOneAsync(
            Builders<MongoLeaseDocument>.Filter.Eq(x => x.Resource, resource),
            CreateCancelReservationUpdate(reservationId),
            cancellationToken: cancellationToken).ConfigureAwait(false);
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
                { "FencingToken", Conditional(CreateCanAcquireExpression(), CreateNextFencingTokenExpression(), "$FencingToken") },
                { "Reservations", CreateLiveReservationsExpression() }
            })
        });

    private static UpdateDefinition<MongoLeaseDocument> CreateReserveUpdate(string reservationId, long reservationDurationMilliseconds) =>
        new PipelineUpdateDefinition<MongoLeaseDocument>(new BsonDocument[]
        {
            new BsonDocument("$set", new BsonDocument
            {
                {
                    "Reservations",
                    Conditional(
                        CreateHasReservationExpression(reservationId),
                        CreateLiveReservationsExpression(),
                        new BsonDocument("$concatArrays", new BsonArray
                        {
                            CreateLiveReservationsExpression(),
                            new BsonArray
                            {
                                new BsonDocument
                                {
                                    { "ReservationId", reservationId },
                                    { "Sequence", CreateNextReservationSequenceExpression() },
                                    { "ExpiresAtUtc", CreateExpiryExpression(reservationDurationMilliseconds) }
                                }
                            }
                        }))
                },
                {
                    "NextReservationSequence",
                    Conditional(
                        CreateHasReservationExpression(reservationId),
                        "$NextReservationSequence",
                        CreateNextReservationSequenceExpression())
                }
            })
        });

    private static UpdateDefinition<MongoLeaseDocument> CreateAcquireReservationUpdate(string reservationId, long leaseDurationMilliseconds) =>
        new PipelineUpdateDefinition<MongoLeaseDocument>(new BsonDocument[]
        {
            new BsonDocument("$set", new BsonDocument
            {
                { "OwnerId", Conditional(CreateCanAcquireReservationExpression(reservationId), reservationId, "$OwnerId") },
                { "ExpiresAtUtc", Conditional(CreateCanAcquireReservationExpression(reservationId), CreateExpiryExpression(leaseDurationMilliseconds), "$ExpiresAtUtc") },
                { "FencingToken", Conditional(CreateCanAcquireReservationExpression(reservationId), CreateNextFencingTokenExpression(), "$FencingToken") },
                {
                    "Reservations",
                    Conditional(
                        CreateCanAcquireReservationExpression(reservationId),
                        CreateReservationsWithout(reservationId),
                        CreateLiveReservationsExpression())
                }
            })
        });

    private static UpdateDefinition<MongoLeaseDocument> CreateRenewReservationUpdate(string reservationId, long reservationDurationMilliseconds) =>
        new PipelineUpdateDefinition<MongoLeaseDocument>(new BsonDocument[]
        {
            new BsonDocument("$set", new BsonDocument(
                "Reservations",
                new BsonDocument("$map", new BsonDocument
                {
                    { "input", CreateLiveReservationsExpression() },
                    { "as", "reservation" },
                    {
                        "in",
                        Conditional(
                            new BsonDocument("$eq", new BsonArray { "$$reservation.ReservationId", reservationId }),
                            new BsonDocument("$mergeObjects", new BsonArray
                            {
                                "$$reservation",
                                new BsonDocument("ExpiresAtUtc", CreateExpiryExpression(reservationDurationMilliseconds))
                            }),
                            "$$reservation")
                    }
                })))
        });

    private static UpdateDefinition<MongoLeaseDocument> CreateCancelReservationUpdate(string reservationId) =>
        new PipelineUpdateDefinition<MongoLeaseDocument>(new BsonDocument[]
        {
            new BsonDocument("$set", new BsonDocument("Reservations", CreateReservationsWithout(reservationId)))
        });

    private static UpdateDefinition<MongoLeaseDocument> CreateExpiryUpdate(long leaseDurationMilliseconds) =>
        new PipelineUpdateDefinition<MongoLeaseDocument>(new BsonDocument[]
        {
            new BsonDocument("$set", new BsonDocument("ExpiresAtUtc", CreateExpiryExpression(leaseDurationMilliseconds)))
        });

    private static BsonDocument CreateCanAcquireExpression() => new(
        "$and",
        new BsonArray
        {
            CreateCanAcquireLeaseExpression(),
            new BsonDocument("$eq", new BsonArray
            {
                new BsonDocument("$size", CreateLiveReservationsExpression()),
                0
            })
        });

    private static BsonDocument CreateCanAcquireLeaseExpression() => new(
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

    private static BsonDocument CreateCanAcquireReservationExpression(string reservationId) => new(
        "$and",
        new BsonArray
        {
            CreateCanAcquireLeaseExpression(),
            new BsonDocument("$gt", new BsonArray
            {
                new BsonDocument("$size", CreateLiveReservationsExpression()),
                0
            }),
            new BsonDocument("$eq", new BsonArray
            {
                CreateHeadReservationIdExpression(),
                reservationId
            })
        });

    private static BsonDocument CreateLiveReservationsExpression() => new(
        "$filter",
        new BsonDocument
        {
            { "input", new BsonDocument("$ifNull", new BsonArray { "$Reservations", new BsonArray() }) },
            { "as", "reservation" },
            {
                "cond",
                new BsonDocument("$gt", new BsonArray { "$$reservation.ExpiresAtUtc", "$$NOW" })
            }
        });

    private static BsonDocument CreateHeadReservationIdExpression() => new(
        "$getField",
        new BsonDocument
        {
            { "field", "ReservationId" },
            {
                "input",
                new BsonDocument("$arrayElemAt", new BsonArray { CreateLiveReservationsExpression(), 0 })
            }
        });

    private static BsonDocument CreateHasReservationExpression(string reservationId) => new(
        "$gt",
        new BsonArray
        {
            new BsonDocument("$size", new BsonDocument("$filter", new BsonDocument
            {
                { "input", CreateLiveReservationsExpression() },
                { "as", "reservation" },
                {
                    "cond",
                    new BsonDocument("$eq", new BsonArray { "$$reservation.ReservationId", reservationId })
                }
            })),
            0
        });

    private static BsonDocument CreateReservationsWithout(string reservationId) => new(
        "$filter",
        new BsonDocument
        {
            { "input", CreateLiveReservationsExpression() },
            { "as", "reservation" },
            {
                "cond",
                new BsonDocument("$ne", new BsonArray { "$$reservation.ReservationId", reservationId })
            }
        });

    private static FilterDefinition<MongoLeaseDocument> HasLiveReservation(string resource, string reservationId) => new BsonDocument(
        "$and",
        new BsonArray
        {
            new BsonDocument("_id", resource),
            new BsonDocument("$expr", new BsonDocument("$gt", new BsonArray
            {
                new BsonDocument("$size", new BsonDocument("$filter", new BsonDocument
                {
                    { "input", new BsonDocument("$ifNull", new BsonArray { "$Reservations", new BsonArray() }) },
                    { "as", "reservation" },
                    {
                        "cond",
                        new BsonDocument("$and", new BsonArray
                        {
                            new BsonDocument("$eq", new BsonArray { "$$reservation.ReservationId", reservationId }),
                            new BsonDocument("$gt", new BsonArray { "$$reservation.ExpiresAtUtc", "$$NOW" })
                        })
                    }
                })),
                0
            }))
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

    private static BsonDocument CreateNextReservationSequenceExpression() => new(
        "$add",
        new BsonArray
        {
            new BsonDocument("$ifNull", new BsonArray { "$NextReservationSequence", 0L }),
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

    public long NextReservationSequence { get; init; }

    public IReadOnlyList<MongoLeaseReservationDocument> Reservations { get; init; } = Array.Empty<MongoLeaseReservationDocument>();
}

internal sealed class MongoLeaseReservationDocument
{
    public string ReservationId { get; init; } = string.Empty;

    public long Sequence { get; init; }

    public DateTime ExpiresAtUtc { get; init; }
}

internal sealed class MongoPangoLeaseReservation : PangoLeaseReservationBase
{
    private readonly IMongoLeaseReservationStore _store;
    private readonly string _reservationId;
    private readonly PangoLeaseOptions _options;
    private readonly TimeProvider _timeProvider;

    public MongoPangoLeaseReservation(
        IMongoLeaseReservationStore store,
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
            : new MongoPangoLease(
                (IMongoLeaseStore)_store,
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
