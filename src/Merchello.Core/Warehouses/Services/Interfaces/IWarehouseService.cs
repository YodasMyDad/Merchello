using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Parameters;

namespace Merchello.Core.Warehouses.Services.Interfaces;

public interface IWarehouseService
{
    /// <summary>
    /// Selects the best warehouse for a product based on priority, region serviceability, and stock availability
    /// </summary>
    /// <param name="parameters">Parameters for warehouse selection</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Warehouse selection result</returns>
    Task<WarehouseSelectionResult> SelectWarehouseForProduct(
        SelectWarehouseForProductParameters parameters,
        CancellationToken cancellationToken = default);

    // Warehouse CRUD Operations
    Task<CrudResult<Warehouse>> CreateWarehouse(CreateWarehouseParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<Warehouse>> UpdateWarehouse(UpdateWarehouseParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<bool>> DeleteWarehouse(Guid warehouseId, bool force = false, CancellationToken cancellationToken = default);
    Task<List<Warehouse>> GetWarehouses(CancellationToken cancellationToken = default);

    // ProductRootWarehouse Management
    Task<CrudResult<bool>> AddWarehouseToProductRoot(AddWarehouseToProductRootParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<bool>> RemoveWarehouseFromProductRoot(Guid productRootId, Guid warehouseId, CancellationToken cancellationToken = default);
    Task<CrudResult<bool>> UpdateWarehousePriority(UpdateWarehousePriorityParameters parameters, CancellationToken cancellationToken = default);

    // Warehouse Products Management
    /// <summary>
    /// Adds multiple products to a warehouse in bulk.
    /// </summary>
    Task<CrudResult<int>> AddProductsToWarehouseAsync(
        Guid warehouseId,
        List<Guid> productRootIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes multiple products from a warehouse in bulk.
    /// Also removes variant-level stock records.
    /// </summary>
    Task<CrudResult<int>> RemoveProductsFromWarehouseAsync(
        Guid warehouseId,
        List<Guid> productRootIds,
        CancellationToken cancellationToken = default);

    // Stock Management
    Task<CrudResult<bool>> SetProductStock(SetProductStockParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<bool>> AdjustStock(StockAdjustmentParameters parameters, CancellationToken cancellationToken = default);
    Task<CrudResult<bool>> TransferStock(TransferStockParameters parameters, CancellationToken cancellationToken = default);
    Task<List<ProductStockLevel>> GetProductStockLevels(Guid productId, CancellationToken cancellationToken = default);
    Task<List<WarehouseInventoryItem>> GetWarehouseInventory(Guid warehouseId, bool lowStockOnly = false, CancellationToken cancellationToken = default);
    Task<WarehouseInventoryPageDto> GetWarehouseInventoryPagedAsync(WarehouseInventoryQueryParameters parameters, CancellationToken cancellationToken = default);
    Task<List<WarehouseInventoryItem>> GetLowStockProducts(Guid? warehouseId = null, CancellationToken cancellationToken = default);
    Task<InventoryMovementPageDto> GetInventoryMovementsAsync(InventoryMovementQueryParameters parameters, CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries paginated inventory levels across one or all accessible warehouses in the active store.
    /// Default interface method preserves backward compatibility for custom implementations.
    /// </summary>
    Task<WarehouseInventoryPageDto> GetCrossLocationInventoryPagedAsync(
        CrossLocationInventoryQueryParameters parameters,
        CancellationToken cancellationToken = default) =>
        parameters.WarehouseId.HasValue
            ? GetWarehouseInventoryPagedAsync(
                new WarehouseInventoryQueryParameters
                {
                    WarehouseId = parameters.WarehouseId.Value,
                    Search = parameters.Search,
                    LowStockOnly = parameters.LowStockOnly,
                    Page = parameters.Page,
                    PageSize = parameters.PageSize
                },
                cancellationToken)
            : Task.FromResult(new WarehouseInventoryPageDto
            {
                Items = [],
                Page = Math.Max(1, parameters.Page),
                PageSize = Math.Clamp(parameters.PageSize, 1, 200),
                TotalItems = 0,
                TotalPages = 0
            });

    // Warehouse List and Detail DTOs
    /// <summary>
    /// Gets all warehouses as list DTOs with summary data
    /// </summary>
    Task<List<WarehouseListDto>> GetWarehouseListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a warehouse by ID as detail DTO with nested service regions
    /// </summary>
    Task<WarehouseDetailDto?> GetWarehouseDetailAsync(Guid warehouseId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a warehouse by ID
    /// </summary>
    Task<Warehouse?> GetWarehouseByIdAsync(Guid warehouseId, CancellationToken cancellationToken = default);

    // Service Region Management
    /// <summary>
    /// Adds a service region to a warehouse
    /// </summary>
    Task<CrudResult<WarehouseServiceRegion>> AddServiceRegionAsync(
        Guid warehouseId,
        CreateServiceRegionDto dto,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a service region
    /// </summary>
    Task<CrudResult<WarehouseServiceRegion>> UpdateServiceRegionAsync(
        Guid warehouseId,
        Guid regionId,
        CreateServiceRegionDto dto,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a service region
    /// </summary>
    Task<CrudResult<bool>> DeleteServiceRegionAsync(
        Guid warehouseId,
        Guid regionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds or updates multiple service regions on a warehouse in a single atomic operation.
    /// </summary>
    Task<CrudResult<ServiceRegionsBatchResultDto>> AddServiceRegionsBatchAsync(
        Guid warehouseId,
        CreateServiceRegionsBatchDto dto,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CrudResult<ServiceRegionsBatchResultDto>());
}

