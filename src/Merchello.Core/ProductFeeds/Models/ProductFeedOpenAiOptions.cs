namespace Merchello.Core.ProductFeeds.Models;

/// <summary>
/// OpenAI Commerce / ChatGPT Shopping specific feed options.
/// </summary>
public class ProductFeedOpenAiOptions
{
    public string? SellerName { get; set; }
    public string? SellerUrl { get; set; }
    public string? SellerPrivacyPolicyUrl { get; set; }
    public string? SellerTosUrl { get; set; }
    public string? StoreCountry { get; set; }
    public List<string> TargetCountries { get; set; } = [];

    public bool IsEligibleSearch { get; set; } = true;
    public bool IsEligibleCheckout { get; set; }
    public bool? IsAdsEligible { get; set; }

    public bool? AcceptsReturns { get; set; }
    public int? ReturnDeadlineInDays { get; set; }
    public string? ReturnPolicyUrl { get; set; }

    /// <summary>
    /// Controls shipping output in OpenAI feeds: "both", "structured", "priceOnly", or "none".
    /// </summary>
    public string ShippingFormat { get; set; } = "both";

    public bool IncludeVariantDict { get; set; } = true;
    public bool IncludeAdsMetadata { get; set; } = true;
    public bool AllowCustomAttributes { get; set; } = true;
}
