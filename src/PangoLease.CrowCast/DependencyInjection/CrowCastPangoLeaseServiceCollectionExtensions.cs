using CrowCast;
using Microsoft.Extensions.DependencyInjection;
using PangoLease.CrowCast;

namespace PangoLease.DependencyInjection;

/// <summary>
/// Registers CrowCast decorators for DI-registered PangoLease providers.
/// </summary>
public static class CrowCastPangoLeaseServiceCollectionExtensions
{
    /// <summary>
    /// Replaces the default PangoLease contracts with advisory CrowCast decorators.
    /// </summary>
    /// <typeparam name="TProvider">The authoritative, reservation-capable provider registered with the container.</typeparam>
    /// <remarks>
    /// The underlying provider remains the authority for ownership, fencing tokens, and queue order.
    /// </remarks>
    public static IServiceCollection AddPangoLeaseCrowCast<TProvider>(
        this IServiceCollection services,
        PangoLeaseCrowCastOptions? options = null)
        where TProvider : class, IPangoLeaseReservationProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IPangoLeaseProvider>(serviceProvider => new CrowCastPangoLeaseProvider(
            serviceProvider.GetRequiredService<TProvider>(),
            serviceProvider.GetRequiredService<ICrowCast>(),
            options));
        services.AddSingleton<IPangoLeaseReservationProvider>(serviceProvider => new CrowCastPangoLeaseReservationProvider(
            serviceProvider.GetRequiredService<TProvider>(),
            serviceProvider.GetRequiredService<ICrowCast>(),
            options));
        return services;
    }

    /// <summary>
    /// Registers a keyed advisory CrowCast decorator around a keyed provider.
    /// </summary>
    public static IServiceCollection AddKeyedPangoLeaseCrowCast<TProvider>(
        this IServiceCollection services,
        object serviceKey,
        PangoLeaseCrowCastOptions? options = null)
        where TProvider : class, IPangoLeaseReservationProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        services.AddKeyedSingleton<IPangoLeaseProvider>(serviceKey, (serviceProvider, key) => new CrowCastPangoLeaseProvider(
            serviceProvider.GetRequiredKeyedService<TProvider>(key),
            serviceProvider.GetRequiredService<ICrowCast>(),
            options));
        services.AddKeyedSingleton<IPangoLeaseReservationProvider>(serviceKey, (serviceProvider, key) => new CrowCastPangoLeaseReservationProvider(
            serviceProvider.GetRequiredKeyedService<TProvider>(key),
            serviceProvider.GetRequiredService<ICrowCast>(),
            options));
        return services;
    }
}
