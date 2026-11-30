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
        command.Protected().Verify("CreateDbParameter", Times.Exactly(8));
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

    private static Mock<DbCommand> CreateCommand(object scalarResult, int affectedRows)
    {
        var parameters = new Mock<DbParameterCollection>();
        parameters.Setup(x => x.Add(It.IsAny<object>())).Returns(0);
        var command = new Mock<DbCommand>();
        command.Protected().Setup<DbParameterCollection>("DbParameterCollection").Returns(parameters.Object);
        command.Protected().Setup<DbParameter>("CreateDbParameter").Returns(new Mock<DbParameter>().Object);
        command.Setup(x => x.ExecuteScalarAsync(It.IsAny<CancellationToken>())).ReturnsAsync(scalarResult);
        command.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(affectedRows);
        return command;
    }
}

internal sealed class FakeSqlServerLeaseStore : ISqlServerLeaseStore
{
    public SqlServerLeaseAcquisition? Acquisition { get; init; }

    public bool Renewed { get; init; } = true;

    public bool Released { get; init; } = true;

    public ValueTask<SqlServerLeaseAcquisition?> TryAcquireAsync(string resource, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Acquisition);

    public ValueTask<bool> RenewAsync(string resource, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) => ValueTask.FromResult(Renewed);

    public ValueTask<bool> ReleaseAsync(string resource, string ownerId, CancellationToken cancellationToken) => ValueTask.FromResult(Released);
}
