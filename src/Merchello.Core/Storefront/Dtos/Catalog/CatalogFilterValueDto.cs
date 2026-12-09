namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Single filter option value for the Headless Storefront Catalog API (P5.4).
/// </summary>
public class CatalogFilterValueDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? HexColour { get; set; }
    public int SortOrder { get; set; }
}
