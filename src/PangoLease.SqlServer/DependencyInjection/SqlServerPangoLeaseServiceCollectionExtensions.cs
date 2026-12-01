using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using PangoLease.SqlServer;

namespace PangoLease.DependencyInjection;

/// <summary>
/// Registers SQL Server-backed PangoLease providers.
/// </summary>
public static class SqlServerPangoLeaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers a SQL Server provider from a connection string.
    /// </summary>
    public static IServiceCollection AddPangoLeaseSqlServer(
        this IServiceCollection services,
        string connectionString,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return services.AddPangoLeaseProvider(_ => new SqlServerPangoLeaseProvider(connectionString, timeProvider));
    }

    /// <summary>
    /// Registers a SQL Server provider backed by a host-configured data source.
    /// </summary>
    public static IServiceCollection AddPangoLeaseSqlServer(
        this IServiceCollection services,
        DbDataSource dataSource,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return services.AddPangoLeaseProvider(_ => new SqlServerPangoLeaseProvider(dataSource, timeProvider));
    }

    /// <summary>
    /// Registers a SQL Server provider resolved from a host-configured data source factory.
    /// </summary>
    public static IServiceCollection AddPangoLeaseSqlServer(
        this IServiceCollection services,
        Func<IServiceProvider, DbDataSource> dataSourceFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataSourceFactory);
        return services.AddPangoLeaseProvider(
            serviceProvider => new SqlServerPangoLeaseProvider(dataSourceFactory(serviceProvider), timeProvider));
    }

    /// <summary>
    /// Registers a SQL Server provider resolved from a custom connection factory.
    /// </summary>
    public static IServiceCollection AddPangoLeaseSqlServer(
        this IServiceCollection services,
        Func<IServiceProvider, DbConnection> connectionFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        return services.AddPangoLeaseProvider(
            serviceProvider => new SqlServerPangoLeaseProvider(
                () => connectionFactory(serviceProvider),
                timeProvider));
    }

    /// <summary>
    /// Registers a keyed SQL Server provider resolved from a custom connection factory.
    /// </summary>
    public static IServiceCollection AddKeyedPangoLeaseSqlServer(
        this IServiceCollection services,
        object serviceKey,
        Func<IServiceProvider, DbConnection> connectionFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        return services.AddKeyedPangoLeaseProvider(
            serviceKey,
            serviceProvider => new SqlServerPangoLeaseProvider(
                () => connectionFactory(serviceProvider),
                timeProvider));
    }
}
