using Merchello.Core.Products.Models;

namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Product collection DTO for the Headless Storefront Catalog API (P5.4 / Phase 9).
/// </summary>
public class CatalogCollectionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Description { get; set; }
    public Guid? ImageMediaKey { get; set; }
    public string? ImageUrl { get; set; }
    public string? PageTitle { get; set; }
    public string? MetaDescription { get; set; }
    public bool NoIndex { get; set; }
    public CollectionSortOrder DefaultSortOrder { get; set; } = CollectionSortOrder.Featured;
    public CollectionType CollectionType { get; set; } = CollectionType.Manual;
    public int ProductCount { get; set; }
}
