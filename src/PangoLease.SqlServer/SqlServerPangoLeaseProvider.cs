using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace PangoLease.SqlServer;

/// <summary>
/// Coordinates distributed leases through a SQL Server lease table.
/// </summary>
public sealed class SqlServerPangoLeaseProvider : IPangoLeaseReservationProvider
{
    private readonly ISqlServerLeaseStore _store;
    private readonly ISqlServerLeaseReservationStore? _reservationStore;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a provider that uses the <c>dbo.PangoLeases</c> table.
    /// </summary>
    public SqlServerPangoLeaseProvider(string connectionString, TimeProvider? timeProvider = null)
        : this(new SqlServerLeaseStore(connectionString), timeProvider)
    {
    }

    /// <summary>
    /// Initializes a provider backed by a host-configured data source.
    /// </summary>
    public SqlServerPangoLeaseProvider(DbDataSource dataSource, TimeProvider? timeProvider = null)
        : this(CreateStore(dataSource), timeProvider)
    {
    }

    /// <summary>
    /// Initializes a provider that obtains a fresh connection from the supplied factory for every operation.
    /// </summary>
    public SqlServerPangoLeaseProvider(Func<DbConnection> connectionFactory, TimeProvider? timeProvider = null)
        : this(new SqlServerLeaseStore(connectionFactory), timeProvider)
    {
    }

    internal SqlServerPangoLeaseProvider(ISqlServerLeaseStore store, TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _reservationStore = store as ISqlServerLeaseReservationStore;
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
            "The configured SQL Server lease store does not support durable reservations.");
        var reservationId = Guid.NewGuid().ToString("N");
        await reservationStore.ReserveAsync(
            resource,
            reservationId,
            effectiveOptions.ReservationDuration,
            cancellationToken).ConfigureAwait(false);

        return new SqlServerPangoLeaseReservation(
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
            : new SqlServerPangoLease(
                _store,
                acquisition.Value,
                resource,
                options.LeaseDuration,
                _timeProvider);
    }

    private static SqlServerLeaseStore CreateStore(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return new SqlServerLeaseStore(dataSource.CreateConnection);
    }
}

