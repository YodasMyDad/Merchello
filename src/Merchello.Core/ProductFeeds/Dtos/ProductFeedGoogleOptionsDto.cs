namespace Merchello.Core.ProductFeeds.Dtos;

public class ProductFeedGoogleOptionsDto
{
    public bool IncludeProductType { get; set; } = true;
    public string IdentifierExistsMode { get; set; } = "auto";
    public List<string> PromotionDestinations { get; set; } = ["Shopping_ads", "Free_listings"];
    public string? ReturnPolicyLabel { get; set; }
}
