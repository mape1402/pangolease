using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using Npgsql;
using PangoLease.DependencyInjection;
using PangoLease.MongoDB;
using PangoLease.Postgres;
using PangoLease.Redis;
using PangoLease.SqlServer;
using StackExchange.Redis;

namespace PangoLease.Tests;

public sealed class DistributedProviderDependencyInjectionTests
{
    [Fact]
    public void Redis_and_mongodb_support_instance_factory_and_keyed_registrations()
    {
        var database = new Mock<IDatabase>();
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        var mongoDatabase = new MongoClient("mongodb://127.0.0.1:1").GetDatabase("PangoLeaseTests");
        var services = new ServiceCollection();
        services.AddPangoLeaseRedis(multiplexer.Object);
        services.AddPangoLeaseRedis(_ => multiplexer.Object, "factory");
        services.AddKeyedPangoLeaseRedis("redis", _ => multiplexer.Object);
        services.AddPangoLeaseMongoDB(mongoDatabase);
        services.AddPangoLeaseMongoDB(_ => mongoDatabase, "FactoryLeases");
        services.AddKeyedPangoLeaseMongoDB("mongo", _ => mongoDatabase);

        using var serviceProvider = services.BuildServiceProvider();

        Assert.Equal(2, serviceProvider.GetServices<RedisPangoLeaseProvider>().Count());
        Assert.IsType<RedisPangoLeaseProvider>(serviceProvider.GetRequiredKeyedService<IPangoLeaseProvider>("redis"));
        Assert.Equal(2, serviceProvider.GetServices<MongoPangoLeaseProvider>().Count());
        Assert.IsType<MongoPangoLeaseProvider>(serviceProvider.GetRequiredKeyedService<IPangoLeaseReservationProvider>("mongo"));
        Assert.Throws<ArgumentNullException>(() => RedisPangoLeaseServiceCollectionExtensions.AddPangoLeaseRedis(new ServiceCollection(), (IConnectionMultiplexer)null!));
        Assert.Throws<ArgumentNullException>(() => RedisPangoLeaseServiceCollectionExtensions.AddPangoLeaseRedis(new ServiceCollection(), (Func<IServiceProvider, IConnectionMultiplexer>)null!));
        Assert.Throws<ArgumentNullException>(() => MongoPangoLeaseServiceCollectionExtensions.AddPangoLeaseMongoDB(new ServiceCollection(), (IMongoDatabase)null!));
        Assert.Throws<ArgumentNullException>(() => MongoPangoLeaseServiceCollectionExtensions.AddPangoLeaseMongoDB(new ServiceCollection(), (Func<IServiceProvider, IMongoDatabase>)null!));
    }

    [Fact]
    public void SqlServer_and_postgres_support_connection_strings_data_sources_and_connection_factories()
    {
        using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=pangolease;Username=postgres;Password=invalid;Timeout=1;Pooling=false");
        var services = new ServiceCollection();
        services.AddPangoLeaseSqlServer("Server=127.0.0.1,1;Database=PangoLease;User ID=sa;Password=invalid");
        services.AddPangoLeaseSqlServer(dataSource);
        services.AddPangoLeaseSqlServer(_ => (DbDataSource)dataSource);
        services.AddPangoLeaseSqlServer(_ => (DbConnection)new NpgsqlConnection(dataSource.ConnectionString));
        services.AddKeyedPangoLeaseSqlServer("sql", _ => (DbConnection)new NpgsqlConnection(dataSource.ConnectionString));
        services.AddSingleton(dataSource);
        services.AddPangoLeasePostgres();
        services.AddPangoLeasePostgres(dataSource.ConnectionString);
        services.AddPangoLeasePostgres(dataSource);
        services.AddPangoLeasePostgres(_ => (DbDataSource)dataSource);
        services.AddPangoLeasePostgres(_ => (DbConnection)new NpgsqlConnection(dataSource.ConnectionString));
        services.AddKeyedPangoLeasePostgres("postgres", _ => (DbConnection)new NpgsqlConnection(dataSource.ConnectionString));

        using var serviceProvider = services.BuildServiceProvider();

        Assert.Equal(4, serviceProvider.GetServices<SqlServerPangoLeaseProvider>().Count());
        Assert.IsType<SqlServerPangoLeaseProvider>(serviceProvider.GetRequiredKeyedService<IPangoLeaseProvider>("sql"));
        Assert.Equal(5, serviceProvider.GetServices<PostgresPangoLeaseProvider>().Count());
        Assert.IsType<PostgresPangoLeaseProvider>(serviceProvider.GetRequiredKeyedService<IPangoLeaseReservationProvider>("postgres"));
        Assert.Throws<ArgumentException>(() => SqlServerPangoLeaseServiceCollectionExtensions.AddPangoLeaseSqlServer(new ServiceCollection(), ""));
        Assert.Throws<ArgumentNullException>(() => SqlServerPangoLeaseServiceCollectionExtensions.AddPangoLeaseSqlServer(new ServiceCollection(), (DbDataSource)null!));
        Assert.Throws<ArgumentNullException>(() => SqlServerPangoLeaseServiceCollectionExtensions.AddPangoLeaseSqlServer(new ServiceCollection(), (Func<IServiceProvider, DbDataSource>)null!));
        Assert.Throws<ArgumentNullException>(() => SqlServerPangoLeaseServiceCollectionExtensions.AddPangoLeaseSqlServer(new ServiceCollection(), (Func<IServiceProvider, DbConnection>)null!));
        Assert.Throws<ArgumentException>(() => PostgresPangoLeaseServiceCollectionExtensions.AddPangoLeasePostgres(new ServiceCollection(), ""));
        Assert.Throws<ArgumentNullException>(() => PostgresPangoLeaseServiceCollectionExtensions.AddPangoLeasePostgres(new ServiceCollection(), (DbDataSource)null!));
        Assert.Throws<ArgumentNullException>(() => PostgresPangoLeaseServiceCollectionExtensions.AddPangoLeasePostgres(new ServiceCollection(), (Func<IServiceProvider, DbDataSource>)null!));
        Assert.Throws<ArgumentNullException>(() => PostgresPangoLeaseServiceCollectionExtensions.AddPangoLeasePostgres(new ServiceCollection(), (Func<IServiceProvider, DbConnection>)null!));
    }

