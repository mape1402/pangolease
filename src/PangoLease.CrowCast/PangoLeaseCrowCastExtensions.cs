using CrowCast;
using CrowCast.Configuration;

namespace PangoLease.CrowCast;

/// <summary>
/// Adds CrowCast integration helpers for PangoLease.
/// </summary>
public static class PangoLeaseCrowCastExtensions
{
    /// <summary>
    /// The stable CrowCast wire type for <see cref="PangoLeaseCrowCastEvent"/>.
    /// </summary>
    public const string LifecycleMessageType = "pangolease.lease.lifecycle.v1";

    /// <summary>
    /// Registers the PangoLease advisory lifecycle message with CrowCast.
    /// </summary>
    public static CrowCastBuilder AddPangoLeaseLifecycleMessages(this CrowCastBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddMessage<PangoLeaseCrowCastEvent>(LifecycleMessageType);
    }

    /// <summary>
    /// Wraps a provider with fail-open, advisory CrowCast lifecycle broadcasts.
    /// </summary>
    public static IPangoLeaseProvider WithCrowCast(
        this IPangoLeaseProvider provider,
        ICrowCast crowCast,
        PangoLeaseCrowCastOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return new CrowCastPangoLeaseProvider(provider, crowCast, options);
    }

    /// <summary>
    /// Wraps a reservation-capable provider with fail-open, advisory CrowCast lifecycle broadcasts.
    /// </summary>
    public static IPangoLeaseReservationProvider WithCrowCast(
        this IPangoLeaseReservationProvider provider,
        ICrowCast crowCast,
        PangoLeaseCrowCastOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return new CrowCastPangoLeaseReservationProvider(provider, crowCast, options);
    }
}
