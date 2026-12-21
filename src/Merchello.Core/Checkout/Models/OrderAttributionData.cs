namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Captured marketing attribution data (UTM parameters, click ID, external referrer, and landing page)
/// carried from storefront arrival through basket creation and onto the finalized invoice.
/// </summary>
public class OrderAttributionData
{
    public string? UtmSource { get; set; }

    public string? UtmMedium { get; set; }

    public string? UtmCampaign { get; set; }

    public string? UtmTerm { get; set; }

    public string? UtmContent { get; set; }

    public string? ClickId { get; set; }

    public string? ReferringSite { get; set; }

    public string? LandingPage { get; set; }

    /// <summary>
    /// True when at least one UTM parameter or ad-platform click ID is populated.
    /// </summary>
    public bool HasCampaignData =>
        !string.IsNullOrWhiteSpace(UtmSource) ||
        !string.IsNullOrWhiteSpace(UtmMedium) ||
        !string.IsNullOrWhiteSpace(UtmCampaign) ||
        !string.IsNullOrWhiteSpace(UtmTerm) ||
        !string.IsNullOrWhiteSpace(UtmContent) ||
        !string.IsNullOrWhiteSpace(ClickId);

    /// <summary>
    /// True when any attribution field (campaign, external referrer, or landing page) is populated.
    /// </summary>
    public bool HasAnyAttribution =>
        HasCampaignData ||
        !string.IsNullOrWhiteSpace(ReferringSite) ||
        !string.IsNullOrWhiteSpace(LandingPage);
}
