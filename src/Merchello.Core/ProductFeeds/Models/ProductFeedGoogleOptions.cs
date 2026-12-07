namespace Merchello.Core.ProductFeeds.Models;

/// <summary>
/// Google Shopping (Google Merchant Center) specific feed options.
/// </summary>
public class ProductFeedGoogleOptions
{
    public bool IncludeProductType { get; set; } = true;
    public string IdentifierExistsMode { get; set; } = "auto";
    public List<string> PromotionDestinations { get; set; } = ["Shopping_ads", "Free_listings"];
    public string? ReturnPolicyLabel { get; set; }
}
