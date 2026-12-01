using CrowCast;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using PangoLease.CrowCast;
using PangoLease.DependencyInjection;
using PangoLease.Local;

namespace PangoLease.Tests;

public sealed class PangoLeaseDependencyInjectionTests
{
    [Fact]
    public void Local_and_generic_registrations_share_the_same_singleton_for_each_contract()
    {
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddPangoLeaseLocal();
        services.AddKeyedPangoLeaseProvider("secondary", _ => new LocalPangoLeaseProvider(clock));

        using var serviceProvider = services.BuildServiceProvider();
        var local = serviceProvider.GetRequiredService<LocalPangoLeaseProvider>();

        Assert.Same(local, serviceProvider.GetRequiredService<IPangoLeaseProvider>());
        Assert.Same(local, serviceProvider.GetRequiredService<IPangoLeaseReservationProvider>());
        Assert.Same(
            serviceProvider.GetRequiredKeyedService<LocalPangoLeaseProvider>("secondary"),
            serviceProvider.GetRequiredKeyedService<IPangoLeaseProvider>("secondary"));
        Assert.Same(
            serviceProvider.GetRequiredKeyedService<LocalPangoLeaseProvider>("secondary"),
            serviceProvider.GetRequiredKeyedService<IPangoLeaseReservationProvider>("secondary"));
    }

    [Fact]
    public void Local_registration_accepts_an_explicit_time_provider_and_registration_arguments_are_validated()
    {
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddPangoLeaseLocal(clock);

        using var serviceProvider = services.BuildServiceProvider();
        Assert.IsType<LocalPangoLeaseProvider>(serviceProvider.GetRequiredService<IPangoLeaseProvider>());
        Assert.Throws<ArgumentNullException>(() => PangoLeaseServiceCollectionExtensions.AddPangoLeaseLocal(null!));
        Assert.Throws<ArgumentNullException>(() => PangoLeaseServiceCollectionExtensions.AddPangoLeaseProvider<LocalPangoLeaseProvider>(services, null!));
        Assert.Throws<ArgumentNullException>(() => PangoLeaseServiceCollectionExtensions.AddKeyedPangoLeaseProvider<LocalPangoLeaseProvider>(services, null!, _ => new LocalPangoLeaseProvider()));
        Assert.Throws<ArgumentNullException>(() => PangoLeaseServiceCollectionExtensions.AddKeyedPangoLeaseProvider<LocalPangoLeaseProvider>(services, "key", null!));
    }

    [Fact]
    public void CrowCast_registration_decorates_default_and_keyed_providers_without_replacing_authority()
    {
        var crowCast = new Mock<ICrowCast>();
        crowCast.Setup(x => x.PublishToAllAsync(
                It.IsAny<PangoLeaseCrowCastEvent>(),
                It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        var services = new ServiceCollection();
        services.AddSingleton(crowCast.Object);
        services.AddPangoLeaseLocal();
        services.AddPangoLeaseCrowCast<LocalPangoLeaseProvider>();
        services.AddKeyedPangoLeaseProvider("secondary", _ => new LocalPangoLeaseProvider());
        services.AddKeyedPangoLeaseCrowCast<LocalPangoLeaseProvider>("secondary");

        using var serviceProvider = services.BuildServiceProvider();

        Assert.Equal("CrowCastPangoLeaseProvider", serviceProvider.GetRequiredService<IPangoLeaseProvider>().GetType().Name);
        Assert.Equal("CrowCastPangoLeaseReservationProvider", serviceProvider.GetRequiredService<IPangoLeaseReservationProvider>().GetType().Name);
        Assert.Equal("CrowCastPangoLeaseProvider", serviceProvider.GetRequiredKeyedService<IPangoLeaseProvider>("secondary").GetType().Name);
        Assert.Equal("CrowCastPangoLeaseReservationProvider", serviceProvider.GetRequiredKeyedService<IPangoLeaseReservationProvider>("secondary").GetType().Name);
        Assert.Throws<ArgumentNullException>(() => CrowCastPangoLeaseServiceCollectionExtensions.AddPangoLeaseCrowCast<LocalPangoLeaseProvider>(null!));
        Assert.Throws<ArgumentNullException>(() => CrowCastPangoLeaseServiceCollectionExtensions.AddKeyedPangoLeaseCrowCast<LocalPangoLeaseProvider>(new ServiceCollection(), null!));
    }
}
