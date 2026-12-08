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

    Task<CrudResult<ProductBundleConfigDto>> SaveBundleConfigAsync(Guid productId, SaveProductBundleConfigDto dto, CancellationToken ct = default);

    Task<int> CalculateBundleAvailableStockAsync(Guid bundleProductId, Guid warehouseId, CancellationToken ct = default);

    Task<decimal> CalculateBundleCogsAsync(Guid bundleProductId, CancellationToken ct = default);

    Task<List<BundleExplosionLine>> ExplodeBundleAsync(Guid bundleProductId, int bundleQuantity, CancellationToken ct = default);
}
