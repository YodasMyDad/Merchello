namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Filter group containing filter values for the Headless Storefront Catalog API (P5.4).
/// </summary>
public class CatalogFilterGroupDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public List<CatalogFilterValueDto> Filters { get; set; } = [];
}
