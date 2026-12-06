namespace Merchello.Core.Protocols.Authentication;

/// <summary>
/// Represents an authenticated external agent making protocol requests.
/// </summary>
public class AgentIdentity
{
    /// <summary>
    /// Unique agent identifier (e.g., canonical UCP platform profile URI).
    /// </summary>
    public required string AgentId { get; init; }

    /// <summary>
    /// Agent profile URI (from UCP-Agent header).
    /// </summary>
    public string? ProfileUri { get; init; }

    /// <summary>
    /// Protocol this agent is using (e.g., "ucp").
    /// </summary>
    public required string Protocol { get; init; }

    /// <summary>
    /// Protocol version declared by the platform profile (YYYY-MM-DD).
    /// </summary>
    public string? ProtocolVersion { get; init; }

    /// <summary>
    /// Capabilities the agent supports (reverse-domain capability names).
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>
    /// Capability versions declared by the platform profile, keyed by reverse-domain name.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? CapabilityVersions { get; init; }

    /// <summary>
    /// Whether the platform declared supports_multi_group=true in its fulfillment config.
    /// </summary>
    public bool SupportsMultiGroupFulfillment { get; init; }

    /// <summary>
    /// When this identity expires, if applicable.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// Additional claims from authentication.
    /// </summary>
    public IReadOnlyDictionary<string, object>? Claims { get; init; }
}
