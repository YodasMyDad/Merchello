using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Products.Services.Interfaces;

/// <summary>
/// Manages Product Bundle / Composite Product definitions, cycle validation, dynamic component stock calculation,
/// component COGS roll-up, and fulfilment pick-line explosion (P5.2).
/// </summary>
public interface IProductBundleService
{
    Task<ProductBundleConfigDto?> GetBundleConfigAsync(Guid productId, Guid? warehouseId = null, CancellationToken ct = default);

    /// <summary>
    /// Batch-loads bundle configurations for multiple bundle product IDs in a single query.
    /// </summary>
    async Task<Dictionary<Guid, ProductBundleConfigDto>> GetBundleConfigsAsync(
        IReadOnlyCollection<Guid> productIds,
        Guid? warehouseId = null,
        CancellationToken ct = default)
    {
        var results = new Dictionary<Guid, ProductBundleConfigDto>();
        foreach (var productId in productIds)
        {
            if (productId == Guid.Empty || results.ContainsKey(productId))
            {
                continue;
            }

            var config = await GetBundleConfigAsync(productId, warehouseId, ct);
            if (config != null)
            {
                results[productId] = config;
            }
        }

        return results;
    }

    Task<CrudResult<ProductBundleConfigDto>> SaveBundleConfigAsync(Guid productId, SaveProductBundleConfigDto dto, CancellationToken ct = default);

    Task<int> CalculateBundleAvailableStockAsync(Guid bundleProductId, Guid warehouseId, CancellationToken ct = default);

    Task<int> CalculateBundleAvailableStockAsync(
        Guid bundleProductId,
        Guid warehouseId,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? alreadyAllocatedComponentStock,
        CancellationToken ct = default) =>
        CalculateBundleAvailableStockAsync(bundleProductId, warehouseId, ct);

    Task<int> CalculateBundleAvailableStockAsync(
        Guid bundleProductId,
        Guid warehouseId,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? alreadyAllocatedComponentStock,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? releasableComponentReservations,
        CancellationToken ct = default) =>
        CalculateBundleAvailableStockAsync(bundleProductId, warehouseId, alreadyAllocatedComponentStock, ct);

    async Task<BundleStockCapacity> CalculateBundleStockCapacityAsync(
        Guid bundleProductId,
        Guid warehouseId,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? alreadyAllocatedComponentStock = null,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? releasableComponentReservations = null,
        CancellationToken ct = default)
    {
        var immediate = await CalculateBundleAvailableStockAsync(
            bundleProductId,
            warehouseId,
            alreadyAllocatedComponentStock,
            releasableComponentReservations,
            ct);
        return new BundleStockCapacity(
            ImmediateAvailable: immediate,
            AllowsBackorder: false,
            MaxOrderableQuantity: immediate == int.MaxValue ? null : immediate);
    }

    Task<decimal> CalculateBundleCogsAsync(Guid bundleProductId, CancellationToken ct = default);

    Task<List<BundleExplosionLine>> ExplodeBundleAsync(Guid bundleProductId, int bundleQuantity, CancellationToken ct = default);
}
