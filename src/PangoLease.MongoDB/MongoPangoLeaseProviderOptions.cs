namespace PangoLease.MongoDB;

/// <summary>
/// Selects the durability and topology requirements for MongoDB leases.
/// </summary>
public enum MongoPangoLeaseGuarantee
{
    /// <summary>
    /// Uses acknowledged writes and supports standalone MongoDB deployments.
    /// </summary>
    Standard = 0,

    /// <summary>
    /// Requires a MongoDB replica set and waits for majority write acknowledgement.
    /// </summary>
    MajorityReplicaSet = 1
}

/// <summary>
/// Configures a <see cref="MongoPangoLeaseProvider"/>.
/// </summary>
public sealed class MongoPangoLeaseProviderOptions
{
    /// <summary>
    /// Gets the default provider options for a standalone-compatible deployment.
    /// </summary>
    public static MongoPangoLeaseProviderOptions Default { get; } = new();

    /// <summary>
    /// Gets the MongoDB deployment guarantee required by the provider.
    /// </summary>
    public MongoPangoLeaseGuarantee Guarantee { get; init; } = MongoPangoLeaseGuarantee.Standard;

    internal void Validate()
    {
        if (!Enum.IsDefined(Guarantee))
        {
            throw new ArgumentOutOfRangeException(nameof(Guarantee), "The MongoDB lease guarantee is not supported.");
        }
    }
}

/// <summary>
/// Thrown when a MongoDB deployment does not satisfy the provider's configured guarantee.
/// </summary>
public sealed class MongoPangoLeaseConfigurationException : InvalidOperationException
{
    internal MongoPangoLeaseConfigurationException()
        : base("PangoLease.MongoDB requires a replica set when Guarantee is MajorityReplicaSet.")
    {
    }
}
