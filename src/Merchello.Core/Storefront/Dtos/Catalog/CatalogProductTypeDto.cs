namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Product type DTO for the Headless Storefront Catalog API (P5.4).
/// </summary>
public class CatalogProductTypeDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Alias { get; set; }
    public int ProductCount { get; set; }
}
