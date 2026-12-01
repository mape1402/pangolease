using Microsoft.Extensions.Time.Testing;
using Moq;
using Moq.Protected;
using PangoLease.Postgres;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace PangoLease.Tests;

public sealed class PostgresPangoLeaseProviderTests
{
    [Fact]
    public async Task TryAcquireAsync_returns_a_held_lease_with_the_store_fencing_token()
    {
        var provider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore { Acquisition = new("owner", 21) });

        await using var lease = await provider.TryAcquireAsync("orders:1");

        Assert.NotNull(lease);
        Assert.True(lease.IsHeld);
        Assert.Equal(21, lease.FencingToken);
    }

    [Fact]
    public async Task TryAcquireAsync_returns_null_when_postgres_denies_the_lease()
    {
        var provider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore());

        Assert.Null(await provider.TryAcquireAsync("orders:1"));
    }

    [Fact]
    public async Task TryAcquireAsync_retries_until_postgres_grants_or_the_caller_cancels()
    {
        var successfulStore = new FakePostgresLeaseStore();
        successfulStore.Acquisitions.Enqueue(null);
        successfulStore.Acquisitions.Enqueue(new PostgresLeaseAcquisition("owner", 43));
        var provider = new PostgresPangoLeaseProvider(successfulStore);

        await using var lease = await provider.TryAcquireAsync(
            "orders:1",
            new PangoLeaseOptions { AcquisitionTimeout = TimeSpan.FromSeconds(1), RetryInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal(43, lease!.FencingToken);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        var waitingProvider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waitingProvider.TryAcquireAsync(
            "orders:2",
            new PangoLeaseOptions { AcquisitionTimeout = Timeout.InfiniteTimeSpan, RetryInterval = TimeSpan.FromMilliseconds(1) },
            cancellation.Token));
    }

    [Fact]
    public async Task TryAcquireAsync_returns_null_at_the_bounded_postgres_deadline()
    {
        var clock = new FakeTimeProvider();
        var provider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore(), clock);
        var pending = provider.TryAcquireAsync(
            "orders:1",
            new PangoLeaseOptions { AcquisitionTimeout = TimeSpan.FromMilliseconds(10), RetryInterval = TimeSpan.FromSeconds(1) }).AsTask();

        clock.Advance(TimeSpan.FromMilliseconds(10));

        Assert.Null(await pending);
    }

    [Fact]
    public async Task RenewAsync_marks_the_lease_lost_when_postgres_rejects_the_owner()
    {
        var provider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore { Acquisition = new("owner", 21), Renewed = false });
        var lease = await provider.TryAcquireAsync("orders:1");

        await Assert.ThrowsAsync<PangoLeaseLostException>(async () => await lease!.RenewAsync());

        Assert.False(lease!.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReleaseAsync_marks_the_lease_lost_when_postgres_no_longer_has_the_owner()
    {
        var provider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore { Acquisition = new("owner", 21), Released = false });
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.True(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Expiration_cancels_the_lost_token_and_renewal_extends_a_postgres_lease()
    {
        var clock = new FakeTimeProvider();
        var provider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore { Acquisition = new("owner", 21) }, clock);
        await using var renewedLease = await provider.TryAcquireAsync("orders:1", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });

        clock.Advance(TimeSpan.FromSeconds(5));
        await renewedLease!.RenewAsync();
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.True(renewedLease.IsHeld);

        var expiredLease = await provider.TryAcquireAsync("orders:2", new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(10) });
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(expiredLease!.IsHeld);
        Assert.True(expiredLease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReleaseAsync_is_idempotent_and_rejects_renewal_after_release()
    {
        var provider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore { Acquisition = new("owner", 21) });
        var lease = await provider.TryAcquireAsync("orders:1");

        await lease!.ReleaseAsync();
        await lease.ReleaseAsync();

        Assert.False(lease.IsHeld);
        Assert.False(lease.LostToken.IsCancellationRequested);
        await Assert.ThrowsAsync<PangoLeaseLostException>(async () => await lease.RenewAsync());
    }

    [Fact]
    public async Task Postgres_lease_ignores_stale_expiration_callbacks()
    {
        var clock = new ManualTimeProvider();
        var provider = new PostgresPangoLeaseProvider(new FakePostgresLeaseStore { Acquisition = new("owner", 1) }, clock);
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
    public async Task ReserveAsync_creates_a_durable_reservation_and_acquires_its_fencing_token()
    {
        var store = new FakePostgresLeaseStore { ReservationAcquisition = new("reservation", 84) };
        var provider = new PostgresPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync("orders:1", new PangoLeaseOptions { RetryInterval = TimeSpan.FromMilliseconds(1) });
        await using var lease = await reservation.AcquireAsync();

        Assert.Equal(1, store.ReservationsCreated);
        Assert.Equal(84, lease.FencingToken);
        Assert.False(reservation.IsPending);
    }

    [Fact]
    public async Task Reservation_acquisition_reports_loss_when_postgres_no_longer_knows_the_ticket()
    {
        var store = new FakePostgresLeaseStore { ReservationRenewed = false };
        var provider = new PostgresPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync("orders:1");

        await Assert.ThrowsAsync<PangoLeaseReservationLostException>(async () => await reservation.AcquireAsync());

        Assert.Equal(1, store.ReservationsCanceled);
    }

    [Fact]
    public async Task Reservation_acquisition_can_wait_before_caller_cancellation()
    {
        var store = new FakePostgresLeaseStore();
        store.ReservationAcquisitions.Enqueue(null);
        var provider = new PostgresPangoLeaseProvider(store);
        await using var reservation = await provider.ReserveAsync(
            "orders:1",
            new PangoLeaseOptions { RetryInterval = TimeSpan.FromMilliseconds(1) });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reservation.AcquireAsync(cancellation.Token));

        Assert.Equal(1, store.ReservationsCanceled);
    }

    [Fact]
    public async Task ReserveAsync_reports_when_a_custom_postgres_store_has_no_reservation_capability()
    {
        var provider = new PostgresPangoLeaseProvider(new LeaseOnlyPostgresStore());

        await Assert.ThrowsAsync<NotSupportedException>(async () => await provider.ReserveAsync("orders:1"));
    }

    [Fact]
    public async Task PostgresLeaseStore_executes_parameterized_commands_for_all_operations()
    {
        var command = CreateCommand(new object?[] { false, 13L, "reservation", 22L });
        var store = new PostgresLeaseStore(() => CreateConnection(command.Object));

        var acquired = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);
        await store.ReserveAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var reservation = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var renewed = await store.RenewAsync("orders:1", acquired!.Value.OwnerId, TimeSpan.FromSeconds(15), CancellationToken.None);
        var released = await store.ReleaseAsync("orders:1", acquired.Value.OwnerId, CancellationToken.None);
        var reservationRenewed = await store.RenewReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        await store.CancelReservationAsync("orders:1", "reservation", CancellationToken.None);

        Assert.Equal(13, acquired.Value.FencingToken);
        Assert.Equal(new PostgresLeaseAcquisition("reservation", 22), reservation);
        Assert.True(renewed);
        Assert.True(released);
        Assert.True(reservationRenewed);
        command.Protected().Verify("CreateDbParameter", Times.Exactly(31));
    }

    [Fact]
    public async Task PostgresLeaseStore_denies_occupied_or_invalid_acquisition_results()
    {
        var command = CreateCommand(new object?[] { true, null, "reservation", DBNull.Value, false, DBNull.Value, DBNull.Value });
        var store = new PostgresLeaseStore(() => CreateConnection(command.Object));

        var occupied = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);
        var missingHead = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var deniedToken = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);
        var missingToken = await store.TryAcquireAsync("orders:1", TimeSpan.FromSeconds(15), CancellationToken.None);
        var databaseNullHead = await store.TryAcquireReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.Null(occupied);
        Assert.Null(missingHead);
        Assert.Null(deniedToken);
        Assert.Null(missingToken);
        Assert.Null(databaseNullHead);
    }

    [Fact]
    public async Task PostgresLeaseStore_reports_failed_owner_updates()
    {
        var command = CreateCommand(Array.Empty<object?>(), affectedRows: 0);
        var store = new PostgresLeaseStore(() => CreateConnection(command.Object));

        Assert.False(await store.RenewAsync("orders:1", "owner", TimeSpan.FromSeconds(15), CancellationToken.None));
        Assert.False(await store.ReleaseAsync("orders:1", "owner", CancellationToken.None));
        Assert.False(await store.RenewReservationAsync("orders:1", "reservation", TimeSpan.FromSeconds(15), CancellationToken.None));
    }

    [Fact]
    public async Task Postgres_schema_uses_the_supplied_connection_factory()
    {
        var command = CreateCommand(Array.Empty<object?>());

        await PostgresPangoLeaseSchema.EnsureCreatedAsync(() => CreateConnection(command.Object));

        command.VerifySet(x => x.CommandText = PostgresPangoLeaseSchema.CreateScript);
    }

    [Fact]
    public void Postgres_public_constructors_validate_dependencies_and_connection_strings()
    {
        Assert.Throws<ArgumentException>(() => new PostgresPangoLeaseProvider(""));
        _ = new PostgresPangoLeaseProvider("Host=example");
        Assert.Throws<ArgumentException>(() => new PostgresLeaseStore(""));
        _ = new PostgresLeaseStore("Host=example");
        Assert.Throws<ArgumentNullException>(() => new PostgresPangoLeaseProvider((IPostgresLeaseStore)null!));
        Assert.Throws<ArgumentNullException>(() => new PostgresLeaseStore((Func<DbConnection>)null!));
    }

    [Fact]
    public async Task Postgres_public_schema_initializer_opens_a_native_connection()
    {
        await Assert.ThrowsAnyAsync<Exception>(async () => await PostgresPangoLeaseSchema.EnsureCreatedAsync(
            "Host=127.0.0.1;Port=1;Database=PangoLease;Username=postgres;Password=invalid;Timeout=1;Pooling=false"));
    }

    private static DbConnection CreateConnection(DbCommand command) => new TestDbConnection(command);

    private sealed class TestDbConnection : DbConnection
    {
        private readonly DbCommand _command;
        private readonly DbTransaction _transaction = new TestDbTransaction();

        public TestDbConnection(DbCommand command) => _command = command;

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => string.Empty;

        public override string DataSource => string.Empty;

        public override string ServerVersion => string.Empty;

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName)
        {
        }

        public override void Close()
        {
        }

        public override void Open()
        {
        }

        public override Task OpenAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => _transaction;

        protected override DbCommand CreateDbCommand() => _command;
    }

    private static Mock<DbCommand> CreateCommand(IEnumerable<object?> scalarResults, int affectedRows = 1)
    {
        var results = new Queue<object?>(scalarResults);
        var parameters = new Mock<DbParameterCollection>();
        parameters.Setup(x => x.Add(It.IsAny<object>())).Returns(0);
        var command = new Mock<DbCommand>();
        command.SetupProperty(x => x.CommandText);
        command.Protected().Setup<DbParameterCollection>("DbParameterCollection").Returns(parameters.Object);
        command.Protected().Setup<DbParameter>("CreateDbParameter").Returns(new Mock<DbParameter>().Object);
        command.Setup(x => x.ExecuteScalarAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => results.Count == 0 ? null : results.Dequeue());
        command.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(affectedRows);
        return command;
    }

    private sealed class TestDbTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit()
        {
        }

        public override Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public override void Rollback()
        {
        }
    }
}

