using Merchello.Core.Data;
using Merchello.Core.Products.Extensions;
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
        var data = await scope.ExecuteWithContextAsync(async db =>
        {
            var product = await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                .FirstOrDefaultAsync(p => p.Id == productId, ct);
            if (product == null) return (Product: (Product?)null, RequiresSellingPlan: false);

            var requiresSellingPlan = await RequiresSellingPlanAsync(db, product.ProductRootId, ct);
            return (Product: (Product?)product, RequiresSellingPlan: requiresSellingPlan);
        });
        scope.Complete();

        return data.Product == null ? null : MapSnapshot(data.Product, data.RequiresSellingPlan);
    }

    public async Task<ProductAdapterSnapshot?> TryResolveBySkuAsync(string sku, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sku)) return null;
        var normalized = sku.Trim();

        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db =>
        {
            var product = await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                .FirstOrDefaultAsync(p => p.Sku == normalized, ct);
            if (product == null) return (Product: (Product?)null, RequiresSellingPlan: false);

            var requiresSellingPlan = await RequiresSellingPlanAsync(db, product.ProductRootId, ct);
            return (Product: (Product?)product, RequiresSellingPlan: requiresSellingPlan);
        });
        scope.Complete();

        return data.Product == null ? null : MapSnapshot(data.Product, data.RequiresSellingPlan);
    }

    private static async Task<bool> RequiresSellingPlanAsync(MerchelloDbContext db, Guid productRootId, CancellationToken ct)
    {
        var activeGroupFlags = await db.ProductRootSellingPlanGroups
            .AsNoTracking()
            .Where(l => l.ProductRootId == productRootId &&
                        l.SellingPlanGroup != null &&
                        l.SellingPlanGroup.IsActive &&
                        l.SellingPlanGroup.SellingPlans.Any(sp => sp.IsActive))
            .Select(l => l.SellingPlanGroup!.AllowOneTimePurchase)
            .ToListAsync(ct);

        return activeGroupFlags.Count > 0 && activeGroupFlags.All(allowOneTime => !allowOneTime);
    }

    private static ProductAdapterSnapshot MapSnapshot(Product p, bool requiresSellingPlan)
    {
        var root = p.ProductRoot;
        var isPublished = root == null || root.IsCurrentlyPublished();
        var sale = p.GetEffectiveSalePricing();
        return new ProductAdapterSnapshot
        {
            ProductId = p.Id,
            ProductRootId = p.ProductRootId,
            Sku = p.Sku ?? string.Empty,
            Name = p.Name ?? root?.RootName ?? string.Empty,
            RootName = root?.RootName ?? p.Name ?? string.Empty,
            UnitPriceInStoreCurrency = sale.EffectivePrice,
            CompareAtPriceInStoreCurrency = sale.IsOnSale ? sale.CompareAtPrice : null,
            CostOfGoods = p.CostOfGoods,
            TaxGroupId = root?.TaxGroupId,
            IsTaxable = root?.TaxGroupId != null,
            IsAvailableForPurchase = p.AvailableForPurchase && p.CanPurchase && isPublished,
            IsDigitalProduct = root?.IsDigitalProduct ?? false,
            IsSubscriptionProduct = (root?.IsSubscriptionProduct ?? false) || requiresSellingPlan,
            Status = root?.Status ?? ProductStatus.Active,
            ImageUrl = p.Images?.FirstOrDefault() ?? root?.RootImages?.FirstOrDefault()
        };
    }
}
