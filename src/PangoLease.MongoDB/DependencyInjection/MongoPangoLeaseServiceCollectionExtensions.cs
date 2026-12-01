using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using PangoLease.MongoDB;

namespace PangoLease.DependencyInjection;

/// <summary>
/// Registers MongoDB-backed PangoLease providers.
/// </summary>
public static class MongoPangoLeaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers a MongoDB provider backed by an existing database handle.
    /// </summary>
    public static IServiceCollection AddPangoLeaseMongoDB(
        this IServiceCollection services,
        IMongoDatabase database,
        string collectionName = "PangoLeases",
        MongoPangoLeaseProviderOptions? providerOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        return services.AddPangoLeaseProvider(
            _ => new MongoPangoLeaseProvider(database, collectionName, providerOptions, timeProvider));
    }

    /// <summary>
    /// Registers a MongoDB provider resolved from the host's database factory.
    /// </summary>
    public static IServiceCollection AddPangoLeaseMongoDB(
        this IServiceCollection services,
        Func<IServiceProvider, IMongoDatabase> databaseFactory,
        string collectionName = "PangoLeases",
        MongoPangoLeaseProviderOptions? providerOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(databaseFactory);
        return services.AddPangoLeaseProvider(
            serviceProvider => new MongoPangoLeaseProvider(
                databaseFactory(serviceProvider),
                collectionName,
                providerOptions,
                timeProvider));
    }

    /// <summary>
    /// Registers a keyed MongoDB provider for hosts that use multiple coordination backends.
    /// </summary>
    public static IServiceCollection AddKeyedPangoLeaseMongoDB(
        this IServiceCollection services,
        object serviceKey,
        Func<IServiceProvider, IMongoDatabase> databaseFactory,
        string collectionName = "PangoLeases",
        MongoPangoLeaseProviderOptions? providerOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(databaseFactory);
        return services.AddKeyedPangoLeaseProvider(
            serviceKey,
            serviceProvider => new MongoPangoLeaseProvider(
                databaseFactory(serviceProvider),
                collectionName,
                providerOptions,
                timeProvider));
    }
}
