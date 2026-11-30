using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace PangoLease.SqlServer;

/// <summary>
/// Coordinates distributed leases through a SQL Server lease table.
/// </summary>
public sealed class SqlServerPangoLeaseProvider : IPangoLeaseProvider
{
    private readonly ISqlServerLeaseStore _store;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a provider that uses the <c>dbo.PangoLeases</c> table.
    /// </summary>
    public SqlServerPangoLeaseProvider(string connectionString, TimeProvider? timeProvider = null)
        : this(new SqlServerLeaseStore(connectionString), timeProvider)
    {
    }

    internal SqlServerPangoLeaseProvider(ISqlServerLeaseStore store, TimeProvider? timeProvider = null)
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
            : new SqlServerPangoLease(
                _store,
                acquisition.Value,
                resource,
                effectiveOptions.LeaseDuration,
                _timeProvider);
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

internal readonly record struct SqlServerLeaseAcquisition(string OwnerId, long FencingToken);

internal sealed class SqlServerLeaseStore : ISqlServerLeaseStore
{
    private const string AcquireCommand = """
        SET XACT_ABORT ON;
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        BEGIN TRANSACTION;
        DECLARE @currentToken bigint = NULL;
        DECLARE @expiresAtUtc datetime2(7) = NULL;
        DECLARE @resultToken bigint = NULL;
        SELECT @currentToken = FencingToken, @expiresAtUtc = ExpiresAtUtc
        FROM dbo.PangoLeases WITH (UPDLOCK, HOLDLOCK)
        WHERE Resource = @resource;
        IF @currentToken IS NULL
        BEGIN
            INSERT dbo.PangoLeases (Resource, OwnerId, ExpiresAtUtc, FencingToken)
            VALUES (@resource, @ownerId, DATEADD(MILLISECOND, @leaseDurationMilliseconds, SYSUTCDATETIME()), 1);
            SET @resultToken = 1;
        END
        ELSE IF @expiresAtUtc <= SYSUTCDATETIME()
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
        """;

    /// <summary>
    /// Creates the schema when it does not already exist.
    /// </summary>
    public static async ValueTask EnsureCreatedAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        await EnsureCreatedAsync(() => new SqlConnection(connectionString), cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask EnsureCreatedAsync(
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
