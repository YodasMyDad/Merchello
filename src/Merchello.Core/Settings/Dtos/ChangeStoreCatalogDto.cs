namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Adds products to and removes products from a store. Products that are not named stay as they are.
/// </summary>
public class ChangeStoreCatalogDto
{
    /// <summary>
    /// Leave it out to keep the current setting.
    /// </summary>
    public bool? RestrictCatalogToAssignedProducts { get; set; }

    public List<Guid> AddProductRootIds { get; set; } = [];

    public List<Guid> RemoveProductRootIds { get; set; } = [];
}
