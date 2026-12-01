using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PangoLease.Postgres;

namespace PangoLease.DependencyInjection;

/// <summary>
/// Registers PostgreSQL-backed PangoLease providers.
/// </summary>
public static class PostgresPangoLeaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers a PostgreSQL provider from a connection string.
    /// </summary>
    public static IServiceCollection AddPangoLeasePostgres(
        this IServiceCollection services,
        string connectionString,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return services.AddPangoLeaseProvider(_ => new PostgresPangoLeaseProvider(connectionString, timeProvider));
    }

    /// <summary>
    /// Registers a PostgreSQL provider that resolves a host-configured <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddPangoLeasePostgres(
        this IServiceCollection services,
        TimeProvider? timeProvider = null) => services.AddPangoLeaseProvider(
            serviceProvider => new PostgresPangoLeaseProvider(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                timeProvider));

    /// <summary>
    /// Registers a PostgreSQL provider backed by a host-configured data source.
    /// </summary>
    public static IServiceCollection AddPangoLeasePostgres(
        this IServiceCollection services,
        DbDataSource dataSource,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return services.AddPangoLeaseProvider(_ => new PostgresPangoLeaseProvider(dataSource, timeProvider));
    }

    /// <summary>
    /// Registers a PostgreSQL provider resolved from a host-configured data source factory.
    /// </summary>
    public static IServiceCollection AddPangoLeasePostgres(
        this IServiceCollection services,
        Func<IServiceProvider, DbDataSource> dataSourceFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataSourceFactory);
        return services.AddPangoLeaseProvider(
            serviceProvider => new PostgresPangoLeaseProvider(dataSourceFactory(serviceProvider), timeProvider));
    }

    /// <summary>
    /// Registers a PostgreSQL provider resolved from a custom connection factory.
    /// </summary>
    public static IServiceCollection AddPangoLeasePostgres(
        this IServiceCollection services,
        Func<IServiceProvider, DbConnection> connectionFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        return services.AddPangoLeaseProvider(
            serviceProvider => new PostgresPangoLeaseProvider(
                () => connectionFactory(serviceProvider),
                timeProvider));
    }

    /// <summary>
    /// Registers a keyed PostgreSQL provider resolved from a custom connection factory.
    /// </summary>
    public static IServiceCollection AddKeyedPangoLeasePostgres(
        this IServiceCollection services,
        object serviceKey,
        Func<IServiceProvider, DbConnection> connectionFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        return services.AddKeyedPangoLeaseProvider(
            serviceKey,
            serviceProvider => new PostgresPangoLeaseProvider(
                () => connectionFactory(serviceProvider),
                timeProvider));
    }
}
