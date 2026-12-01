using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace PangoLease.Postgres;

/// <summary>
/// Coordinates distributed leases through PostgreSQL tables.
/// </summary>
public sealed class PostgresPangoLeaseProvider : IPangoLeaseReservationProvider
{
    private readonly IPostgresLeaseStore _store;
    private readonly IPostgresLeaseReservationStore? _reservationStore;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a provider backed by the PangoLease PostgreSQL schema.
    /// </summary>
    public PostgresPangoLeaseProvider(string connectionString, TimeProvider? timeProvider = null)
        : this(new PostgresLeaseStore(connectionString), timeProvider)
    {
    }

    /// <summary>
    /// Initializes a provider backed by a host-configured data source.
    /// </summary>
    public PostgresPangoLeaseProvider(DbDataSource dataSource, TimeProvider? timeProvider = null)
        : this(CreateStore(dataSource), timeProvider)
    {
    }

    /// <summary>
    /// Initializes a provider that obtains a fresh connection from the supplied factory for every operation.
    /// </summary>
    public PostgresPangoLeaseProvider(Func<DbConnection> connectionFactory, TimeProvider? timeProvider = null)
        : this(new PostgresLeaseStore(connectionFactory), timeProvider)
    {
    }

    internal PostgresPangoLeaseProvider(IPostgresLeaseStore store, TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _reservationStore = store as IPostgresLeaseReservationStore;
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
            "The configured PostgreSQL lease store does not support durable reservations.");
        var reservationId = Guid.NewGuid().ToString("N");
        await reservationStore.ReserveAsync(
            resource,
            reservationId,
            effectiveOptions.ReservationDuration,
            cancellationToken).ConfigureAwait(false);

        return new PostgresPangoLeaseReservation(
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
        var acquisition = await _store.TryAcquireAsync(resource, options.LeaseDuration, cancellationToken).ConfigureAwait(false);
        return acquisition is null
            ? null
            : new PostgresPangoLease(_store, acquisition.Value, resource, options.LeaseDuration, _timeProvider);
    }

    private static PostgresLeaseStore CreateStore(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return new PostgresLeaseStore(dataSource.CreateConnection);
    }
}

internal interface IPostgresLeaseStore
{
    ValueTask<PostgresLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken);

    ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken);

    ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken);
}

internal interface IPostgresLeaseReservationStore
{
    ValueTask ReserveAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken);

    ValueTask<PostgresLeaseAcquisition?> TryAcquireReservationAsync(
        string resource,
        string reservationId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    ValueTask<bool> RenewReservationAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken);

    ValueTask CancelReservationAsync(string resource, string reservationId, CancellationToken cancellationToken);
}

internal readonly record struct PostgresLeaseAcquisition(string OwnerId, long FencingToken);

