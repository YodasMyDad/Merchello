namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// Categorized failure reasons for fetching and validating a UCP platform profile.
/// Maps directly to UCP v2026-08-25 REST error codes and HTTP status codes.
/// </summary>
public enum UcpProfileFetchFailureReason
{
    None = 0,

    /// <summary>HTTP 400 invalid_profile_url</summary>
    InvalidProfileUrl = 1,

    /// <summary>HTTP 424 profile_unreachable</summary>
    ProfileUnreachable = 2,

    /// <summary>HTTP 422 profile_malformed</summary>
    ProfileMalformed = 3
}
