namespace Merchello.Core.Products.Dtos;

public class ProductQueryDto
{
    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 50;

    public string? Search { get; set; }

    public Guid? ProductTypeId { get; set; }

    public List<Guid>? ProductTypeIds { get; set; }

    public Guid? CollectionId { get; set; }

    public List<Guid>? CollectionIds { get; set; }

    public List<Guid>? FilterValueIds { get; set; }

    public string? Availability { get; set; } // "all", "available", "unavailable"

    public string? StockStatus { get; set; }  // "all", "in-stock", "low-stock", "out-of-stock"

    public string? Status { get; set; }       // "all", "draft", "active", "archived"

    public string? Vendor { get; set; }

    public string? Tag { get; set; }

    public string? SortBy { get; set; }

    public string? SortDir { get; set; }

    /// <summary>
    /// When true, bypasses the active store's catalog restriction so Backoffice pickers can browse the full shared catalog.
    /// </summary>
    public bool IgnoreStoreCatalogFilter { get; set; }
}
