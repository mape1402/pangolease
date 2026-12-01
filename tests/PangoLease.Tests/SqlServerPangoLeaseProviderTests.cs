using Microsoft.Extensions.Time.Testing;
using Moq;
using Moq.Protected;
using PangoLease.SqlServer;
using System.Data.Common;

namespace PangoLease.Tests;

public sealed class SqlServerPangoLeaseProviderTests
{
    [Fact]
    public async Task TryAcquireAsync_returns_a_held_lease_with_the_store_fencing_token()
    {
        var store = new FakeSqlServerLeaseStore { Acquisition = new("owner", 21) };
        var provider = new SqlServerPangoLeaseProvider(store);

        await using var lease = await provider.TryAcquireAsync("orders:1");

        Assert.NotNull(lease);
        Assert.True(lease.IsHeld);
        Assert.Equal(21, lease.FencingToken);
    }

    [Fact]
    public async Task TryAcquireAsync_returns_null_when_sql_server_denies_the_lease()
    {
        var provider = new SqlServerPangoLeaseProvider(new FakeSqlServerLeaseStore());

        var lease = await provider.TryAcquireAsync("orders:1");

        Assert.Null(lease);
    }

    [Fact]
    public async Task TryAcquireAsync_retries_until_sql_server_grants_or_the_caller_cancels()
    {
        var successfulStore = new FakeSqlServerLeaseStore();
        successfulStore.Acquisitions.Enqueue(null);
        successfulStore.Acquisitions.Enqueue(new SqlServerLeaseAcquisition("owner", 43));
        var provider = new SqlServerPangoLeaseProvider(successfulStore);
        var options = new PangoLeaseOptions
        {
            AcquisitionTimeout = TimeSpan.FromSeconds(1),
            RetryInterval = TimeSpan.FromMilliseconds(1)
        };

        await using var lease = await provider.TryAcquireAsync("orders:1", options);

        Assert.Equal(43, lease!.FencingToken);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        var waitingProvider = new SqlServerPangoLeaseProvider(new FakeSqlServerLeaseStore());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await waitingProvider.TryAcquireAsync(
                "orders:2",
                new PangoLeaseOptions
                {
                    AcquisitionTimeout = Timeout.InfiniteTimeSpan,
                    RetryInterval = TimeSpan.FromMilliseconds(1)
                },
                cancellation.Token));
    }

    [Fact]
    public async Task TryAcquireAsync_returns_null_at_the_bounded_sql_server_deadline()
    {
        var clock = new FakeTimeProvider();
        var provider = new SqlServerPangoLeaseProvider(new FakeSqlServerLeaseStore(), clock);
        var pending = provider.TryAcquireAsync(
            "orders:1",
            new PangoLeaseOptions
            {
                AcquisitionTimeout = TimeSpan.FromMilliseconds(10),
                RetryInterval = TimeSpan.FromSeconds(1)
            }).AsTask();

        clock.Advance(TimeSpan.FromMilliseconds(10));

        Assert.Null(await pending);
    }

    [Fact]
    public async Task RenewAsync_marks_the_lease_lost_when_sql_server_rejects_the_owner()
    {
        var store = new FakeSqlServerLeaseStore { Acquisition = new("owner", 21), Renewed = false };
        var provider = new SqlServerPangoLeaseProvider(store);
        var lease = await provider.TryAcquireAsync("orders:1");

        await Assert.ThrowsAsync<PangoLeaseLostException>(async () => await lease!.RenewAsync());

        Assert.False(lease!.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReleaseAsync_marks_the_lease_lost_when_sql_server_no_longer_has_the_owner()
    {
        var store = new FakeSqlServerLeaseStore { Acquisition = new("owner", 21), Released = false };
        var provider = new SqlServerPangoLeaseProvider(store);
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Expiration_cancels_the_lost_token()
    {
        var clock = new FakeTimeProvider();
        var store = new FakeSqlServerLeaseStore { Acquisition = new("owner", 21) };
        var provider = new SqlServerPangoLeaseProvider(store, clock);
        var lease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.False(lease!.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task RenewAsync_extends_a_sql_server_lease()
    {
        var clock = new FakeTimeProvider();
        var provider = new SqlServerPangoLeaseProvider(new FakeSqlServerLeaseStore { Acquisition = new("owner", 21) }, clock);
        await using var lease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(5));
        await lease!.RenewAsync();
        clock.Advance(TimeSpan.FromSeconds(6));

        Assert.True(lease.IsHeld);
    }

    [Fact]
    public async Task ReleaseAsync_is_idempotent_for_a_sql_server_lease()
    {
        var provider = new SqlServerPangoLeaseProvider(new FakeSqlServerLeaseStore { Acquisition = new("owner", 21) });
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.ReleaseAsync();
        await lease.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.False(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReserveAsync_creates_a_durable_reservation_and_acquires_its_fencing_token()
    {
        var store = new FakeSqlServerLeaseStore { ReservationAcquisition = new("reservation", 84) };
        var provider = new SqlServerPangoLeaseProvider(store);
        var options = new PangoLeaseOptions { RetryInterval = TimeSpan.FromMilliseconds(1) };

        await using var reservation = await provider.ReserveAsync("orders:1", options);
        await using var lease = await reservation.AcquireAsync();

        Assert.Equal(1, store.ReservationsCreated);
        Assert.Equal(84, lease.FencingToken);
        Assert.False(reservation.IsPending);
    }

    [Fact]
    public async Task Reservation_acquisition_reports_loss_when_sql_server_no_longer_knows_the_ticket()
    {
        var store = new FakeSqlServerLeaseStore { ReservationRenewed = false };
        var provider = new SqlServerPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync("orders:1");

        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());

        Assert.Equal(1, store.ReservationsCanceled);
    }

    [Fact]
    public async Task Reservation_acquisition_handles_a_waiting_sql_server_ticket_before_it_is_lost()
    {
        var store = new FakeSqlServerLeaseStore { ReservationRenewed = false };
        store.ReservationRenewals.Enqueue(true);
        var provider = new SqlServerPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync(
            "orders:1",
            new PangoLeaseOptions { RetryInterval = TimeSpan.FromMilliseconds(1) });

        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());
    }

    [Fact]
    public async Task ReserveAsync_reports_when_a_custom_sql_server_store_has_no_reservation_capability()
    {
        var provider = new SqlServerPangoLeaseProvider(new LeaseOnlySqlServerStore());

        await Assert.ThrowsAsync<NotSupportedException>(async () => await provider.ReserveAsync("orders:1"));
    }

    [Fact]
    public async Task SqlServerLeaseStore_executes_parameterized_reservation_commands()
    {
        var command = CreateCommand(scalarResult: 22L, affectedRows: 1);
        var store = new SqlServerLeaseStore(() => CreateConnection(command.Object).Object);

        await store.ReserveAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var acquisition = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var renewed = await store.RenewReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        await store.CancelReservationAsync("orders:1", "reservation", CancellationToken.None);

        Assert.Equal(new SqlServerLeaseAcquisition("reservation", 22), acquisition);
        Assert.True(renewed);
        command.Protected().Verify("CreateDbParameter", Times.Exactly(15));
    }

    [Fact]
    public async Task SqlServerLeaseStore_denies_null_or_database_null_reservation_results()
    {
        var nullCommand = CreateCommand(scalarResult: null, affectedRows: 1);
        var databaseNullCommand = CreateCommand(scalarResult: DBNull.Value, affectedRows: 1);
        var nullStore = new SqlServerLeaseStore(() => CreateConnection(nullCommand.Object).Object);
        var databaseNullStore = new SqlServerLeaseStore(() => CreateConnection(databaseNullCommand.Object).Object);

        var nullResult = await nullStore.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var databaseNullResult = await databaseNullStore.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.Null(nullResult);
        Assert.Null(databaseNullResult);
    }

    [Fact]
    public async Task SqlServerLeaseStore_executes_parameterized_acquire_renew_and_release_commands()
    {
        var command = CreateCommand(scalarResult: 13L, affectedRows: 1);
        var store = new SqlServerLeaseStore(() => CreateConnection(command.Object).Object);

        var acquired = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);
        var renewed = await store.RenewAsync("orders:1", acquired!.Value.OwnerId, TimeSpan.FromSeconds(15), CancellationToken.None);
        var released = await store.ReleaseAsync("orders:1", acquired.Value.OwnerId, CancellationToken.None);

        Assert.Equal(13, acquired.Value.FencingToken);
        Assert.True(renewed);
        Assert.True(released);
        command.Protected().Verify("CreateDbParameter", Times.Exactly(9));
    }

    [Fact]
    public async Task SqlServerLeaseStore_reports_denied_acquisition_and_failed_owner_commands()
    {
        var command = CreateCommand(scalarResult: DBNull.Value, affectedRows: 0);
        var store = new SqlServerLeaseStore(() => CreateConnection(command.Object).Object);

        var acquired = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);
        var renewed = await store.RenewAsync("orders:1", "owner", TimeSpan.FromSeconds(15), CancellationToken.None);
        var released = await store.ReleaseAsync("orders:1", "owner", CancellationToken.None);

        Assert.Null(acquired);
        Assert.False(renewed);
        Assert.False(released);
    }

    [Fact]
    public async Task SqlServerLease_ignores_stale_expiration_callbacks_and_rejects_renewal_after_release()
    {
        var clock = new ManualTimeProvider();
        var provider = new SqlServerPangoLeaseProvider(new FakeSqlServerLeaseStore { Acquisition = new("owner", 1) }, clock);
        var lease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(5));
        await lease!.RenewAsync();
        clock.FireLatestTimer();
        Assert.True(lease.IsHeld);

        await lease.ReleaseAsync();
        clock.FireLatestTimer();
        await Assert.ThrowsAsync<PangoLeaseLostException>(async () => await lease.RenewAsync());
    }

    [Fact]
    public async Task SqlServer_schema_uses_the_supplied_connection_factory()
    {
        var command = CreateCommand(scalarResult: 0, affectedRows: 1);

        await SqlServerPangoLeaseSchema.EnsureCreatedAsync(() => CreateConnection(command.Object).Object);

        command.VerifySet(x => x.CommandText = SqlServerPangoLeaseSchema.CreateScript);
    }

    [Fact]
    public void SqlServer_public_constructors_validate_or_accept_connection_strings_without_connecting()
    {
        Assert.Throws<ArgumentException>(() => new SqlServerPangoLeaseProvider(""));
        _ = new SqlServerPangoLeaseProvider("Server=example");
        Assert.Throws<ArgumentException>(() => new SqlServerLeaseStore(""));
        _ = new SqlServerLeaseStore("Server=example");
    }

    [Fact]
    public async Task SqlServer_public_schema_initializer_opens_a_native_connection()
    {
        await Assert.ThrowsAnyAsync<Exception>(
            async () => await SqlServerPangoLeaseSchema.EnsureCreatedAsync(
                "Server=127.0.0.1,1;Database=PangoLease;User ID=sa;Password=invalid;Connect Timeout=1;Pooling=false"));
    }

    [Fact]
    public void SqlServer_constructors_reject_null_dependencies()
    {
        Assert.Throws<ArgumentNullException>(() => new SqlServerPangoLeaseProvider((ISqlServerLeaseStore)null!));
        Assert.Throws<ArgumentNullException>(() => new SqlServerLeaseStore((Func<DbConnection>)null!));
    }

    private static Mock<DbConnection> CreateConnection(DbCommand command)
    {
        var connection = new Mock<DbConnection>();
        connection.Setup(x => x.OpenAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(command);
        return connection;
    }

    private static Mock<DbCommand> CreateCommand(object? scalarResult, int affectedRows)
    {
        var parameters = new Mock<DbParameterCollection>();
        parameters.Setup(x => x.Add(It.IsAny<object>())).Returns(0);
        var command = new Mock<DbCommand>();
        command.Protected().Setup<DbParameterCollection>("DbParameterCollection").Returns(parameters.Object);
        command.Protected().Setup<DbParameter>("CreateDbParameter").Returns(new Mock<DbParameter>().Object);
        command.Setup(x => x.ExecuteScalarAsync(It.IsAny<CancellationToken>())).ReturnsAsync(scalarResult!);
        command.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(affectedRows);
        return command;
    }
}

internal sealed class FakeSqlServerLeaseStore : ISqlServerLeaseStore, ISqlServerLeaseReservationStore
{
    public SqlServerLeaseAcquisition? Acquisition { get; init; }

    public Queue<SqlServerLeaseAcquisition?> Acquisitions { get; } = new();

    public bool Renewed { get; init; } = true;

    public bool Released { get; init; } = true;

    public SqlServerLeaseAcquisition? ReservationAcquisition { get; init; }

    public bool ReservationRenewed { get; init; } = true;

    public Queue<bool> ReservationRenewals { get; } = new();

    public int ReservationsCreated { get; private set; }

    public int ReservationsCanceled { get; private set; }

    public ValueTask<SqlServerLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Acquisitions.Count > 0 ? Acquisitions.Dequeue() : Acquisition);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Renewed);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) => ValueTask.FromResult(Released);

    public ValueTask ReserveAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken)
    {
        ReservationsCreated++;
        return ValueTask.CompletedTask;
    }

    public ValueTask<SqlServerLeaseAcquisition?> TryAcquireReservationAsync(string resource, string reservationId, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ReservationAcquisition);

    public ValueTask<bool> RenewReservationAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ReservationRenewals.Count > 0 ? ReservationRenewals.Dequeue() : ReservationRenewed);

    public ValueTask CancelReservationAsync(string resource, string reservationId, CancellationToken cancellationToken)
    {
        ReservationsCanceled++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class LeaseOnlySqlServerStore : ISqlServerLeaseStore
{
    public ValueTask<SqlServerLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult<SqlServerLeaseAcquisition?>(null);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);
}
