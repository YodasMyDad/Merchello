namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Adds warehouses to and removes warehouses from a store. Warehouses that are not named stay as they are.
/// </summary>
public class ChangeStoreWarehousesDto
{
    /// <summary>
    /// Leave it out to keep the current setting.
    /// </summary>
    public bool? RestrictWarehousesToAssigned { get; set; }

    public List<Guid> AddWarehouseIds { get; set; } = [];

    public List<Guid> RemoveWarehouseIds { get; set; } = [];
}
