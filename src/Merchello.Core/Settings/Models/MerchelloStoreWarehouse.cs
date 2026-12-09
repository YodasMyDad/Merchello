using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.Settings.Models;

/// <summary>
/// Optional store-to-warehouse fulfilment restriction mapping. When a store has RestrictWarehousesToAssigned = false
/// or zero rows, it inherits all warehouses.
/// </summary>
public class MerchelloStoreWarehouse
{
    public Guid StoreId { get; set; }

    public MerchelloStore? Store { get; set; }

    public Guid WarehouseId { get; set; }

    public Warehouse? Warehouse { get; set; }

    public int SortOrder { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
