using Merchello.Core.Accounting.Models;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Products.Models;

public class ProductRoot
{
    /// <summary>
    /// The Root Product Id
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// The root name, i.e. Name Mesh Office Chair
    /// </summary>
    public string? RootName { get; set; }

    /// <summary>
    /// Product Options which generate the variants
    /// </summary>
    public List<ProductOption> ProductOptions { get; set; } = [];

    /// <summary>
    /// The tax group for this product
    /// </summary>
    public virtual TaxGroup? TaxGroup { get; set; }

    /// <summary>
    /// the tax group id
    /// </summary>
    public Guid TaxGroupId { get; set; }

    /// <summary>
    /// The product type for this product
    /// </summary>
    public virtual ProductType ProductType { get; set; } = default!;

    /// <summary>
    /// the product type id
    /// </summary>
    public Guid ProductTypeId { get; set; }

    /// <summary>
    /// The Google shopping feed category
    /// https://www.google.com/basepages/producttype/taxonomy-with-ids.en-GB.txt
    /// </summary>
    public string? GoogleShoppingFeedCategory { get; set; }

    /// <summary>
    /// First-class product vendor / brand name (indexed for filtering, reporting, and feeds).
    /// </summary>
    public string? Vendor { get; set; }

    /// <summary>
    /// Default brand used for shopping feeds when variant override is not set.
    /// </summary>
    public string? ShoppingFeedBrand { get; set; }

    /// <summary>
    /// Default condition used for shopping feeds (Google requires values like "new", "used", "refurbished").
    /// </summary>
    public string ShoppingFeedCondition { get; set; } = "new";

    /// <summary>
    /// The product images, these are appended to the end of the main product
    /// </summary>
    public List<string> RootImages { get; set; } = [];

    /// <summary>
    /// The url for the product
    /// </summary>
    public string? RootUrl { get; set; }

    /// <summary>
    /// A collection of associated product warehouses that relate to the product's storage or availability locations.
    /// </summary>
    public ICollection<ProductRootWarehouse> ProductRootWarehouses { get; set; } = [];


    /// <summary>
    /// The main products (Variants or default product)
    /// </summary>
    public virtual ICollection<Product> Products { get; set; } = [];

    /// <summary>
    /// Default package configurations for shipping.
    /// When populated, these define how the product ships (one or more boxes).
    /// Variants inherit these unless they define their own PackageConfigurations.
    /// </summary>
    public List<ProductPackage> DefaultPackageConfigurations { get; set; } = [];

    /// <summary>
    /// The Collections this product is in
    /// </summary>
    public virtual ICollection<ProductCollection> Collections { get; set; } = [];

    /// <summary>
    /// Explicit collection membership links carrying merchandising sort order and automatic flags.
    /// </summary>
    public virtual ICollection<ProductRootCollection> ProductRootCollections { get; set; } = [];

    /// <summary>
    /// Normalized product tag assignments for this product root.
    /// </summary>
    public virtual ICollection<ProductRootTag> ProductRootTags { get; set; } = [];

    /// <summary>
    /// Subscribe &amp; Save selling plan group assignments for this product root.
    /// </summary>
    public virtual ICollection<ProductRootSellingPlanGroup> ProductRootSellingPlanGroups { get; set; } = [];

    /// <summary>
    /// Indicates whether this is a digital product (no physical shipping required).
    /// Digital products do not require warehouse assignment or shipping options.
    /// </summary>
    public bool IsDigitalProduct { get; set; }

    /// <summary>
    /// Whether this product can be shipped via external carrier providers (FedEx, UPS, etc.).
    /// When false, only flat-rate shipping options are available for this product.
    /// Defaults to true so products are carrier-eligible by default.
    /// </summary>
    public bool AllowExternalCarrierShipping { get; set; } = true;

    /// <summary>
    /// The product description
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// The meta description for SEO
    /// </summary>
    public string? MetaDescription { get; set; }

    /// <summary>
    /// The page title for SEO
    /// </summary>
    public string? PageTitle { get; set; }

    /// <summary>
    /// Whether this product should be hidden from search engines
    /// </summary>
    public bool NoIndex { get; set; }

    /// <summary>
    /// The Open Graph image media ID for social sharing
    /// </summary>
    public string? OpenGraphImage { get; set; }

    /// <summary>
    /// Optional canonical URL for SEO duplicate content handling
    /// </summary>
    public string? CanonicalUrl { get; set; }

    /// <summary>
    /// JSON-serialized property data from the selected Element Type.
    /// Stores values as { "propertyAlias": rawValue, ... }
    /// </summary>
    public string? ElementPropertyData { get; set; }

    /// <summary>
    /// Alias of the selected Element Type for custom product properties.
    /// When set, the Element Type's tabs and properties are rendered in the product workspace.
    /// </summary>
    public string? ElementTypeAlias { get; set; }

    /// <summary>
    /// The view alias used to render this product on the front-end.
    /// Example: "Gallery" -> ~/Views/Products/Gallery.cshtml
    /// </summary>
    public string? ViewAlias { get; set; }

    /// <summary>
    /// Whether this is a subscription product with recurring billing.
    /// </summary>
    public bool IsSubscriptionProduct { get; set; }

    /// <summary>
    /// The billing interval for subscription products.
    /// </summary>
    public BillingInterval? SubscriptionBillingInterval { get; set; }

    /// <summary>
    /// The billing interval count (e.g., 3 for quarterly when interval is Monthly).
    /// </summary>
    public int? SubscriptionBillingIntervalCount { get; set; }

    /// <summary>
    /// The number of trial days for subscription products.
    /// </summary>
    public int? SubscriptionTrialDays { get; set; }

    /// <summary>
    /// Publishing lifecycle status (Draft, Active, Archived). Defaults to Active (10) for upgraded catalogs (P5.3).
    /// </summary>
    public ProductStatus Status { get; set; } = ProductStatus.Active;

    /// <summary>
    /// Optional UTC timestamp when this product automatically becomes published/visible (P5.3).
    /// </summary>
    public DateTime? PublishAtUtc { get; set; }

    /// <summary>
    /// Optional UTC timestamp when this product automatically becomes unpublished/archived (P5.3).
    /// </summary>
    public DateTime? UnpublishAtUtc { get; set; }

    /// <summary>
    /// Returns true when this product is currently published and within its optional scheduling window.
    /// </summary>
    public bool IsCurrentlyPublished(DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        if (Status != ProductStatus.Active)
        {
            return false;
        }

        if (PublishAtUtc.HasValue && PublishAtUtc.Value > now)
        {
            return false;
        }

        if (UnpublishAtUtc.HasValue && UnpublishAtUtc.Value <= now)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Extended data dictionary for storing additional product metadata.
    /// Used for digital product settings, custom attributes, plugin data, etc.
    /// Keys should use Constants.ExtendedDataKeys for consistency.
    /// </summary>
    public Dictionary<string, object> ExtendedData { get; set; } = [];
}

