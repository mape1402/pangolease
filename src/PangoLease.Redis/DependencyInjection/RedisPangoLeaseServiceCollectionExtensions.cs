using Microsoft.Extensions.DependencyInjection;
using PangoLease.Redis;
using StackExchange.Redis;

namespace PangoLease.DependencyInjection;

/// <summary>
/// Registers Redis-backed PangoLease providers.
/// </summary>
public static class RedisPangoLeaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers a Redis provider backed by an existing multiplexer.
    /// </summary>
    public static IServiceCollection AddPangoLeaseRedis(
        this IServiceCollection services,
        IConnectionMultiplexer connectionMultiplexer,
        string keyPrefix = "pangolease",
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionMultiplexer);
        return services.AddPangoLeaseProvider(
            _ => new RedisPangoLeaseProvider(connectionMultiplexer, keyPrefix, timeProvider));
    }

    /// <summary>
    /// Registers a Redis provider resolved from the host's multiplexer factory.
    /// </summary>
    public static IServiceCollection AddPangoLeaseRedis(
        this IServiceCollection services,
        Func<IServiceProvider, IConnectionMultiplexer> connectionMultiplexerFactory,
        string keyPrefix = "pangolease",
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionMultiplexerFactory);
        return services.AddPangoLeaseProvider(
            serviceProvider => new RedisPangoLeaseProvider(
                connectionMultiplexerFactory(serviceProvider),
                keyPrefix,
                timeProvider));
    }

    /// <summary>
    /// Registers a keyed Redis provider for hosts that use multiple coordination backends.
    /// </summary>
    public static IServiceCollection AddKeyedPangoLeaseRedis(
        this IServiceCollection services,
        object serviceKey,
        Func<IServiceProvider, IConnectionMultiplexer> connectionMultiplexerFactory,
        string keyPrefix = "pangolease",
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionMultiplexerFactory);
        return services.AddKeyedPangoLeaseProvider(
            serviceKey,
            serviceProvider => new RedisPangoLeaseProvider(
                connectionMultiplexerFactory(serviceProvider),
                keyPrefix,
                timeProvider));
    }
}
