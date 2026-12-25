using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Products.Services;

public partial class ProductService
{
    /// <summary>
    /// Sorts all matching products by the price the shopper sees. Returns null when the query does not ask for that.
    /// The prices are looked up between two scopes, because the lookup reads the database itself.
    /// </summary>
    private async Task<List<Guid>?> GetIdsByShownPriceAsync(
        ProductQueryParameters parameters,
        int effectiveLowStockThreshold,
        HashSet<Guid>? allowedProductRootIds,
        CancellationToken ct)
    {
        if (parameters.GetShownPricesAsync == null ||
            parameters.OrderBy is not (ProductOrderBy.PriceAsc or ProductOrderBy.PriceDesc))
        {
            return null;
        }

        var rows = await LoadPriceRowsAsync(parameters, effectiveLowStockThreshold, allowedProductRootIds, ct);
        if (rows.Count == 0)
        {
            return [];
        }

        var nowUtc = DateTime.UtcNow;
        var products = rows
            .Select(p => ProductFactory.CreateForPricing(
                p.Id,
                p.ProductRootId,
                p.TaxGroupId,
                ProductSalePricingExtensions.GetEffectiveSalePricing(
                    p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc, nowUtc).EffectivePrice))
            .ToList();
        var shownPrices = await parameters.GetShownPricesAsync(products, ct);

        // Products without a shown price keep their store price, so they stay in the list.
        var storePrices = products.ToDictionary(p => p.Id, p => p.Price);
        decimal PriceOf(Guid id) => shownPrices.TryGetValue(id, out var price) ? price : storePrices[id];
        var sorted = parameters.OrderBy == ProductOrderBy.PriceAsc
            ? rows.OrderBy(p => PriceOf(p.Id))
            : rows.OrderByDescending(p => PriceOf(p.Id));
        return sorted
            .ThenBy(p => p.RootName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Id)
            .Select(p => p.Id)
            .ToList();
    }

    private async Task<List<PriceRow>> LoadPriceRowsAsync(
        ProductQueryParameters parameters,
        int effectiveLowStockThreshold,
        HashSet<Guid>? allowedProductRootIds,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var rows = await scope.ExecuteWithContextAsync(async db =>
        {
            var matchingIds = BuildProductResultQuery(db, parameters, effectiveLowStockThreshold, allowedProductRootIds)
                .Select(p => p.Id);
            return await db.Products
                .AsNoTracking()
                .Where(p => matchingIds.Contains(p.Id))
                .Select(p => new PriceRow(
                    p.Id,
                    p.ProductRootId,
                    p.ProductRoot.TaxGroupId,
                    p.ProductRoot.RootName,
                    p.Price,
                    p.OnSale,
                    p.PreviousPrice,
                    p.SaleStartUtc,
                    p.SaleEndUtc))
                .ToListAsync(ct);
        });
        scope.Complete();
        return rows;
    }

    private sealed record PriceRow(
        Guid Id,
        Guid ProductRootId,
        Guid TaxGroupId,
        string? RootName,
        decimal Price,
        bool OnSale,
        decimal? PreviousPrice,
        DateTime? SaleStartUtc,
        DateTime? SaleEndUtc);
}
