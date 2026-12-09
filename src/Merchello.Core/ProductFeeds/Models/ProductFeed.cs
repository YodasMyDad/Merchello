using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.ProductFeeds.Models;

public class ProductFeed
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;

    public string Channel { get; set; } = Constants.ProductFeedChannels.GoogleShopping;
    public string Format { get; set; } = Constants.ProductFeedFormats.Xml;

    public string CountryCode { get; set; } = "US";
    public string CurrencyCode { get; set; } = "USD";
    public string LanguageCode { get; set; } = "en";
    public bool? IncludeTaxInPrice { get; set; }

    public string? FilterConfigJson { get; set; }
    public string? CustomLabelsJson { get; set; }
    public string? CustomFieldsJson { get; set; }
    public string? ManualPromotionsJson { get; set; }
    public string? AutoDiscountConfigJson { get; set; }
    public string? OptionsJson { get; set; }

    public string? LastSuccessfulProductFeedXml { get; set; }
    public string? LastSuccessfulPromotionsFeedXml { get; set; }
    public DateTime? LastGeneratedUtc { get; set; }
    public string? LastGenerationError { get; set; }

    public DateTime DateCreated { get; set; } = DateTime.UtcNow;
    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;
}
