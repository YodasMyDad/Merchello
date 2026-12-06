using Merchello.Core.Protocols.UCP.Models;

namespace Merchello.Core.Protocols.UCP.Services.Interfaces;

/// <summary>
/// Service for fetching, validating, and caching UCP platform/agent profiles.
/// </summary>
public interface IUcpAgentProfileService
{
    /// <summary>
    /// Fetches and caches an agent's profile from their profile URI.
    /// </summary>
    Task<UcpAgentProfile?> GetProfileAsync(string profileUri, CancellationToken ct = default);

    /// <summary>
    /// Fetches and validates an agent profile, returning structured failure status codes
    /// (400 invalid_profile_url, 424 profile_unreachable, 422 profile_malformed).
    /// Supports rate-limited cache busting on key rotation (<paramref name="forceRefresh"/>).
    /// </summary>
    Task<UcpAgentProfileFetchResult> FetchProfileAsync(
        string profileUri,
        bool forceRefresh = false,
        CancellationToken ct = default);

    /// <summary>
    /// Extracts the order webhook URL from a platform profile's <c>dev.ucp.shopping.order</c> capability config.
    /// </summary>
    string? GetOrderWebhookUrl(UcpAgentProfile? profile);
}
