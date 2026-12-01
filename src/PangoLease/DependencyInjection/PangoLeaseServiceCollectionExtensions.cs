using Microsoft.Extensions.DependencyInjection;
using PangoLease.Local;

namespace PangoLease.DependencyInjection;

/// <summary>
/// Registers PangoLease providers with the Microsoft dependency injection container.
/// </summary>
public static class PangoLeaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers the in-process provider as the default PangoLease provider.
    /// </summary>
    /// <remarks>
    /// The registration is a singleton because the provider owns the in-process lease state.
    /// </remarks>
    public static IServiceCollection AddPangoLeaseLocal(
        this IServiceCollection services,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddPangoLeaseProvider(
            serviceProvider => new LocalPangoLeaseProvider(
                timeProvider ?? serviceProvider.GetService<TimeProvider>()));
    }

    /// <summary>
    /// Registers a reservation-capable provider as the default PangoLease provider.
    /// </summary>
    public static IServiceCollection AddPangoLeaseProvider<TProvider>(
        this IServiceCollection services,
        Func<IServiceProvider, TProvider> providerFactory)
        where TProvider : class, IPangoLeaseReservationProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(providerFactory);
        services.AddSingleton(providerFactory);
        services.AddSingleton<IPangoLeaseProvider>(serviceProvider => serviceProvider.GetRequiredService<TProvider>());
        services.AddSingleton<IPangoLeaseReservationProvider>(serviceProvider => serviceProvider.GetRequiredService<TProvider>());
        return services;
    }

    /// <summary>
    /// Registers a reservation-capable provider under a key so a host can select among multiple providers.
    /// </summary>
    public static IServiceCollection AddKeyedPangoLeaseProvider<TProvider>(
        this IServiceCollection services,
        object serviceKey,
        Func<IServiceProvider, TProvider> providerFactory)
        where TProvider : class, IPangoLeaseReservationProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(providerFactory);
        services.AddKeyedSingleton<TProvider>(serviceKey, (serviceProvider, _) => providerFactory(serviceProvider));
        services.AddKeyedSingleton<IPangoLeaseProvider>(
            serviceKey,
            (serviceProvider, key) => serviceProvider.GetRequiredKeyedService<TProvider>(key));
        services.AddKeyedSingleton<IPangoLeaseReservationProvider>(
            serviceKey,
            (serviceProvider, key) => serviceProvider.GetRequiredKeyedService<TProvider>(key));
        return services;
    }
}