internal sealed class PostgresLeaseStore : IPostgresLeaseStore, IPostgresLeaseReservationStore
{
    private const string LockResourceCommand = "SELECT pg_advisory_xact_lock(hashtextextended(@resource, 0));";
    private const string RemoveExpiredReservationsCommand = """
        DELETE FROM "PangoLeaseReservations"
        WHERE "ResourceHash" = @resourceHash AND "ExpiresAtUtc" <= clock_timestamp();
        """;
    private const string HasReservationCommand = """
        SELECT EXISTS (
            SELECT 1 FROM "PangoLeaseReservations" WHERE "ResourceHash" = @resourceHash);
        """;
    private const string AcquireCommand = """
        INSERT INTO "PangoLeases" ("Resource", "OwnerId", "ExpiresAtUtc", "FencingToken")
        VALUES (@resource, @ownerId, clock_timestamp() + (@durationMilliseconds * INTERVAL '1 millisecond'), 1)
        ON CONFLICT ("Resource") DO UPDATE
        SET "OwnerId" = EXCLUDED."OwnerId",
            "ExpiresAtUtc" = EXCLUDED."ExpiresAtUtc",
            "FencingToken" = "PangoLeases"."FencingToken" + 1
        WHERE "PangoLeases"."ExpiresAtUtc" <= clock_timestamp()
        RETURNING "FencingToken";
        """;
    private const string ReserveCommand = """
        INSERT INTO "PangoLeaseReservations" ("ResourceHash", "Resource", "ReservationId", "ExpiresAtUtc")
        VALUES (@resourceHash, @resource, @reservationId, clock_timestamp() + (@durationMilliseconds * INTERVAL '1 millisecond'));
        """;
    private const string ReservationHeadCommand = """
        SELECT "ReservationId"
        FROM "PangoLeaseReservations"
        WHERE "ResourceHash" = @resourceHash
        ORDER BY "Sequence"
        LIMIT 1;
        """;
    private const string DeleteReservationCommand = """
        DELETE FROM "PangoLeaseReservations"
        WHERE "ResourceHash" = @resourceHash AND "ReservationId" = @reservationId;
        """;
    private const string RenewCommand = """
        UPDATE "PangoLeases"
        SET "ExpiresAtUtc" = clock_timestamp() + (@durationMilliseconds * INTERVAL '1 millisecond')
        WHERE "Resource" = @resource AND "OwnerId" = @ownerId AND "ExpiresAtUtc" > clock_timestamp();
        """;
    private const string ReleaseCommand = """
        UPDATE "PangoLeases"
        SET "ExpiresAtUtc" = clock_timestamp()
        WHERE "Resource" = @resource AND "OwnerId" = @ownerId;
        """;
    private const string RenewReservationCommand = """
        UPDATE "PangoLeaseReservations"
        SET "ExpiresAtUtc" = clock_timestamp() + (@durationMilliseconds * INTERVAL '1 millisecond')
        WHERE "ResourceHash" = @resourceHash AND "ReservationId" = @reservationId AND "ExpiresAtUtc" > clock_timestamp();
        """;

    private readonly Func<DbConnection> _connectionFactory;

