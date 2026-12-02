using System.Diagnostics;

namespace PangoLease.Diagnostics;

/// <summary>
/// Decorates a lease provider with traces and metrics without changing lease semantics.
/// </summary>
public class PangoLeaseTelemetryProvider : IPangoLeaseProvider
{
    private readonly IPangoLeaseProvider _inner;
    private readonly PangoLeaseTelemetryContext _telemetry;

    /// <summary>
    /// Initializes a telemetry decorator for <paramref name="inner"/>.
    /// </summary>
    public PangoLeaseTelemetryProvider(
        IPangoLeaseProvider inner,
        PangoLeaseTelemetryOptions? options = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _telemetry = new PangoLeaseTelemetryContext(inner.GetType().Name, options);
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLease?> TryAcquireAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var operation = _telemetry.Start("acquire", resource);

        try
        {
            var lease = await _inner.TryAcquireAsync(resource, options, cancellationToken).ConfigureAwait(false);
            if (lease is null)
            {
                operation.Complete("contended");
                return null;
            }

            operation.Complete("acquired");
            return new PangoLeaseTelemetryLease(lease, _telemetry);
        }
        catch (OperationCanceledException)
        {
            operation.Complete("cancelled");
            throw;
        }
        catch (Exception exception)
        {
            operation.Complete("failed", exception);
            throw;
        }
    }
}

/// <summary>
/// Decorates a reservation-capable lease provider with traces and metrics without changing lease semantics.
/// </summary>
public sealed class PangoLeaseTelemetryReservationProvider : PangoLeaseTelemetryProvider, IPangoLeaseReservationProvider
{
    private readonly IPangoLeaseReservationProvider _inner;
    private readonly PangoLeaseTelemetryContext _telemetry;

    /// <summary>
    /// Initializes a telemetry decorator for <paramref name="inner"/>.
    /// </summary>
    public PangoLeaseTelemetryReservationProvider(
        IPangoLeaseReservationProvider inner,
        PangoLeaseTelemetryOptions? options = null)
        : base(inner, options)
    {
        _inner = inner;
        _telemetry = new PangoLeaseTelemetryContext(inner.GetType().Name, options);
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLeaseReservation> ReserveAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var operation = _telemetry.Start("reserve", resource);

        try
        {
            var reservation = await _inner.ReserveAsync(resource, options, cancellationToken).ConfigureAwait(false);
            operation.Complete("reserved");
            return new PangoLeaseTelemetryReservation(reservation, _telemetry);
        }
        catch (OperationCanceledException)
        {
            operation.Complete("cancelled");
            throw;
        }
        catch (Exception exception)
        {
            operation.Complete("failed", exception);
            throw;
        }
    }
}

/// <summary>
/// Adds optional diagnostics decorators to PangoLease providers created outside dependency injection.
/// </summary>
public static class PangoLeaseTelemetryProviderExtensions
{
    /// <summary>
    /// Adds traces and metrics to a lease provider.
    /// </summary>
    public static PangoLeaseTelemetryProvider WithTelemetry(
        this IPangoLeaseProvider provider,
        PangoLeaseTelemetryOptions? options = null) => new(provider, options);

    /// <summary>
    /// Adds traces and metrics to a reservation-capable lease provider.
    /// </summary>
    public static PangoLeaseTelemetryReservationProvider WithTelemetry(
        this IPangoLeaseReservationProvider provider,
        PangoLeaseTelemetryOptions? options = null) => new(provider, options);
}

internal sealed class PangoLeaseTelemetryLease : IPangoLease
{
    private readonly IPangoLease _inner;
    private readonly PangoLeaseTelemetryContext _telemetry;
    private int _isTracked = 1;

    public PangoLeaseTelemetryLease(IPangoLease inner, PangoLeaseTelemetryContext telemetry)
    {
        _inner = inner;
        _telemetry = telemetry;
        _telemetry.RecordActiveLeaseChange(1);
        _inner.LostToken.Register(
            static state => ((PangoLeaseTelemetryLease)state!).EndTracking(lost: true),
            this);
    }

    public string Resource => _inner.Resource;

    public bool IsHeld => _inner.IsHeld;

    public long FencingToken => _inner.FencingToken;

    public CancellationToken LostToken => _inner.LostToken;

    public async ValueTask RenewAsync(CancellationToken cancellationToken = default)
    {
        var operation = _telemetry.Start("renew", Resource);

        try
        {
            await _inner.RenewAsync(cancellationToken).ConfigureAwait(false);
            operation.Complete("renewed");
        }
        catch (OperationCanceledException)
        {
            operation.Complete("cancelled");
            throw;
        }
        catch (Exception exception)
        {
            operation.Complete("failed", exception);
            throw;
        }
        finally
        {
            CompleteTrackingWhenNoLongerHeld();
        }
    }

