namespace Merchello.Core.ProductFeeds.Models;

/// <summary>
/// Resolved, channel-neutral representation of a single product variant row produced by
/// the shared product feed pipeline for consumption by Google Shopping, OpenAI, or future generators.
/// </summary>
public class ProductFeedResolvedItem
{
    public Guid ProductId { get; set; }
    public Guid ProductRootId { get; set; }
    public string ItemId { get; set; } = string.Empty;
    public bool IsMultiVariant { get; set; }
    public string? GroupId { get; set; }

    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Link { get; set; } = string.Empty;
    public string? ImageLink { get; set; }
    public List<string> AdditionalImageLinks { get; set; } = [];

    public string Availability { get; set; } = "out_of_stock";
    public string? AvailabilityDate { get; set; }
    public int? SellableStock { get; set; }
    public string Condition { get; set; } = "new";
    public string? Brand { get; set; }
    public string? Gtin { get; set; }
    public string? Mpn { get; set; }
    public string? ProductCategory { get; set; }
    public string? ProductTypePath { get; set; }

    public string RegularPriceFormatted { get; set; } = string.Empty;
    public decimal RegularPriceConverted { get; set; }
    public bool HasValidSale { get; set; }
    public string? SalePriceFormatted { get; set; }
    public decimal? SalePriceConverted { get; set; }
    public string? SalePriceEffectiveDate { get; set; }

    public string? CostOfGoodsFormatted { get; set; }
    public string? AutoPricingMinPriceFormatted { get; set; }

    public string? Color { get; set; }
    public string? Material { get; set; }
    public string? Size { get; set; }
    public Dictionary<string, string> VariantDict { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public decimal? WeightConverted { get; set; }
    public string WeightUnit { get; set; } = "kg";
    public decimal? PackageLengthConverted { get; set; }
    public decimal? PackageWidthConverted { get; set; }
    public decimal? PackageHeightConverted { get; set; }
    public string DimensionUnit { get; set; } = "cm";
    public string? ProductWidthRaw { get; set; }
    public string? ProductHeightRaw { get; set; }

    public string? ShippingLabel { get; set; }
    public List<ProductFeedResolvedShippingRate> ShippingRates { get; set; } = [];

    public List<ProductFeedResolvedCustomLabel> CustomLabels { get; set; } = [];
    public List<ProductFeedResolvedCustomField> CustomFields { get; set; } = [];
    public List<string> PromotionIds { get; set; } = [];
}
