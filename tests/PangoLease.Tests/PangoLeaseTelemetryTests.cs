using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using PangoLease.DependencyInjection;
using PangoLease.Diagnostics;
using PangoLease.Local;

namespace PangoLease.Tests;

public sealed class PangoLeaseTelemetryTests
{
    [Fact]
    public async Task Provider_emits_an_acquisition_trace_and_metrics_without_resource_metric_tags()
    {
        using var activityCapture = new ActivityCapture();
        using var metricCapture = new MetricCapture();
        var provider = new LocalPangoLeaseProvider().WithTelemetry(
            new PangoLeaseTelemetryOptions
            {
                ProviderName = "local-test",
                IncludeResourceInActivityTags = true
            });

        await using var lease = await provider.TryAcquireAsync("customer:42");

        Assert.NotNull(lease);
        Assert.True(lease.IsHeld);
        Assert.Equal(1, lease.FencingToken);
        Assert.True(lease.LostToken.CanBeCanceled);
        var activity = Assert.Single(activityCapture.Activities);
        Assert.Equal("pangolease.acquire", activity.OperationName);
        Assert.Equal("local-test", activity.Tags["pangolease.provider"]);
        Assert.Equal("customer:42", activity.Tags["pangolease.resource"]);
        Assert.Equal("acquired", activity.Tags["pangolease.outcome"]);
        Assert.Contains(metricCapture.Measurements, measurement => measurement.Name == "pangolease.operations"
            && Equals(measurement.Tags["pangolease.operation"], "acquire")
            && Equals(measurement.Tags["pangolease.provider"], "local-test")
            && Equals(measurement.Tags["pangolease.outcome"], "acquired")
            && !measurement.Tags.ContainsKey("pangolease.resource"));
        Assert.Contains(metricCapture.Measurements, measurement => measurement.Name == "pangolease.leases.active" && measurement.Value == 1);
    }

    [Fact]
    public async Task Provider_records_contended_cancelled_and_failed_acquisitions()
    {
        using var activityCapture = new ActivityCapture();
        var provider = new TestProvider
        {
            TryAcquireHandler = (_, _, _) => ValueTask.FromResult<IPangoLease?>(null)
        }.WithTelemetry();

        Assert.Null(await provider.TryAcquireAsync("contended"));

        provider = new TestProvider
        {
            TryAcquireHandler = (_, _, _) => ValueTask.FromException<IPangoLease?>(new OperationCanceledException())
        }.WithTelemetry();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await provider.TryAcquireAsync("cancelled"));

