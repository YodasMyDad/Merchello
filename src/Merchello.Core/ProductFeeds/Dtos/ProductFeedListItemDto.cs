namespace Merchello.Core.ProductFeeds.Dtos;

public class ProductFeedListItemDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public string Channel { get; set; } = Constants.ProductFeedChannels.GoogleShopping;
    public string ChannelLabel { get; set; } = string.Empty;
    public string Format { get; set; } = Constants.ProductFeedFormats.Xml;
    public string FormatLabel { get; set; } = string.Empty;
    public bool SupportsPromotions { get; set; }
    public string EndpointPath { get; set; } = string.Empty;
    public string CountryCode { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = string.Empty;
    public string LanguageCode { get; set; } = string.Empty;
    public bool IncludeTaxInPrice { get; set; }
    public DateTime? LastGeneratedUtc { get; set; }
    public bool HasProductSnapshot { get; set; }
    public bool HasPromotionsSnapshot { get; set; }
    public string? LastGenerationError { get; set; }
}