    [Fact]
    public void Direct_database_provider_constructors_accept_host_configured_data_sources_and_connection_factories()
    {
        using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=pangolease;Username=postgres;Password=invalid;Timeout=1;Pooling=false");

        _ = new SqlServerPangoLeaseProvider(dataSource);
        _ = new SqlServerPangoLeaseProvider(() => new NpgsqlConnection(dataSource.ConnectionString));
        _ = new PostgresPangoLeaseProvider(dataSource);
        _ = new PostgresPangoLeaseProvider(() => new NpgsqlConnection(dataSource.ConnectionString));

        Assert.Throws<ArgumentNullException>(() => new SqlServerPangoLeaseProvider((DbDataSource)null!));
        Assert.Throws<ArgumentNullException>(() => new SqlServerPangoLeaseProvider((Func<DbConnection>)null!));
        Assert.Throws<ArgumentNullException>(() => new PostgresPangoLeaseProvider((DbDataSource)null!));
        Assert.Throws<ArgumentNullException>(() => new PostgresPangoLeaseProvider((Func<DbConnection>)null!));
    }

    [Fact]
    public async Task Connection_factory_and_data_source_paths_are_used_by_database_providers_and_schema_initializers()
    {
        var dataSource = new ThrowingDataSource();
        var services = new ServiceCollection();
        services.AddPangoLeaseSqlServer(_ => (DbConnection)new ThrowingDbConnection());
        services.AddKeyedPangoLeaseSqlServer("sql", _ => (DbConnection)new ThrowingDbConnection());
        services.AddPangoLeasePostgres(_ => (DbConnection)new ThrowingDbConnection());
        services.AddKeyedPangoLeasePostgres("postgres", _ => (DbConnection)new ThrowingDbConnection());

        using var serviceProvider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await serviceProvider
            .GetRequiredService<SqlServerPangoLeaseProvider>()
            .TryAcquireAsync("orders:1"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await serviceProvider
            .GetRequiredKeyedService<IPangoLeaseProvider>("sql")
            .TryAcquireAsync("orders:1"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await serviceProvider
            .GetRequiredService<PostgresPangoLeaseProvider>()
            .TryAcquireAsync("orders:1"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await serviceProvider
            .GetRequiredKeyedService<IPangoLeaseProvider>("postgres")
            .TryAcquireAsync("orders:1"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await SqlServerPangoLeaseSchema.EnsureCreatedAsync(dataSource));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await PostgresPangoLeaseSchema.EnsureCreatedAsync(dataSource));
    }

    private sealed class ThrowingDataSource : DbDataSource
    {
        public override string ConnectionString => string.Empty;

        protected override DbConnection CreateDbConnection() => new ThrowingDbConnection();
    }

    private sealed class ThrowingDbConnection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => string.Empty;

        public override string DataSource => string.Empty;

        public override string ServerVersion => string.Empty;

        public override System.Data.ConnectionState State => System.Data.ConnectionState.Closed;

        public override void ChangeDatabase(string databaseName) => throw new InvalidOperationException("Connection factory invoked.");

        public override void Close()
        {
        }

        public override void Open() => throw new InvalidOperationException("Connection factory invoked.");

        public override Task OpenAsync(CancellationToken cancellationToken) => Task.FromException(new InvalidOperationException("Connection factory invoked."));

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new InvalidOperationException("Connection factory invoked.");

        protected override DbCommand CreateDbCommand() => throw new InvalidOperationException("Connection factory invoked.");
    }
}
