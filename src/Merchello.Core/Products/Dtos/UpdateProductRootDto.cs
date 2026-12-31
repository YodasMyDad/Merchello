using Merchello.Core.Products.Models;
using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// DTO to update an existing product root
/// </summary>
public class UpdateProductRootDto
{
    /// <summary>
    /// Looks at the record as it is inside the save, while the write lock is held. A text stops the save with that error.
    /// </summary>
    internal Func<ProductRoot, string?>? CheckBeforeSave { get; set; }

    /// <summary>
    /// For imports: a <see cref="RootUrl"/> that this product cannot have does not stop the save. The product keeps its
    /// URL, and the result has a warning.
    /// </summary>
    internal bool KeepUrlWhenRefused { get; set; }

    public string? RootName { get; set; }
    public List<Guid>? RootImages { get; set; }

    [MaxLength(1000)]
    public string? RootUrl { get; set; }

    [MaxLength(1000)]
    public string? GoogleShoppingFeedCategory { get; set; }

    [MaxLength(200)]
    public string? Vendor { get; set; }

    /// <summary>
    /// When true, clears <see cref="Vendor"/> back to null.
    /// </summary>
    public bool ClearVendor { get; set; }

    /// <summary>
    /// When provided (non-null), replaces the product's normalized tags with these values.
    /// </summary>
    public List<string>? Tags { get; set; }

    [MaxLength(150)]
    public string? ShoppingFeedBrand { get; set; }

    [MaxLength(20)]
    public string? ShoppingFeedCondition { get; set; }
    public bool? IsDigitalProduct { get; set; }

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

    public Guid? TaxGroupId { get; set; }
    public Guid? ProductTypeId { get; set; }
    public List<Guid>? CollectionIds { get; set; }
    public List<Guid>? WarehouseIds { get; set; }

    /// <summary>
    /// Default package configurations for shipping.
    /// Variants inherit these unless they define their own.
    /// </summary>
    public List<ProductPackageDto>? DefaultPackageConfigurations { get; set; }

    public string? Description { get; set; }

    // SEO
    [MaxLength(200)]
    public string? MetaDescription { get; set; }

    [MaxLength(100)]
    public string? PageTitle { get; set; }
    public bool? NoIndex { get; set; }

    [MaxLength(255)]
    public string? OpenGraphImage { get; set; }

    [MaxLength(1000)]
    public string? CanonicalUrl { get; set; }

    /// <summary>
    /// Element Type property values as { "propertyAlias": rawValue, ... }
    /// </summary>
    public Dictionary<string, object?>? ElementProperties { get; set; }

    /// <summary>
    /// Alias of the selected Element Type for custom product properties.
    /// </summary>
    [MaxLength(200)]
    public string? ElementTypeAlias { get; set; }

    /// <summary>
    /// The view alias used to render this product on the front-end.
    /// Example: "Gallery" -> ~/Views/Products/Gallery.cshtml
    /// </summary>
    [MaxLength(200)]
    public string? ViewAlias { get; set; }

    /// <summary>Optional publishing lifecycle status update (Draft, Active, Archived) (P5.3).</summary>
    public Merchello.Core.Products.Models.ProductStatus? Status { get; set; }

    /// <summary>Optional scheduled UTC publish date update (P5.3).</summary>
    public DateTime? PublishAtUtc { get; set; }

    /// <summary>When true, clears PublishAtUtc (P5.3).</summary>
    public bool ClearPublishAtUtc { get; set; }

    /// <summary>Optional scheduled UTC unpublish date update (P5.3).</summary>
    public DateTime? UnpublishAtUtc { get; set; }

    /// <summary>When true, clears UnpublishAtUtc (P5.3).</summary>
    public bool ClearUnpublishAtUtc { get; set; }

    /// <summary>Optional subscription product toggle (P5.1).</summary>
    public bool? IsSubscriptionProduct { get; set; }

    /// <summary>Optional subscription billing interval (P5.1).</summary>
    public Merchello.Core.Subscriptions.Models.BillingInterval? SubscriptionBillingInterval { get; set; }

    /// <summary>Optional subscription billing interval count (P5.1).</summary>
    public int? SubscriptionBillingIntervalCount { get; set; }

    /// <summary>Optional subscription free trial days (P5.1).</summary>
    public int? SubscriptionTrialDays { get; set; }

    /// <summary>Optional pre-configured Stripe Price ID (price_...) override for recurring billing (empty string clears).</summary>
    public string? StripePriceId { get; set; }

    /// <summary>Optional pre-configured PayPal Plan ID (P-...) override for recurring billing (empty string clears).</summary>
    public string? PayPalPlanId { get; set; }

    /// <summary>Optional pre-configured Braintree Plan ID for recurring billing (empty string clears).</summary>
    public string? BraintreePlanId { get; set; }
}