        provider = new TestProvider
        {
            TryAcquireHandler = (_, _, _) => ValueTask.FromException<IPangoLease?>(new InvalidOperationException("backend failed"))
        }.WithTelemetry();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await provider.TryAcquireAsync("failed"));

        Assert.Equal(["contended", "cancelled", "failed"], activityCapture.Activities.Select(activity => activity.Tags["pangolease.outcome"]));
        Assert.All(activityCapture.Activities, activity => Assert.Equal(nameof(TestProvider), activity.Tags["pangolease.provider"]));
        Assert.Equal("System.InvalidOperationException", activityCapture.Activities[^1].Tags["error.type"]);
    }

    [Fact]
    public async Task Lease_records_renew_release_and_loss_lifecycle()
    {
        using var metricCapture = new MetricCapture();
        var innerLease = new TestLease("billing:close-month");
        var provider = new TestProvider
        {
            TryAcquireHandler = (_, _, _) => ValueTask.FromResult<IPangoLease?>(innerLease)
        }.WithTelemetry();

        var lease = await provider.TryAcquireAsync("billing:close-month");
        await lease!.RenewAsync();
        innerLease.Lose();
        await lease.ReleaseAsync();

        Assert.Contains(metricCapture.Measurements, measurement => measurement.Name == "pangolease.operations"
            && Equals(measurement.Tags["pangolease.operation"], "renew")
            && Equals(measurement.Tags["pangolease.outcome"], "renewed"));
        Assert.Contains(metricCapture.Measurements, measurement => measurement.Name == "pangolease.operations"
            && Equals(measurement.Tags["pangolease.operation"], "release")
            && Equals(measurement.Tags["pangolease.outcome"], "released"));
        Assert.Contains(metricCapture.Measurements, measurement => measurement.Name == "pangolease.leases.lost" && measurement.Value == 1);
        Assert.Contains(metricCapture.Measurements, measurement => measurement.Name == "pangolease.leases.active" && measurement.Value == -1);
    }

    [Fact]
    public async Task Lease_records_cancelled_and_failed_renewals_and_releases()
    {
        var renewalCancellation = new TestLease("renew-cancel")
        {
            RenewHandler = _ => ValueTask.FromException(new OperationCanceledException())
        };
        var renewalFailure = new TestLease("renew-fail")
        {
            RenewHandler = _ => ValueTask.FromException(new InvalidOperationException())
        };
        var releaseCancellation = new TestLease("release-cancel")
        {
            ReleaseHandler = _ => ValueTask.FromException(new OperationCanceledException())
        };
        var releaseFailure = new TestLease("release-fail")
        {
            ReleaseHandler = _ => ValueTask.FromException(new InvalidOperationException())
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await (await AcquireAsync(renewalCancellation)).RenewAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await (await AcquireAsync(renewalFailure)).RenewAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await (await AcquireAsync(releaseCancellation)).ReleaseAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await (await AcquireAsync(releaseFailure)).ReleaseAsync());

        static async ValueTask<IPangoLease> AcquireAsync(TestLease lease)
        {
            var provider = new TestProvider
            {
                TryAcquireHandler = (_, _, _) => ValueTask.FromResult<IPangoLease?>(lease)
            }.WithTelemetry();

            return (await provider.TryAcquireAsync("test"))!;
        }
    }

    [Fact]
    public async Task Reservation_provider_records_all_reservation_outcomes()
    {
        using var activityCapture = new ActivityCapture();
        var reservation = new TestReservation("orders:7", new TestLease("orders:7"));
        var provider = new TestProvider
        {
            ReserveHandler = (_, _, _) => ValueTask.FromResult<IPangoLeaseReservation>(reservation)
        }.WithTelemetry();

        var observedReservation = await provider.ReserveAsync("orders:7");
        Assert.True(observedReservation.IsPending);
        await using var lease = await observedReservation.AcquireAsync();
        await observedReservation.CancelAsync();
        await observedReservation.DisposeAsync();

        Assert.Equal(
            ["pangolease.reserve", "pangolease.reservation.acquire", "pangolease.reservation.cancel", "pangolease.reservation.cancel"],
            activityCapture.Activities.Select(activity => activity.OperationName));
        Assert.Equal(["reserved", "acquired", "cancelled", "cancelled"], activityCapture.Activities.Select(activity => activity.Tags["pangolease.outcome"]));
    }

    [Fact]
    public async Task Reservation_provider_records_cancelled_and_failed_operations()
    {
        var reserveCancellation = new TestProvider
        {
            ReserveHandler = (_, _, _) => ValueTask.FromException<IPangoLeaseReservation>(new OperationCanceledException())
        }.WithTelemetry();
        var reserveFailure = new TestProvider
        {
            ReserveHandler = (_, _, _) => ValueTask.FromException<IPangoLeaseReservation>(new InvalidOperationException())
        }.WithTelemetry();
        var acquireCancellation = new TestReservation("acquire-cancel", new TestLease("acquire-cancel"))
        {
            AcquireHandler = _ => ValueTask.FromException<IPangoLease>(new OperationCanceledException())
        };
        var acquireFailure = new TestReservation("acquire-fail", new TestLease("acquire-fail"))
        {
            AcquireHandler = _ => ValueTask.FromException<IPangoLease>(new InvalidOperationException())
        };
        var cancelCancellation = new TestReservation("cancel-cancel", new TestLease("cancel-cancel"))
        {
            CancelHandler = _ => ValueTask.FromException(new OperationCanceledException())
        };
        var cancelFailure = new TestReservation("cancel-fail", new TestLease("cancel-fail"))
        {
            CancelHandler = _ => ValueTask.FromException(new InvalidOperationException())
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reserveCancellation.ReserveAsync("reserve-cancel"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reserveFailure.ReserveAsync("reserve-fail"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await (await WrapAsync(acquireCancellation)).AcquireAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await (await WrapAsync(acquireFailure)).AcquireAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await (await WrapAsync(cancelCancellation)).CancelAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await (await WrapAsync(cancelFailure)).CancelAsync());

        static async ValueTask<IPangoLeaseReservation> WrapAsync(TestReservation reservation)
        {
            var provider = new TestProvider
            {
                ReserveHandler = (_, _, _) => ValueTask.FromResult<IPangoLeaseReservation>(reservation)
            }.WithTelemetry();

            return await provider.ReserveAsync(reservation.Resource);
        }
    }

    [Fact]
    public void Dependency_injection_decorates_default_and_keyed_provider_pipelines()
    {
        var services = new ServiceCollection();
        services.AddPangoLeaseLocal();
        services.AddPangoLeaseTelemetry();
        services.AddKeyedPangoLeaseProvider("billing", _ => new LocalPangoLeaseProvider());
        services.AddKeyedPangoLeaseTelemetry("billing");

        using var serviceProvider = services.BuildServiceProvider();

        Assert.IsType<PangoLeaseTelemetryProvider>(serviceProvider.GetRequiredService<IPangoLeaseProvider>());
        Assert.IsType<PangoLeaseTelemetryReservationProvider>(serviceProvider.GetRequiredService<IPangoLeaseReservationProvider>());
        Assert.IsType<PangoLeaseTelemetryProvider>(serviceProvider.GetRequiredKeyedService<IPangoLeaseProvider>("billing"));
        Assert.IsType<PangoLeaseTelemetryReservationProvider>(serviceProvider.GetRequiredKeyedService<IPangoLeaseReservationProvider>("billing"));
        Assert.Throws<ArgumentNullException>(() => PangoLeaseTelemetryServiceCollectionExtensions.AddPangoLeaseTelemetry(null!));
        Assert.Throws<ArgumentNullException>(() => PangoLeaseTelemetryServiceCollectionExtensions.AddKeyedPangoLeaseTelemetry(new ServiceCollection(), null!));
        Assert.Throws<ArgumentNullException>(() => new PangoLeaseTelemetryProvider(null!));
        Assert.Throws<ArgumentNullException>(() => new PangoLeaseTelemetryReservationProvider(null!));

        IPangoLeaseProvider directProvider = new LocalPangoLeaseProvider();
        Assert.IsType<PangoLeaseTelemetryProvider>(directProvider.WithTelemetry());
    }

    [Fact]
    public void Dependency_injection_supports_instance_type_and_factory_registrations()
    {
        AssertDecoratesDefault(services =>
        {
            var provider = new TestProvider();
            services.AddSingleton<IPangoLeaseProvider>(provider);
            services.AddSingleton<IPangoLeaseReservationProvider>(provider);
        });
        AssertDecoratesDefault(services =>
        {
            services.AddSingleton<IPangoLeaseProvider, TestProvider>();
            services.AddSingleton<IPangoLeaseReservationProvider, TestProvider>();
        });
        AssertDecoratesKeyed(services =>
        {
            var provider = new TestProvider();
            services.AddKeyedSingleton<IPangoLeaseProvider>("key", provider);
            services.AddKeyedSingleton<IPangoLeaseReservationProvider>("key", provider);
        });
        AssertDecoratesKeyed(services =>
        {
            services.AddKeyedSingleton<IPangoLeaseProvider, TestProvider>("key");
            services.AddKeyedSingleton<IPangoLeaseReservationProvider, TestProvider>("key");
        });
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPangoLeaseTelemetry());
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddKeyedPangoLeaseTelemetry("missing"));
    }

    private static void AssertDecoratesDefault(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        register(services);
        services.AddPangoLeaseTelemetry();
        using var serviceProvider = services.BuildServiceProvider();
        Assert.IsType<PangoLeaseTelemetryProvider>(serviceProvider.GetRequiredService<IPangoLeaseProvider>());
        Assert.IsType<PangoLeaseTelemetryReservationProvider>(serviceProvider.GetRequiredService<IPangoLeaseReservationProvider>());
    }

    private static void AssertDecoratesKeyed(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        register(services);
        services.AddKeyedPangoLeaseTelemetry("key");
        using var serviceProvider = services.BuildServiceProvider();
        Assert.IsType<PangoLeaseTelemetryProvider>(serviceProvider.GetRequiredKeyedService<IPangoLeaseProvider>("key"));
        Assert.IsType<PangoLeaseTelemetryReservationProvider>(serviceProvider.GetRequiredKeyedService<IPangoLeaseReservationProvider>("key"));
    }

    private sealed class TestProvider : IPangoLeaseReservationProvider
    {
        public Func<string, PangoLeaseOptions?, CancellationToken, ValueTask<IPangoLease?>> TryAcquireHandler { get; init; } =
            (_, _, _) => ValueTask.FromResult<IPangoLease?>(new TestLease("default"));

        public Func<string, PangoLeaseOptions?, CancellationToken, ValueTask<IPangoLeaseReservation>> ReserveHandler { get; init; } =
            (resource, _, _) => ValueTask.FromResult<IPangoLeaseReservation>(new TestReservation(resource, new TestLease(resource)));

        public ValueTask<IPangoLease?> TryAcquireAsync(string resource, PangoLeaseOptions? options = null, CancellationToken cancellationToken = default) =>
            TryAcquireHandler(resource, options, cancellationToken);

        public ValueTask<IPangoLeaseReservation> ReserveAsync(string resource, PangoLeaseOptions? options = null, CancellationToken cancellationToken = default) =>
            ReserveHandler(resource, options, cancellationToken);
    }

    private sealed class TestLease : IPangoLease
    {
        private readonly CancellationTokenSource _lostSource = new();

        public TestLease(string resource) => Resource = resource;

        public string Resource { get; }

        public bool IsHeld { get; private set; } = true;

        public long FencingToken => 1;

        public CancellationToken LostToken => _lostSource.Token;

        public Func<CancellationToken, ValueTask>? RenewHandler { get; init; }

        public Func<CancellationToken, ValueTask>? ReleaseHandler { get; init; }

        public ValueTask RenewAsync(CancellationToken cancellationToken = default) => RenewHandler?.Invoke(cancellationToken) ?? ValueTask.CompletedTask;

        public async ValueTask ReleaseAsync(CancellationToken cancellationToken = default)
        {
            if (ReleaseHandler is not null)
            {
                await ReleaseHandler(cancellationToken);
                return;
            }

            IsHeld = false;
        }

        public ValueTask DisposeAsync() => ReleaseAsync();

        public void Lose()
        {
            IsHeld = false;
            _lostSource.Cancel();
        }
    }

    private sealed class TestReservation : IPangoLeaseReservation
    {
        private readonly IPangoLease _lease;

        public TestReservation(string resource, IPangoLease lease)
        {
            Resource = resource;
            _lease = lease;
        }

        public string Resource { get; }

        public bool IsPending { get; private set; } = true;

        public Func<CancellationToken, ValueTask<IPangoLease>>? AcquireHandler { get; init; }

        public Func<CancellationToken, ValueTask>? CancelHandler { get; init; }

        public async ValueTask<IPangoLease> AcquireAsync(CancellationToken cancellationToken = default)
        {
            if (AcquireHandler is not null)
            {
                return await AcquireHandler(cancellationToken);
            }

            IsPending = false;
            return _lease;
        }

        public async ValueTask CancelAsync(CancellationToken cancellationToken = default)
        {
            if (CancelHandler is not null)
            {
                await CancelHandler(cancellationToken);
                return;
            }

            IsPending = false;
        }

        public ValueTask DisposeAsync() => CancelAsync();
    }

    private sealed class ActivityCapture : IDisposable
    {
        private readonly ActivityListener _listener;

        public ActivityCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == PangoLeaseTelemetry.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity => Activities.Add(new CapturedActivity(activity))
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public List<CapturedActivity> Activities { get; } = [];

        public void Dispose() => _listener.Dispose();
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();

        public MetricCapture()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == PangoLeaseTelemetry.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
                Measurements.Add(new CapturedMeasurement(instrument.Name, measurement, ToDictionary(tags))));
            _listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
                Measurements.Add(new CapturedMeasurement(instrument.Name, measurement, ToDictionary(tags))));
            _listener.Start();
        }

        public List<CapturedMeasurement> Measurements { get; } = [];

        public void Dispose() => _listener.Dispose();

        private static Dictionary<string, object?> ToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var result = new Dictionary<string, object?>();
            foreach (var tag in tags)
            {
                result[tag.Key] = tag.Value;
            }

            return result;
        }
    }

    private sealed record CapturedActivity(Activity Activity)
    {
        public string OperationName { get; } = Activity.OperationName;

        public Dictionary<string, string?> Tags { get; } = Activity.Tags.ToDictionary(tag => tag.Key, tag => tag.Value);
    }

    private sealed record CapturedMeasurement(string Name, long Value, Dictionary<string, object?> Tags)
    {
        public CapturedMeasurement(string name, double value, Dictionary<string, object?> tags)
            : this(name, (long)value, tags)
        {
        }
    }
}
