using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services.Parameters;

public class ProductQueryParameters
{
    public int CurrentPage { get; set; } = 1;
    public int AmountPerPage { get; set; } = 20;
    public bool NoTracking { get; set; } = true;
    public ProductOrderBy OrderBy { get; set; } = ProductOrderBy.PriceAsc;
    public Guid? ProductTypeKey { get; set; }
    public List<Guid>? ProductTypeKeys { get; set; }
    public Guid? ProductRootKey { get; set; }
    public List<Guid>? ProductRootKeys { get; set; }
    public List<Guid>? ProductIds { get; set; }
    public string? ProductTypeAlias { get; set; }
    public List<Guid>? CollectionIds { get; set; }
    public List<Guid>? FilterKeys { get; set; }

    /// <summary>
    /// Faceted filter groups where each inner list matches ANY filter within that group (OR),
    /// and multiple groups must ALL match (AND across groups).
    /// </summary>
    public List<List<Guid>>? FilterKeyGroups { get; set; }

    public List<Guid>? SupplierIds { get; set; }
    public bool AllVariants { get;set;}
    public bool IncludeProductWarehouses { get; set; } = false;
    public bool IncludeSiblingVariants { get; set; } = false;
    public bool IncludeProductRootWarehouses { get; set; } = false;
    public bool IncludeProductFilters { get; set; } = false;

    /// <summary>
    /// Search term to filter products by name or SKU (case-insensitive).
    /// Applied at database level for optimal performance.
    /// </summary>
    public string? Search { get; set; }

    /// <summary>
    /// Filter by product availability status.
    /// </summary>
    public ProductAvailabilityFilter AvailabilityFilter { get; set; } = ProductAvailabilityFilter.All;

    /// <summary>
    /// Filter by stock status (in-stock, low-stock, out-of-stock).
    /// </summary>
    public ProductStockStatusFilter StockStatusFilter { get; set; } = ProductStockStatusFilter.All;

    private int? _lowStockThreshold;

    internal bool HasExplicitLowStockThreshold => _lowStockThreshold.HasValue;

    /// <summary>
    /// Threshold for "low stock" status. Products with stock at or below this value
    /// (but greater than 0) are considered low stock. Default: 5.
    /// When not explicitly assigned, ProductService resolves the store's configured LowStockThreshold.
    /// </summary>
    public int LowStockThreshold
    {
        get => _lowStockThreshold ?? 5;
        set => _lowStockThreshold = value;
    }

    /// <summary>
    /// Minimum price filter. Products with price below this value will be excluded.
    /// </summary>
    public decimal? MinPrice { get; set; }

    /// <summary>
    /// Maximum price filter. Products with price above this value will be excluded.
    /// </summary>
    public decimal? MaxPrice { get; set; }

    /// <summary>
    /// Start date for popularity calculation. Only completed orders on or after this date are included.
    /// Used when OrderBy is set to Popularity.
    /// </summary>
    public DateTime? PopularityFromDate { get; set; }

    /// <summary>
    /// End date for popularity calculation. Only completed orders on or before this date are included.
    /// Used when OrderBy is set to Popularity.
    /// </summary>
    public DateTime? PopularityToDate { get; set; }

    /// <summary>
    /// Filter products by warehouse assignment. When set, only products assigned to this warehouse
    /// via ProductRootWarehouse are included.
    /// </summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>
    /// Optional explicit publishing lifecycle status filter (Draft, Active, Archived) (P5.3).
    /// </summary>
    public ProductStatus? Status { get; set; }

    /// <summary>
    /// Optional vendor name filter (case-insensitive exact match).
    /// </summary>
    public string? Vendor { get; set; }

    /// <summary>
    /// Optional normalized product tag filter (case-insensitive exact match).
    /// </summary>
    public string? Tag { get; set; }

    /// <summary>
    /// When true, restricts results to currently published products (Status == Active and within [PublishAtUtc, UnpublishAtUtc)) (P5.3).
    /// Defaults to false so Backoffice queries continue returning all products.
    /// </summary>
    public bool PublishedOnly { get; set; }

    /// <summary>
    /// When true, bypasses the active store's RestrictCatalogToAssignedProducts allow-list filter
    /// (used by Backoffice pickers that need to assign products from the shared catalog).
    /// </summary>
    public bool IgnoreStoreCatalogFilter { get; set; }

    /// <summary>
    /// Looks up the prices a shopper sees, by product id. When set, price sorting follows these prices. Without it the
    /// sort uses the store price before tax, which can differ from the order on the page: with several tax rates, or
    /// with market and customer prices. The products passed in only have an id, prices and a tax group.
    /// Only <see cref="Interfaces.IProductService.QueryProducts"/> uses it.
    /// </summary>
    public Func<IReadOnlyCollection<Product>, CancellationToken, Task<IReadOnlyDictionary<Guid, decimal>>>? GetShownPricesAsync { get; set; }
}