internal sealed class FakePostgresLeaseStore : IPostgresLeaseStore, IPostgresLeaseReservationStore
{
    public PostgresLeaseAcquisition? Acquisition { get; init; }

    public Queue<PostgresLeaseAcquisition?> Acquisitions { get; } = new();

    public bool Renewed { get; init; } = true;

    public bool Released { get; init; } = true;

    public PostgresLeaseAcquisition? ReservationAcquisition { get; init; }

    public Queue<PostgresLeaseAcquisition?> ReservationAcquisitions { get; } = new();

    public bool ReservationRenewed { get; init; } = true;

    public int ReservationsCreated { get; private set; }

    public int ReservationsCanceled { get; private set; }

    public ValueTask<PostgresLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Acquisitions.Count > 0 ? Acquisitions.Dequeue() : Acquisition);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Renewed);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) => ValueTask.FromResult(Released);

    public ValueTask ReserveAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken)
    {
        ReservationsCreated++;
        return ValueTask.CompletedTask;
    }

    public ValueTask<PostgresLeaseAcquisition?> TryAcquireReservationAsync(string resource, string reservationId, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ReservationAcquisitions.Count > 0 ? ReservationAcquisitions.Dequeue() : ReservationAcquisition);

    public ValueTask<bool> RenewReservationAsync(string resource, string reservationId, TimeSpan reservationDuration, CancellationToken cancellationToken) => ValueTask.FromResult(ReservationRenewed);

    public ValueTask CancelReservationAsync(string resource, string reservationId, CancellationToken cancellationToken)
    {
        ReservationsCanceled++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class LeaseOnlyPostgresStore : IPostgresLeaseStore
{
    public ValueTask<PostgresLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        ValueTask.FromResult<PostgresLeaseAcquisition?>(null);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(false);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
}