    public async ValueTask ReleaseAsync(CancellationToken cancellationToken = default)
    {
        var operation = _telemetry.Start("release", Resource);

        try
        {
            await _inner.ReleaseAsync(cancellationToken).ConfigureAwait(false);
            operation.Complete("released");
        }
        catch (OperationCanceledException)
        {
            operation.Complete("cancelled");
            throw;
        }
        catch (Exception exception)
        {
            operation.Complete("failed", exception);
            throw;
        }
        finally
        {
            CompleteTrackingWhenNoLongerHeld();
        }
    }

    public ValueTask DisposeAsync() => ReleaseAsync();

    private void CompleteTrackingWhenNoLongerHeld()
    {
        if (!_inner.IsHeld)
        {
            EndTracking(_inner.LostToken.IsCancellationRequested);
        }
    }

    private void EndTracking(bool lost)
    {
        if (Interlocked.Exchange(ref _isTracked, 0) != 1)
        {
            return;
        }

        _telemetry.RecordActiveLeaseChange(-1);
        if (lost)
        {
            _telemetry.RecordLeaseLost();
        }
    }
}

internal sealed class PangoLeaseTelemetryReservation : IPangoLeaseReservation
{
    private readonly IPangoLeaseReservation _inner;
    private readonly PangoLeaseTelemetryContext _telemetry;

    public PangoLeaseTelemetryReservation(IPangoLeaseReservation inner, PangoLeaseTelemetryContext telemetry)
    {
        _inner = inner;
        _telemetry = telemetry;
    }

    public string Resource => _inner.Resource;

    public bool IsPending => _inner.IsPending;

    public async ValueTask<IPangoLease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        var operation = _telemetry.Start("reservation.acquire", Resource);

        try
        {
            var lease = await _inner.AcquireAsync(cancellationToken).ConfigureAwait(false);
            operation.Complete("acquired");
            return new PangoLeaseTelemetryLease(lease, _telemetry);
        }
        catch (OperationCanceledException)
        {
            operation.Complete("cancelled");
            throw;
        }
        catch (Exception exception)
        {
            operation.Complete("failed", exception);
            throw;
        }
    }

    public async ValueTask CancelAsync(CancellationToken cancellationToken = default)
    {
        var operation = _telemetry.Start("reservation.cancel", Resource);

        try
        {
            await _inner.CancelAsync(cancellationToken).ConfigureAwait(false);
            operation.Complete("cancelled");
        }
        catch (OperationCanceledException)
        {
            operation.Complete("cancelled");
            throw;
        }
        catch (Exception exception)
        {
            operation.Complete("failed", exception);
            throw;
        }
    }

    public ValueTask DisposeAsync() => CancelAsync();
}

internal sealed class PangoLeaseTelemetryContext
{
    private readonly bool _includeResourceInActivityTags;

    public PangoLeaseTelemetryContext(string providerTypeName, PangoLeaseTelemetryOptions? options)
    {
        ProviderName = string.IsNullOrWhiteSpace(options?.ProviderName)
            ? providerTypeName
            : options.ProviderName;
        _includeResourceInActivityTags = options?.IncludeResourceInActivityTags ?? false;
    }

    public string ProviderName { get; }

    public PangoLeaseTelemetryOperation Start(string operation, string resource)
    {
        var activity = PangoLeaseTelemetry.ActivitySource.StartActivity($"pangolease.{operation}", ActivityKind.Internal);
        activity?.SetTag("pangolease.operation", operation);
        activity?.SetTag("pangolease.provider", ProviderName);
        if (_includeResourceInActivityTags)
        {
            activity?.SetTag("pangolease.resource", resource);
        }

        return new PangoLeaseTelemetryOperation(activity, operation, ProviderName);
    }

    public void RecordActiveLeaseChange(long change)
    {
        PangoLeaseTelemetry.ActiveLeases.Add(change, new KeyValuePair<string, object?>("pangolease.provider", ProviderName));
    }

    public void RecordLeaseLost()
    {
        PangoLeaseTelemetry.LostLeases.Add(1, new KeyValuePair<string, object?>("pangolease.provider", ProviderName));
    }
}

internal readonly struct PangoLeaseTelemetryOperation
{
    private readonly Activity? _activity;
    private readonly long _startedAt;
    private readonly string _operation;
    private readonly string _providerName;

    public PangoLeaseTelemetryOperation(Activity? activity, string operation, string providerName)
    {
        _activity = activity;
        _startedAt = Stopwatch.GetTimestamp();
        _operation = operation;
        _providerName = providerName;
    }

    public void Complete(string outcome, Exception? exception = null)
    {
        var tags = new TagList
        {
            { "pangolease.operation", _operation },
            { "pangolease.provider", _providerName },
            { "pangolease.outcome", outcome }
        };
        var elapsedMilliseconds = Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;
        PangoLeaseTelemetry.Operations.Add(1, tags);
        PangoLeaseTelemetry.OperationDuration.Record(elapsedMilliseconds, tags);

        _activity?.SetTag("pangolease.outcome", outcome);
        if (exception is not null)
        {
            _activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
            _activity?.SetTag("error.type", exception.GetType().FullName);
        }

        _activity?.Stop();
    }
}
