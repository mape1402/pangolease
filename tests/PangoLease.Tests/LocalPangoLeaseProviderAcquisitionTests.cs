using PangoLease.Local;

namespace PangoLease.Tests;

public sealed class LocalPangoLeaseProviderAcquisitionTests
{
    [Fact]
    public async Task TryAcquireAsync_returns_a_held_lease_for_an_available_resource()
    {
        var provider = new LocalPangoLeaseProvider();

        await using var lease = await provider.TryAcquireAsync("invoice:4815");

        Assert.NotNull(lease);
        Assert.Equal("invoice:4815", lease.Resource);
        Assert.True(lease.IsHeld);
        Assert.Equal(1, lease.FencingToken);
        Assert.False(lease.LostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task TryAcquireAsync_returns_null_when_the_resource_is_held()
    {
        var provider = new LocalPangoLeaseProvider();
        await using var firstLease = await provider.TryAcquireAsync("invoice:4815");

        var secondLease = await provider.TryAcquireAsync("invoice:4815");

        Assert.Null(secondLease);
    }

    [Fact]
    public async Task TryAcquireAsync_waits_until_the_current_owner_releases()
    {
        var provider = new LocalPangoLeaseProvider();
        var firstLease = await provider.TryAcquireAsync("invoice:4815");
        var options = new PangoLeaseOptions { AcquisitionTimeout = TimeSpan.FromSeconds(1) };

        var waitingLease = provider.TryAcquireAsync("invoice:4815", options).AsTask();

        await firstLease!.ReleaseAsync();
        await using var secondLease = (await waitingLease)!;

        Assert.True(secondLease.IsHeld);
    }

    [Fact]
    public async Task TryAcquireAsync_honors_cancellation_while_waiting()
    {
        var provider = new LocalPangoLeaseProvider();
        await using var firstLease = await provider.TryAcquireAsync("invoice:4815");
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        var options = new PangoLeaseOptions { AcquisitionTimeout = Timeout.InfiniteTimeSpan };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await provider.TryAcquireAsync("invoice:4815", options, cancellationSource.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task TryAcquireAsync_rejects_an_empty_resource(string resource)
    {
        var provider = new LocalPangoLeaseProvider();

        await Assert.ThrowsAsync<ArgumentException>(
            async () => await provider.TryAcquireAsync(resource));
    }

    [Fact]
    public async Task TryAcquireAsync_rejects_an_invalid_acquisition_timeout()
    {
        var provider = new LocalPangoLeaseProvider();
        var options = new PangoLeaseOptions { AcquisitionTimeout = TimeSpan.FromMilliseconds(-2) };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await provider.TryAcquireAsync("invoice:4815", options));
    }

    [Fact]
    public async Task TryAcquireAsync_rejects_a_non_positive_lease_duration()
    {
        var provider = new LocalPangoLeaseProvider();
        var options = new PangoLeaseOptions { LeaseDuration = TimeSpan.Zero };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await provider.TryAcquireAsync("invoice:4815", options));
    }
}
