namespace Merchello.Core.Shipping.Providers;

/// <summary>
/// Why a carrier could not answer at all, as opposed to refusing one request.
/// </summary>
public enum CarrierOutageKind
{
    /// <summary>The carrier could not be reached, or answered with a server error (HTTP 5xx).</summary>
    Unavailable = 0,

    /// <summary>The carrier did not answer in time.</summary>
    TimedOut = 10,

    /// <summary>The carrier asks for fewer requests (HTTP 429).</summary>
    RateLimited = 20
}
