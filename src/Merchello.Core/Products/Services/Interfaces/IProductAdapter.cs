using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services.Interfaces;

/// <summary>
/// Extensible product catalog adapter (P5.3).
/// Default implementation reads from Merchello's database; agencies may replace or decorate this in DI
/// to resolve products from an external ERP, PIM, or custom Umbraco Content catalog.
/// </summary>
public interface IProductAdapter
{
    Task<ProductAdapterSnapshot?> GetProductSnapshotAsync(Guid productId, CancellationToken ct = default);

    Task<ProductAdapterSnapshot?> TryResolveBySkuAsync(string sku, CancellationToken ct = default);
}
