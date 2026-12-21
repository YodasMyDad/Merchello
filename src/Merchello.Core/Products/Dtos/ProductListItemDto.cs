using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Product list item for the admin backoffice grid view
/// </summary>
public class ProductListItemDto
{
    public Guid Id { get; set; }

    public Guid ProductRootId { get; set; }

    public string RootName { get; set; } = string.Empty;

    public string? Sku { get; set; }

    public decimal Price { get; set; }

    public decimal? MinPrice { get; set; }

    public decimal? MaxPrice { get; set; }

    public bool Purchaseable { get; set; }

    /// <summary>
    /// Display label for purchase status (backend source of truth).
    /// </summary>
    public string PurchaseStatusLabel { get; set; } = string.Empty;

    /// <summary>
    /// CSS class for purchase status badge (backend source of truth).
    /// </summary>
    public string PurchaseStatusCssClass { get; set; } = string.Empty;

    public int VariantCount { get; set; }

    public string ProductTypeName { get; set; } = string.Empty;

    public string? Vendor { get; set; }

    public List<string> Tags { get; set; } = [];

    public List<string> CollectionNames { get; set; } = [];

    public string? ImageUrl { get; set; }

    /// <summary>
    /// Whether this product has at least one warehouse assigned (via ProductRootWarehouse)
    /// </summary>
    public bool HasWarehouse { get; set; }

    /// <summary>
    /// Whether any assigned warehouse has shipping options configured
    /// </summary>
    public bool HasShippingOptions { get; set; }

    /// <summary>
    /// Whether this is a digital product that doesn't require shipping
    /// </summary>
    public bool IsDigitalProduct { get; set; }

    /// <summary>
    /// Calculated display price in customer's currency, optionally including tax.
    /// Null when fetched without display context (e.g., admin API).
    /// </summary>
    public ProductDisplayPrice? DisplayPrice { get; set; }

    /// <summary>
    /// Priority order for warehouse-specific product lists.
    /// Only populated when querying by WarehouseId.
    /// </summary>
    public int? PriorityOrder { get; set; }

    /// <summary>Publishing lifecycle status (Draft, Active, Archived) (P5.3).</summary>
    public ProductStatus Status { get; set; } = ProductStatus.Active;

    /// <summary>Display label for publishing lifecycle status (backend source of truth).</summary>
    public string StatusLabel { get; set; } = string.Empty;

    /// <summary>CSS class for publishing lifecycle status badge (backend source of truth).</summary>
    public string StatusCssClass { get; set; } = string.Empty;

    /// <summary>Whether this product is a recurring subscription product (P5.1).</summary>
    public bool IsSubscriptionProduct { get; set; }

    /// <summary>Whether this variant is configured as a product bundle (P5.2).</summary>
    public bool IsBundle { get; set; }

    /// <summary>Number of unreviewed product URL/slug changes awaiting redirect activation or dismissal.</summary>
    public int PendingUrlChangeCount { get; set; }
}
