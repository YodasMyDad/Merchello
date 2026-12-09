namespace Merchello.Core.Settings.Dtos;

public class UpdateStoreCatalogDto
{
    public bool RestrictCatalogToAssignedProducts { get; set; }
    public List<Guid> ProductRootIds { get; set; } = [];
}
