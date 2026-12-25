namespace Merchello.Core.Shipping.Providers;

/// <summary>
/// Result returned by a provider, including its service levels.
/// </summary>
public record ShippingRateQuote
{
    public required string ProviderKey { get; init; }
    public required string ProviderName { get; init; }
    public IReadOnlyCollection<ShippingServiceLevel> ServiceLevels { get; init; } = [];
    public IDictionary<string, string>? ExtendedProperties { get; init; }
    /// <summary>
    /// Why there are no rates. From a live-rate provider (<see cref="ProviderConfigCapabilities.UsesLiveRates"/>) these can
    /// be the carrier's own words: Merchello writes them to the log and shows shoppers a text of its own. From any other
    /// provider shoppers can see them as they are, so write them for shoppers.
    /// </summary>
    public IReadOnlyCollection<string> Errors { get; init; } = [];

    /// <summary>
    /// Set it on a failed answer when the carrier itself has a problem. Merchello then stops asking a carrier that keeps
    /// failing for a while. Leave it empty when the carrier refused this request, for example because of a wrong postcode.
    /// </summary>
    public CarrierOutageKind? Outage { get; init; }

    /// <summary>
    /// Provider metadata for downstream processing (e.g., checking UsesLiveRates capability).
    /// </summary>
    public ShippingProviderMetadata? Metadata { get; init; }

    /// <summary>
    /// True if these rates are from cache due to carrier API failure.
    /// </summary>
    public bool IsFallbackRate { get; init; }

    /// <summary>
    /// Reason for using fallback rate (e.g., "carrier_api_unavailable", "rate_limit_exceeded").
    /// </summary>
    public string? FallbackReason { get; init; }
}
