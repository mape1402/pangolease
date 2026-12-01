namespace PangoLease.CrowCast;

/// <summary>
/// An advisory lifecycle event broadcast to CrowCast members.
/// This event never grants, revokes, or orders leases.
/// </summary>
public sealed record PangoLeaseCrowCastEvent(
    string Resource,
    PangoLeaseCrowCastLifecycle Lifecycle,
    long? FencingToken,
    DateTimeOffset OccurredAtUtc);

/// <summary>
/// Describes a locally observed PangoLease lifecycle transition.
/// </summary>
public enum PangoLeaseCrowCastLifecycle
{
    /// <summary>A reservation was added to the authoritative provider queue.</summary>
    Reserved,

    /// <summary>A lease was acquired from the authoritative provider.</summary>
    Acquired,

    /// <summary>A lease was successfully renewed by the authoritative provider.</summary>
    Renewed,

    /// <summary>A lease was released by the authoritative provider.</summary>
    Released,

    /// <summary>A lease became untrustworthy according to the authoritative provider.</summary>
    Lost,

    /// <summary>A reservation was canceled in the authoritative provider queue.</summary>
    ReservationCanceled
}
