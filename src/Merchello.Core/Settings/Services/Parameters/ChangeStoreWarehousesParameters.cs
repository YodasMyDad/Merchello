namespace Merchello.Core.Settings.Services.Parameters;

public class ChangeStoreWarehousesParameters
{
    public required Guid StoreId { get; init; }

    /// <summary>
    /// Null keeps the current setting.
    /// </summary>
    public bool? RestrictWarehousesToAssigned { get; init; }

    public IReadOnlyCollection<Guid> AddWarehouseIds { get; init; } = [];

    public IReadOnlyCollection<Guid> RemoveWarehouseIds { get; init; } = [];
}
