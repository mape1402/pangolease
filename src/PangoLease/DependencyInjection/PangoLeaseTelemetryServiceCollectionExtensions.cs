using Microsoft.Extensions.DependencyInjection;
using PangoLease.Diagnostics;

namespace PangoLease.DependencyInjection;

/// <summary>
/// Adds optional telemetry decorators to DI-registered PangoLease providers.
/// </summary>
public static class PangoLeaseTelemetryServiceCollectionExtensions
{
    /// <summary>
    /// Decorates the current default PangoLease provider registrations with traces and metrics.
    /// </summary>
    /// <remarks>
    /// Call this after registering the provider and any other PangoLease decorators so telemetry observes the final pipeline.
    /// </remarks>
    public static IServiceCollection AddPangoLeaseTelemetry(
        this IServiceCollection services,
        PangoLeaseTelemetryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        DecorateDefault<IPangoLeaseProvider>(services, provider => new PangoLeaseTelemetryProvider(provider, options));
        DecorateDefault<IPangoLeaseReservationProvider>(services, provider => new PangoLeaseTelemetryReservationProvider(provider, options));
        return services;
    }

    /// <summary>
    /// Decorates the current keyed PangoLease provider registrations with traces and metrics.
    /// </summary>
    /// <remarks>
    /// Call this after registering the keyed provider and any other keyed PangoLease decorators.
    /// </remarks>
    public static IServiceCollection AddKeyedPangoLeaseTelemetry(
        this IServiceCollection services,
        object serviceKey,
        PangoLeaseTelemetryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        DecorateKeyed<IPangoLeaseProvider>(services, serviceKey, provider => new PangoLeaseTelemetryProvider(provider, options));
        DecorateKeyed<IPangoLeaseReservationProvider>(services, serviceKey, provider => new PangoLeaseTelemetryReservationProvider(provider, options));
        return services;
    }

    private static void DecorateDefault<TService>(
        IServiceCollection services,
        Func<TService, TService> decorator)
        where TService : class
    {
        var index = FindDescriptorIndex<TService>(services, serviceKey: null, keyed: false);
        var factory = CreateDefaultFactory<TService>(services[index]);
        services[index] = ServiceDescriptor.Singleton<TService>(serviceProvider => decorator(factory(serviceProvider)));
    }

    private static void DecorateKeyed<TService>(
        IServiceCollection services,
        object serviceKey,
        Func<TService, TService> decorator)
        where TService : class
    {
        var index = FindDescriptorIndex<TService>(services, serviceKey, keyed: true);
        var factory = CreateKeyedFactory<TService>(services[index]);
        services[index] = ServiceDescriptor.KeyedSingleton<TService>(
            serviceKey,
            (serviceProvider, key) => decorator(factory(serviceProvider, key)));
    }

    private static int FindDescriptorIndex<TService>(IServiceCollection services, object? serviceKey, bool keyed)
        where TService : class
    {
        for (var index = services.Count - 1; index >= 0; index--)
        {
            var descriptor = services[index];
            if (descriptor.ServiceType == typeof(TService)
                && descriptor.IsKeyedService == keyed
                && Equals(descriptor.ServiceKey, serviceKey))
            {
                return index;
            }
        }

        throw new InvalidOperationException($"No {(keyed ? "keyed " : string.Empty)}{typeof(TService).Name} registration exists to decorate.");
    }

    private static Func<IServiceProvider, TService> CreateDefaultFactory<TService>(ServiceDescriptor descriptor)
        where TService : class
    {
        if (descriptor.ImplementationInstance is TService instance)
        {
            return _ => instance;
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return serviceProvider => (TService)factory(serviceProvider);
        }

        return serviceProvider => (TService)ActivatorUtilities.GetServiceOrCreateInstance(
            serviceProvider,
            descriptor.ImplementationType!);
    }

    private static Func<IServiceProvider, object?, TService> CreateKeyedFactory<TService>(ServiceDescriptor descriptor)
        where TService : class
    {
        if (descriptor.KeyedImplementationInstance is TService instance)
        {
            return (_, _) => instance;
        }

        if (descriptor.KeyedImplementationFactory is { } factory)
        {
            return (serviceProvider, serviceKey) => (TService)factory(serviceProvider, serviceKey);
        }

        return (serviceProvider, _) => (TService)ActivatorUtilities.GetServiceOrCreateInstance(
            serviceProvider,
            descriptor.KeyedImplementationType!);
    }
}
