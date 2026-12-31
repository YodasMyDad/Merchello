namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Adds a product to stores and removes it from stores. Stores that are not named stay as they are.
/// </summary>
public class ChangeProductStoresDto
{
    public List<Guid> AddStoreIds { get; set; } = [];

    public List<Guid> RemoveStoreIds { get; set; } = [];
}
