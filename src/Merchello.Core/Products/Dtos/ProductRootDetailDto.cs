using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Full product root with all variants and options for the product detail view
/// </summary>
public class ProductRootDetailDto
{
    public Guid Id { get; set; }
    public string RootName { get; set; } = string.Empty;
    public List<Guid> RootImages { get; set; } = [];
    public string? RootUrl { get; set; }
    public string? GoogleShoppingFeedCategory { get; set; }
    public string? Vendor { get; set; }
    public List<string> Tags { get; set; } = [];
    public string? ShoppingFeedBrand { get; set; }
    public string? ShoppingFeedCondition { get; set; }
    public bool IsDigitalProduct { get; set; }

    // Digital product settings (mapped from ExtendedData)

    /// <summary>
    /// How digital products are delivered: "InstantDownload" or "EmailDelivered".
    /// </summary>
    public string? DigitalDeliveryMethod { get; set; }

    /// <summary>
    /// List of Umbraco Media IDs for digital files.
    /// </summary>
    public List<string>? DigitalFileIds { get; set; }

    /// <summary>
    /// Number of days download links remain valid. 0 = never expires.
    /// </summary>
    public int? DownloadLinkExpiryDays { get; set; }

    /// <summary>
    /// Maximum downloads per link. 0 = unlimited.
    /// </summary>
    public int? MaxDownloadsPerLink { get; set; }

    /// <summary>
    /// Aggregate stock status across all variants.
    /// Calculated by backend - frontend should use this instead of deriving status locally.
    /// Digital products will be Untracked, physical products aggregate across variants.
    /// </summary>
    public StockStatus AggregateStockStatus { get; set; }

    /// <summary>
    /// Display label for aggregate stock status (backend source of truth).
    /// </summary>
    public string AggregateStockStatusLabel { get; set; } = string.Empty;

    /// <summary>
    /// CSS class for aggregate stock status badge (backend source of truth).
    /// </summary>
    public string AggregateStockStatusCssClass { get; set; } = string.Empty;

    /// <summary>
    /// Default package configurations for shipping.
    /// Variants inherit these unless they define their own.
    /// </summary>
    public List<ProductPackageDto> DefaultPackageConfigurations { get; set; } = [];

    public string? Description { get; set; }

    // SEO
    public string? MetaDescription { get; set; }
    public string? PageTitle { get; set; }
    public bool NoIndex { get; set; }
    public string? OpenGraphImage { get; set; }
    public string? CanonicalUrl { get; set; }
    public int PendingUrlChangeCount { get; set; }

    // Related entities
    public Guid TaxGroupId { get; set; }
    public string? TaxGroupName { get; set; }
    public Guid ProductTypeId { get; set; }
    public string? ProductTypeName { get; set; }
    public List<Guid> CollectionIds { get; set; } = [];
    public List<Guid> WarehouseIds { get; set; } = [];

    // Options and variants
    public List<ProductOptionDto> ProductOptions { get; set; } = [];
    public List<ProductVariantDto> Variants { get; set; } = [];

    /// <summary>
    /// Available shipping options from assigned warehouses with exclusion status.
    /// </summary>
    public List<ShippingOptionExclusionDto> AvailableShippingOptions { get; set; } = [];

    /// <summary>
    /// Element Type property values as { "propertyAlias": rawValue, ... }
    /// </summary>
    public Dictionary<string, object?>? ElementProperties { get; set; }

    /// <summary>
    /// Alias of the selected Element Type for custom product properties.
    /// </summary>
    public string? ElementTypeAlias { get; set; }

    /// <summary>
    /// The view alias used to render this product on the front-end.
    /// Example: "Gallery" -> ~/Views/Products/Gallery.cshtml
    /// </summary>
    public string? ViewAlias { get; set; }

    /// <summary>Publishing lifecycle status (Draft, Active, Archived) (P5.3).</summary>
    public ProductStatus Status { get; set; } = ProductStatus.Active;

    /// <summary>Optional scheduled UTC publish date (P5.3).</summary>
    public DateTime? PublishAtUtc { get; set; }

    /// <summary>Optional scheduled UTC unpublish date (P5.3).</summary>
    public DateTime? UnpublishAtUtc { get; set; }

    /// <summary>Whether this product is a recurring subscription product (P5.1).</summary>
    public bool IsSubscriptionProduct { get; set; }

    /// <summary>Subscription billing interval (P5.1).</summary>
    public Merchello.Core.Subscriptions.Models.BillingInterval? SubscriptionBillingInterval { get; set; }

    /// <summary>Subscription billing interval count (P5.1).</summary>
    public int? SubscriptionBillingIntervalCount { get; set; }

    /// <summary>Optional subscription free trial days (P5.1).</summary>
    public int? SubscriptionTrialDays { get; set; }

    /// <summary>Optional pre-configured Stripe Price ID (price_...) override for recurring billing.</summary>
    public string? StripePriceId { get; set; }

    /// <summary>Optional pre-configured PayPal Plan ID (P-...) override for recurring billing.</summary>
    public string? PayPalPlanId { get; set; }

    /// <summary>Optional pre-configured Braintree Plan ID for recurring billing (required for Braintree subscriptions).</summary>
    public string? BraintreePlanId { get; set; }
}
