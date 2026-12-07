namespace Merchello.Core.ProductFeeds.Models;

/// <summary>
/// Rich, channel-aware configuration options stored in <see cref="ProductFeed.OptionsJson"/>.
/// Defaults preserve backwards compatibility with existing Google Shopping feeds while enabling
/// comprehensive configuration for both Google Shopping and OpenAI Commerce feeds.
/// </summary>
public class ProductFeedOptions
{
    // Identity & content
    public string ProductIdSource { get; set; } = "productId";
    public string MpnSource { get; set; } = "supplierSku";
    public string TitleFormat { get; set; } = "rootAndVariant";
    public string? TitlePrefix { get; set; }
    public string? TitleSuffix { get; set; }
    public bool StripHtmlFromDescription { get; set; } = true;
    public bool TruncateLongFields { get; set; } = true;
    public string? DefaultBrand { get; set; }
    public bool FallbackBrandToStoreName { get; set; } = true;
    public string DefaultCondition { get; set; } = "new";
    public string? DefaultProductCategory { get; set; }
    public bool IncludeAdditionalImages { get; set; } = true;
    public int MaxAdditionalImages { get; set; } = 10;

    // Tracking parameters appended to product links
    public string? UtmSource { get; set; }
    public string? UtmMedium { get; set; }
    public string? UtmCampaign { get; set; }

    // Pricing, stock & inventory
    public bool IncludeSalePrice { get; set; } = true;
    public bool IncludeInventoryQuantity { get; set; } = true;
    public bool ScopeStockToTargetCountry { get; set; } = true;

    // Shipping, weight & dimensions
    public bool IncludeShippingRates { get; set; }
    public bool? IncludeTaxInShipping { get; set; }
    public bool IncludeShippingLabel { get; set; } = true;
    public bool IncludeShippingWeight { get; set; } = true;
    public string WeightUnit { get; set; } = "kg";
    public bool IncludeDimensions { get; set; } = true;
    public string DimensionUnit { get; set; } = "cm";
    public int? DefaultMinHandlingDays { get; set; }
    public int? DefaultMaxHandlingDays { get; set; }
    public string? HandlingCutoffTime { get; set; }

    // Channel-specific option blocks
    public ProductFeedGoogleOptions Google { get; set; } = new();
    public ProductFeedOpenAiOptions OpenAi { get; set; } = new();
}
