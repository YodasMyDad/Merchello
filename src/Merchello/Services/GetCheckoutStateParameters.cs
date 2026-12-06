namespace Merchello.Services;

/// <summary>
/// Parameters for assembling the canonical checkout state snapshot.
/// </summary>
public class GetCheckoutStateParameters
{
    /// <summary>
    /// Optional shipping country code override for non-mutating shipping group preview.
    /// </summary>
    public string? CountryCode { get; set; }

    /// <summary>
    /// Optional shipping state/region code override paired with CountryCode.
    /// </summary>
    public string? RegionCode { get; set; }

    /// <summary>
    /// Optional postal code override for postcode rule evaluation.
    /// </summary>
    public string? PostalCode { get; set; }

    /// <summary>
    /// Whether to include payment methods, saved payment methods, and express wallet config.
    /// </summary>
    public bool IncludePaymentOptions { get; set; } = true;

    /// <summary>
    /// Whether to include checkout upsell suggestions.
    /// </summary>
    public bool IncludeUpsells { get; set; } = true;
}