internal interface ISqlServerLeaseStore
{
    ValueTask<SqlServerLeaseAcquisition?> TryAcquireAsync(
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

internal interface ISqlServerLeaseReservationStore
{
    ValueTask ReserveAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken);

    ValueTask<SqlServerLeaseAcquisition?> TryAcquireReservationAsync(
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

internal readonly record struct SqlServerLeaseAcquisition(string OwnerId, long FencingToken);

internal sealed class SqlServerLeaseStore : ISqlServerLeaseStore, ISqlServerLeaseReservationStore
{
    private const string AcquireCommand = """
        SET XACT_ABORT ON;
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        BEGIN TRANSACTION;
        DECLARE @currentToken bigint = NULL;
        DECLARE @expiresAtUtc datetime2(7) = NULL;
        DECLARE @resultToken bigint = NULL;
        DECLARE @hasReservation bit = 0;
        SELECT TOP (1) @hasReservation = 1
        FROM dbo.PangoLeaseReservations WITH (UPDLOCK, HOLDLOCK)
        WHERE ResourceHash = @resourceHash AND ExpiresAtUtc > SYSUTCDATETIME();
        SELECT @currentToken = FencingToken, @expiresAtUtc = ExpiresAtUtc
        FROM dbo.PangoLeases WITH (UPDLOCK, HOLDLOCK)
        WHERE Resource = @resource;
        IF @hasReservation = 0 AND @currentToken IS NULL
        BEGIN
            INSERT dbo.PangoLeases (Resource, OwnerId, ExpiresAtUtc, FencingToken)
            VALUES (@resource, @ownerId, DATEADD(MILLISECOND, @leaseDurationMilliseconds, SYSUTCDATETIME()), 1);
            SET @resultToken = 1;
        END
        ELSE IF @hasReservation = 0 AND @expiresAtUtc <= SYSUTCDATETIME()
        BEGIN
            SET @resultToken = @currentToken + 1;
            UPDATE dbo.PangoLeases
            SET OwnerId = @ownerId,
                ExpiresAtUtc = DATEADD(MILLISECOND, @leaseDurationMilliseconds, SYSUTCDATETIME()),
                FencingToken = @resultToken
            WHERE Resource = @resource;
        END
        COMMIT TRANSACTION;
        SELECT @resultToken;
        """;

    private const string RenewCommand = """
        UPDATE dbo.PangoLeases
        SET ExpiresAtUtc = DATEADD(MILLISECOND, @leaseDurationMilliseconds, SYSUTCDATETIME())
        WHERE Resource = @resource
          AND OwnerId = @ownerId
          AND ExpiresAtUtc > SYSUTCDATETIME();
        """;

    private const string ReleaseCommand = """
        UPDATE dbo.PangoLeases
        SET ExpiresAtUtc = SYSUTCDATETIME()
        WHERE Resource = @resource AND OwnerId = @ownerId;
        """;

    private const string ReserveCommand = """
        SET XACT_ABORT ON;
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        BEGIN TRANSACTION;
        DELETE dbo.PangoLeaseReservations
        WHERE ResourceHash = @resourceHash AND ExpiresAtUtc <= SYSUTCDATETIME();
        INSERT dbo.PangoLeaseReservations (ResourceHash, Resource, ReservationId, ExpiresAtUtc)
        VALUES (@resourceHash, @resource, @reservationId, DATEADD(MILLISECOND, @reservationDurationMilliseconds, SYSUTCDATETIME()));
        COMMIT TRANSACTION;
        """;

    private const string AcquireReservationCommand = """
        SET XACT_ABORT ON;
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        BEGIN TRANSACTION;
        DELETE dbo.PangoLeaseReservations
        WHERE ResourceHash = @resourceHash AND ExpiresAtUtc <= SYSUTCDATETIME();
        DECLARE @headReservationId char(32) = NULL;
        SELECT TOP (1) @headReservationId = ReservationId
        FROM dbo.PangoLeaseReservations WITH (UPDLOCK, HOLDLOCK)
        WHERE ResourceHash = @resourceHash
        ORDER BY Sequence;
        DECLARE @currentToken bigint = NULL;
        DECLARE @expiresAtUtc datetime2(7) = NULL;
        DECLARE @resultToken bigint = NULL;
        SELECT @currentToken = FencingToken, @expiresAtUtc = ExpiresAtUtc
        FROM dbo.PangoLeases WITH (UPDLOCK, HOLDLOCK)
        WHERE Resource = @resource;
        IF @headReservationId = @reservationId AND (@currentToken IS NULL OR @expiresAtUtc <= SYSUTCDATETIME())
        BEGIN
            IF @currentToken IS NULL
            BEGIN
                INSERT dbo.PangoLeases (Resource, OwnerId, ExpiresAtUtc, FencingToken)
                VALUES (@resource, @reservationId, DATEADD(MILLISECOND, @leaseDurationMilliseconds, SYSUTCDATETIME()), 1);
                SET @resultToken = 1;
            END
            ELSE
            BEGIN
                SET @resultToken = @currentToken + 1;
                UPDATE dbo.PangoLeases
                SET OwnerId = @reservationId,
                    ExpiresAtUtc = DATEADD(MILLISECOND, @leaseDurationMilliseconds, SYSUTCDATETIME()),
                    FencingToken = @resultToken
                WHERE Resource = @resource;
            END
            DELETE dbo.PangoLeaseReservations
            WHERE ResourceHash = @resourceHash AND ReservationId = @reservationId;
        END
        COMMIT TRANSACTION;
        SELECT @resultToken;
        """;

    private const string RenewReservationCommand = """
        UPDATE dbo.PangoLeaseReservations
        SET ExpiresAtUtc = DATEADD(MILLISECOND, @reservationDurationMilliseconds, SYSUTCDATETIME())
        WHERE ResourceHash = @resourceHash
          AND ReservationId = @reservationId
          AND ExpiresAtUtc > SYSUTCDATETIME();
        """;

    private const string CancelReservationCommand = """
        DELETE dbo.PangoLeaseReservations
        WHERE ResourceHash = @resourceHash AND ReservationId = @reservationId;
        """;

    private readonly Func<DbConnection> _connectionFactory;

    public SqlServerLeaseStore(string connectionString)
        : this(() => new SqlConnection(connectionString))
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    }

    internal SqlServerLeaseStore(Func<DbConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async ValueTask<SqlServerLeaseAcquisition?> TryAcquireAsync(
        string resource,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var ownerId = Guid.NewGuid().ToString("N");
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, AcquireCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        AddParameter(command, "@ownerId", ownerId, DbType.String);
        AddParameter(command, "@leaseDurationMilliseconds", ToMilliseconds(leaseDuration), DbType.Int32);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null || result is DBNull
            ? null
            : new SqlServerLeaseAcquisition(ownerId, Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture));
    }

    public async ValueTask<bool> RenewAsync(
        string resource,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, RenewCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@ownerId", ownerId, DbType.String);
        AddParameter(command, "@leaseDurationMilliseconds", ToMilliseconds(leaseDuration), DbType.Int32);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async ValueTask<bool> ReleaseAsync(
        string resource,
        string ownerId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, ReleaseCommand);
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
        await using var command = CreateCommand(connection, ReserveCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        AddParameter(command, "@reservationId", reservationId, DbType.String);
        AddParameter(command, "@reservationDurationMilliseconds", ToMilliseconds(reservationDuration), DbType.Int32);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<SqlServerLeaseAcquisition?> TryAcquireReservationAsync(
        string resource,
        string reservationId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, AcquireReservationCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        AddParameter(command, "@reservationId", reservationId, DbType.String);
        AddParameter(command, "@leaseDurationMilliseconds", ToMilliseconds(leaseDuration), DbType.Int32);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null || result is DBNull
            ? null
            : new SqlServerLeaseAcquisition(
                reservationId,
                Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture));
    }

    public async ValueTask<bool> RenewReservationAsync(
        string resource,
        string reservationId,
        TimeSpan reservationDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, RenewReservationCommand);
        AddParameter(command, "@resource", resource, DbType.String);
        AddParameter(command, "@resourceHash", GetResourceHash(resource), DbType.String);
        AddParameter(command, "@reservationId", reservationId, DbType.String);
        AddParameter(command, "@reservationDurationMilliseconds", ToMilliseconds(reservationDuration), DbType.Int32);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async ValueTask CancelReservationAsync(
        string resource,
        string reservationId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, CancelReservationCommand);
        AddParameter(command, "@resource", resource, DbType.String);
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

    private static DbCommand CreateCommand(DbConnection connection, string commandText)
    {
        var command = connection.CreateCommand();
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

    private static int ToMilliseconds(TimeSpan duration) => checked((int)Math.Ceiling(duration.TotalMilliseconds));

    private static string GetResourceHash(string resource) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resource)));
}

/// <summary>
/// Creates the SQL Server table used by <see cref="SqlServerPangoLeaseProvider"/>.
/// </summary>
public static class SqlServerPangoLeaseSchema
{
    /// <summary>
    /// Gets the idempotent schema creation script.
    /// </summary>
    public const string CreateScript = """
        IF OBJECT_ID(N'dbo.PangoLeases', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.PangoLeases
            (
                Resource nvarchar(450) NOT NULL CONSTRAINT PK_PangoLeases PRIMARY KEY,
                OwnerId char(32) NOT NULL,
                ExpiresAtUtc datetime2(7) NOT NULL,
                FencingToken bigint NOT NULL
            );
        END

        IF OBJECT_ID(N'dbo.PangoLeaseReservations', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.PangoLeaseReservations
            (
                ResourceHash char(64) NOT NULL,
                Resource nvarchar(450) NOT NULL,
                ReservationId char(32) NOT NULL,
                Sequence bigint IDENTITY(1, 1) NOT NULL,
                ExpiresAtUtc datetime2(7) NOT NULL,
                CONSTRAINT PK_PangoLeaseReservations PRIMARY KEY (ResourceHash, ReservationId)
            );
            CREATE INDEX IX_PangoLeaseReservations_ResourceHash_Sequence
                ON dbo.PangoLeaseReservations (ResourceHash, Sequence);
        END
        """;

    /// <summary>
    /// Creates the schema when it does not already exist.
    /// </summary>
    public static ValueTask EnsureCreatedAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return EnsureCreatedAsync(() => new SqlConnection(connectionString), cancellationToken);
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

internal sealed class SqlServerPangoLeaseReservation : PangoLeaseReservationBase
{
    private readonly ISqlServerLeaseReservationStore _store;
    private readonly string _reservationId;
    private readonly PangoLeaseOptions _options;
    private readonly TimeProvider _timeProvider;

    public SqlServerPangoLeaseReservation(
        ISqlServerLeaseReservationStore store,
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
            : new SqlServerPangoLease(
                (ISqlServerLeaseStore)_store,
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
