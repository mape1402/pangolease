using System.Collections.Generic;

namespace PangoLease.Local;

/// <summary>
/// Coordinates leases inside a single process.
/// </summary>
public sealed class LocalPangoLeaseProvider : IPangoLeaseProvider
{
    private readonly object _resourcesSync = new();
    private readonly Dictionary<string, LocalLeaseResource> _resources = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private long _nextFencingToken;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalPangoLeaseProvider"/> class.
    /// </summary>
    /// <param name="timeProvider">The clock used to expire leases.</param>
    public LocalPangoLeaseProvider(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<IPangoLease?> TryAcquireAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);

        var effectiveOptions = options ?? PangoLeaseOptions.Default;
        effectiveOptions.Validate();

        var state = AddReference(resource);

        try
        {
            var acquired = await state.Gate
                .WaitAsync(effectiveOptions.AcquisitionTimeout, cancellationToken)
                .ConfigureAwait(false);

            if (!acquired)
            {
                ReleaseReference(resource, state);
                return null;
            }
        }
        catch
        {
            ReleaseReference(resource, state);
            throw;
        }

        var fencingToken = NextFencingToken();
        return new LocalPangoLease(
            this,
            state,
            resource,
            fencingToken,
            effectiveOptions.LeaseDuration,
            _timeProvider);
    }

    internal void CompleteLease(string resource, LocalLeaseResource state)
    {
        state.Gate.Release();
        ReleaseReference(resource, state);
    }

    private LocalLeaseResource AddReference(string resource)
    {
        lock (_resourcesSync)
        {
            if (!_resources.TryGetValue(resource, out var state))
            {
                state = new LocalLeaseResource();
                _resources.Add(resource, state);
            }

            state.ReferenceCount++;
            return state;
        }
    }

    private long NextFencingToken()
    {
        return Interlocked.Increment(ref _nextFencingToken);
    }

    private void ReleaseReference(string resource, LocalLeaseResource state)
    {
        lock (_resourcesSync)
        {
            state.ReferenceCount--;

            if (state.ReferenceCount == 0 &&
                _resources.TryGetValue(resource, out var currentState) &&
                ReferenceEquals(currentState, state))
            {
                _resources.Remove(resource);
            }
        }
    }
}

internal sealed class LocalLeaseResource
{
    public SemaphoreSlim Gate { get; } = new(initialCount: 1, maxCount: 1);

    public int ReferenceCount;
}
