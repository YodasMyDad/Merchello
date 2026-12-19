using Merchello.Core.Localization.Models;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Full headless product detail DTO returned by <c>GET /api/merchello/storefront/catalog/products/{slugOrId}</c> (P5.4).
/// </summary>
public class CatalogProductDetailDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? RootUrl { get; set; }
    public string? Culture { get; set; }
    public string? PageTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? CanonicalUrl { get; set; }
    public string? OpenGraphImage { get; set; }
    public bool NoIndex { get; set; }
    public bool IsDigitalProduct { get; set; }
    public bool IsSubscriptionProduct { get; set; }
    public BillingInterval? SubscriptionBillingInterval { get; set; }
    public int? SubscriptionBillingIntervalCount { get; set; }
    public int? SubscriptionTrialDays { get; set; }
    public bool AllowOneTimePurchase { get; set; } = true;
    public bool RequiresSellingPlan { get; set; }
    public List<CatalogSellingPlanGroupDto> SellingPlanGroups { get; set; } = [];
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public bool PricesIncludeTax { get; set; }
    public string? ProductTypeName { get; set; }
    public string? ProductTypeAlias { get; set; }
    public string? Vendor { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<string> RootImages { get; set; } = [];
    public List<string> CollectionNames { get; set; } = [];
    public List<CatalogProductOptionDto> Options { get; set; } = [];
    public List<CatalogProductVariantDto> Variants { get; set; } = [];
    public List<CatalogProductPriceTierDto> PriceTiers { get; set; } = [];
    public List<ProductAlternateUrl> AlternateUrls { get; set; } = [];
}
