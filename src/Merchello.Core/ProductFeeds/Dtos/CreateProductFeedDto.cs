namespace Merchello.Core.ProductFeeds.Dtos;

public class CreateProductFeedDto
{
    public string Name { get; set; } = string.Empty;
    public string? Slug { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string Channel { get; set; } = Constants.ProductFeedChannels.GoogleShopping;
    public string? Format { get; set; }
    public string CountryCode { get; set; } = "US";
    public string CurrencyCode { get; set; } = "USD";
    public string LanguageCode { get; set; } = "en";
    public bool? IncludeTaxInPrice { get; set; }

    public ProductFeedFilterConfigDto FilterConfig { get; set; } = new();
    public List<ProductFeedCustomLabelDto> CustomLabels { get; set; } = [];
    public List<ProductFeedCustomFieldDto> CustomFields { get; set; } = [];
    public List<ProductFeedManualPromotionDto> ManualPromotions { get; set; } = [];
    public ProductFeedAutoDiscountConfigDto AutoDiscountConfig { get; set; } = new();
    public ProductFeedOptionsDto? Options { get; set; }
}
