namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Product collection DTO for the Headless Storefront Catalog API (P5.4).
/// </summary>
public class CatalogCollectionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public int ProductCount { get; set; }
}
