namespace Merchello.Core.Settings.Dtos;

public class UpdateStoreWarehousesDto
{
    public bool RestrictWarehousesToAssigned { get; set; }
    public List<Guid> WarehouseIds { get; set; } = [];
}
