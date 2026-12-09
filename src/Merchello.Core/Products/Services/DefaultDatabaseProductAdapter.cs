using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Default database-backed <see cref="IProductAdapter"/> implementation reading Merchello's product tables (P5.3).
/// </summary>
public class DefaultDatabaseProductAdapter(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : IProductAdapter
{
    public async Task<ProductAdapterSnapshot?> GetProductSnapshotAsync(Guid productId, CancellationToken ct = default)
    {
        if (productId == Guid.Empty) return null;

        using var scope = efCoreScopeProvider.CreateScope();
        var product = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                .FirstOrDefaultAsync(p => p.Id == productId, ct));
        scope.Complete();

        return product == null ? null : MapSnapshot(product);
    }

    public async Task<ProductAdapterSnapshot?> TryResolveBySkuAsync(string sku, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sku)) return null;
        var normalized = sku.Trim();

        using var scope = efCoreScopeProvider.CreateScope();
        var product = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                .FirstOrDefaultAsync(p => p.Sku == normalized, ct));
        scope.Complete();

        return product == null ? null : MapSnapshot(product);
    }

    private static ProductAdapterSnapshot MapSnapshot(Product p)
    {
        var root = p.ProductRoot;
        var isPublished = root == null || root.IsCurrentlyPublished();
        return new ProductAdapterSnapshot
        {
            ProductId = p.Id,
            ProductRootId = p.ProductRootId,
            Sku = p.Sku ?? string.Empty,
            Name = p.Name ?? root?.RootName ?? string.Empty,
            RootName = root?.RootName ?? p.Name ?? string.Empty,
            UnitPriceInStoreCurrency = p.Price,
            CompareAtPriceInStoreCurrency = p.OnSale ? p.PreviousPrice : null,
            CostOfGoods = p.CostOfGoods,
            TaxGroupId = root?.TaxGroupId,
            IsTaxable = root?.TaxGroupId != null,
            IsAvailableForPurchase = p.AvailableForPurchase && p.CanPurchase && isPublished,
            IsDigitalProduct = root?.IsDigitalProduct ?? false,
            IsSubscriptionProduct = root?.IsSubscriptionProduct ?? false,
            Status = root?.Status ?? ProductStatus.Active,
            ImageUrl = p.Images?.FirstOrDefault() ?? root?.RootImages?.FirstOrDefault()
        };
    }
}