    public PostgresLeaseStore(string connectionString)
        : this(() => new NpgsqlConnection(connectionString))
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    }

    internal PostgresLeaseStore(Func<DbConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async ValueTask<PostgresLeaseAcquisition?> TryAcquireAsync(
        string resource,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var ownerId = Guid.NewGuid().ToString("N");
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockResourceAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false);
        await RemoveExpiredReservationsAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false);

        if (await HasReservationAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var fencingToken = await AcquireAsync(connection, transaction, resource, ownerId, leaseDuration, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return fencingToken is null ? null : new PostgresLeaseAcquisition(ownerId, fencingToken.Value);
    }

    public async ValueTask<bool> RenewAsync(
        string resource,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, transaction: null, RenewCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@ownerId", ownerId, DbType.String);
        AddParameter(command, "@durationMilliseconds", ToMilliseconds(leaseDuration), DbType.Int64);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, transaction: null, ReleaseCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@ownerId", ownerId, DbType.String);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async ValueTask ReserveAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockResourceAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false);
        await RemoveExpiredReservationsAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, transaction, ReserveCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        AddParameter(command, "@reservationId", reservationId, DbType.String);
        AddParameter(command, "@durationMilliseconds", ToMilliseconds(reservationDuration), DbType.Int64);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<PostgresLeaseAcquisition?> TryAcquireReservationAsync(
        string resource,
        string reservationId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockResourceAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false);
        await RemoveExpiredReservationsAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false);
        var headReservationId = await GetReservationHeadAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(headReservationId, reservationId, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var fencingToken = await AcquireAsync(connection, transaction, resource, reservationId, leaseDuration, cancellationToken).ConfigureAwait(false);
        if (fencingToken is not null)
        {
            await DeleteReservationAsync(connection, transaction, resource, reservationId, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return fencingToken is null ? null : new PostgresLeaseAcquisition(reservationId, fencingToken.Value);
    }

    public async ValueTask<bool> RenewReservationAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, transaction: null, RenewReservationCommand);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        AddParameter(command, "@reservationId", reservationId, DbType.String);
        AddParameter(command, "@durationMilliseconds", ToMilliseconds(reservationDuration), DbType.Int64);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async ValueTask CancelReservationAsync(string resource, string reservationId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockResourceAsync(connection, transaction, resource, cancellationToken).ConfigureAwait(false);
        await DeleteReservationAsync(connection, transaction, resource, reservationId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask LockResourceAsync(
        DbConnection connection,
        DbTransaction transaction,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, LockResourceCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask RemoveExpiredReservationsAsync(
        DbConnection connection,
        DbTransaction transaction,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, RemoveExpiredReservationsCommand);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<bool> HasReservationAsync(
        DbConnection connection,
        DbTransaction transaction,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, HasReservationCommand);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async ValueTask<string?> GetReservationHeadAsync(
        DbConnection connection,
        DbTransaction transaction,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, ReservationHeadCommand);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null || result is DBNull ? null : Convert.ToString(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async ValueTask<long?> AcquireAsync(
        DbConnection connection,
        DbTransaction transaction,
        string resource,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, AcquireCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@ownerId", ownerId, DbType.String);
        AddParameter(command, "@durationMilliseconds", ToMilliseconds(leaseDuration), DbType.Int64);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null || result is DBNull
            ? null
            : Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async ValueTask DeleteReservationAsync(
        DbConnection connection,
        DbTransaction transaction,
        string resource,
        string reservationId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, DeleteReservationCommand);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        AddParameter(command, "@reservationId", reservationId, DbType.String);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = _connectionFactory();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static DbCommand CreateCommand(DbConnection connection, DbTransaction? transaction, string commandText)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        return command;
    }

    private static void AddParameter(DbCommand command, string name, object value, DbType type)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static long ToMilliseconds(TimeSpan duration) => checked((long)Math.Ceiling(duration.TotalMilliseconds));

    private static string GetResourceHash(string resource) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resource)));
}

/// <summary>
/// Creates the PostgreSQL tables used by <see cref="PostgresPangoLeaseProvider"/>.
/// </summary>
public static class PostgresPangoLeaseSchema
{
    /// <summary>
    /// Gets the idempotent schema creation script.
    /// </summary>
    public const string CreateScript = """
        CREATE TABLE IF NOT EXISTS "PangoLeases"
        (
            "Resource" text PRIMARY KEY,
            "OwnerId" char(32) NOT NULL,
            "ExpiresAtUtc" timestamp with time zone NOT NULL,
            "FencingToken" bigint NOT NULL
        );

        CREATE TABLE IF NOT EXISTS "PangoLeaseReservations"
        (
            "ResourceHash" char(64) NOT NULL,
            "Resource" text NOT NULL,
            "ReservationId" char(32) NOT NULL,
            "Sequence" bigint GENERATED ALWAYS AS IDENTITY NOT NULL,
            "ExpiresAtUtc" timestamp with time zone NOT NULL,
            PRIMARY KEY ("ResourceHash", "ReservationId")
        );

        CREATE INDEX IF NOT EXISTS "IX_PangoLeaseReservations_ResourceHash_Sequence"
            ON "PangoLeaseReservations" ("ResourceHash", "Sequence");
        """;

    /// <summary>
    /// Creates the schema when it does not already exist.
    /// </summary>
    public static ValueTask EnsureCreatedAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return EnsureCreatedAsync(() => new NpgsqlConnection(connectionString), cancellationToken);
    }

    /// <summary>
    /// Creates the schema through a host-configured data source.
    /// </summary>
    public static ValueTask EnsureCreatedAsync(DbDataSource dataSource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return EnsureCreatedAsync(dataSource.CreateConnection, cancellationToken);
    }

    /// <summary>
    /// Creates the schema through a connection factory.
    /// </summary>
    public static async ValueTask EnsureCreatedAsync(
        Func<DbConnection> connectionFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        await using var connection = connectionFactory();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = CreateScript;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class PostgresPangoLeaseReservation : PangoLeaseReservationBase
{
    private readonly IPostgresLeaseReservationStore _store;
    private readonly string _reservationId;
    private readonly PangoLeaseOptions _options;
    private readonly TimeProvider _timeProvider;

    public PostgresPangoLeaseReservation(
        IPostgresLeaseReservationStore store,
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
            : new PostgresPangoLease(
                (IPostgresLeaseStore)_store,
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
