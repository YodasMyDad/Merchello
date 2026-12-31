namespace Merchello.Core.Products.Dtos;

/// <summary>
/// DTO to create a new product root with a default variant
/// </summary>
public class CreateProductRootDto
{
    public string RootName { get; set; } = string.Empty;
    public string? GoogleShoppingFeedCategory { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? Vendor { get; set; }
    public List<string>? Tags { get; set; }
    public string? ShoppingFeedBrand { get; set; }
    public string? ShoppingFeedCondition { get; set; }
    public Guid TaxGroupId { get; set; }
    public Guid ProductTypeId { get; set; }
    public List<Guid>? CollectionIds { get; set; }
    public List<Guid>? WarehouseIds { get; set; }
    public List<Guid>? RootImages { get; set; }
    public bool IsDigitalProduct { get; set; }

    // Digital product settings (mapped to/from ExtendedData)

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
    /// Alias of the selected Element Type for custom product properties.
    /// </summary>
    public string? ElementTypeAlias { get; set; }

    /// <summary>
    /// Element Type property values as { "propertyAlias": rawValue, ... }
    /// </summary>
    public Dictionary<string, object?>? ElementProperties { get; set; }

    /// <summary>
    /// Initial default variant configuration
    /// </summary>
    public CreateVariantDto DefaultVariant { get; set; } = new();

    /// <summary>Optional initial publishing status (defaults to Active for backward compatibility) (P5.3).</summary>
    public Merchello.Core.Products.Models.ProductStatus? Status { get; set; }

    /// <summary>Optional scheduled UTC publish date (P5.3).</summary>
    public DateTime? PublishAtUtc { get; set; }

    /// <summary>Optional scheduled UTC unpublish date (P5.3).</summary>
    public DateTime? UnpublishAtUtc { get; set; }

    /// <summary>
    /// Product page description, as rich text editor JSON or HTML.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// URL path of the product page. Generated from the name when left out.
    /// </summary>
    public string? RootUrl { get; set; }

    public string? PageTitle { get; set; }

    public string? MetaDescription { get; set; }

    public string? CanonicalUrl { get; set; }

    public bool? NoIndex { get; set; }

    public string? OpenGraphImage { get; set; }

    /// <summary>
    /// Name of the view that renders the product page. The store's default view when left out.
    /// </summary>
    public string? ViewAlias { get; set; }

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

    /// <summary>Optional pre-configured Braintree Plan ID for recurring billing.</summary>
    public string? BraintreePlanId { get; set; }
}
