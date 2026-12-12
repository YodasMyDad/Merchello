namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Lightweight display summary of a <c>ProductRoot</c> assigned to a catalog-restricted store.
/// Returned directly by store detail endpoints so Settings-only users can inspect store assignments
/// without requiring <c>Catalog.Read</c> or paginating the entire catalog.
/// </summary>
public class StoreAssignedProductSummaryDto
{
    public Guid ProductRootId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public string? ProductTypeName { get; set; }
}
