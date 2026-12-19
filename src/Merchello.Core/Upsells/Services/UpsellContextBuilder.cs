using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Builds enriched upsell context line items from basket or invoice data.
/// </summary>
public class UpsellContextBuilder(IProductService productService) : IUpsellContextBuilder
{
    public async Task<List<UpsellContextLineItem>> BuildLineItemsAsync(IEnumerable<LineItem> lineItems, CancellationToken ct = default)
    {
        var allItems = lineItems.ToList();
        var productLineItems = allItems
            .Where(li => li.ProductId.HasValue)
            .ToList();
        var addonLineItems = allItems
            .Where(li => li.LineItemType == LineItemType.Addon && !li.ProductId.HasValue)
            .ToList();

        if (productLineItems.Count == 0 && addonLineItems.Count == 0)
        {
            return [];
        }

        var productIds = productLineItems
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        var products = productIds.Count > 0
            ? await productService.GetVariantsByIds(productIds, ct)
            : [];
        var productLookup = products.ToDictionary(p => p.Id);

        var enriched = new List<UpsellContextLineItem>();
        foreach (var lineItem in productLineItems)
        {
            if (!productLookup.TryGetValue(lineItem.ProductId!.Value, out var product))
            {
                continue;
            }

            enriched.Add(MapLineItem(lineItem, product));
        }

        // Include add-on line items so cart-value triggers reflect full basket value
        foreach (var addon in addonLineItems)
        {
            enriched.Add(new UpsellContextLineItem
            {
                LineItemId = addon.Id,
                IsAddon = true,
                Sku = addon.Sku ?? string.Empty,
                Quantity = addon.Quantity,
                UnitPrice = addon.AmountInStoreCurrency ?? addon.Amount
            });
        }

        return enriched;
    }

    public async Task<UpsellContextLineItem?> BuildLineItemAsync(
        Guid productId,
        int quantity,
        decimal unitPrice,
        CancellationToken ct = default)
    {
        var products = await productService.GetVariantsByIds([productId], ct);
        var product = products.FirstOrDefault();

        // Fallback when caller passes a ProductRootId (e.g., product page root ID)
        if (product == null)
        {
            var root = await productService.GetProductRoot(productId, includeProducts: true, includeWarehouses: false, cancellationToken: ct);
            var fallbackVariant = root?.Products?
                .OrderByDescending(v => v.Default)
                .ThenByDescending(v => v.AvailableForPurchase && v.CanPurchase)
                .FirstOrDefault();

            if (fallbackVariant != null)
            {
                var loadedVariants = await productService.GetVariantsByIds([fallbackVariant.Id], ct);
                product = loadedVariants.FirstOrDefault();
            }
        }

        if (product == null)
        {
            return null;
        }

        var resolvedUnitPrice = unitPrice <= 0 ? product.GetEffectiveSalePricing().EffectivePrice : unitPrice;
        return MapLineItem(product, quantity, resolvedUnitPrice, Guid.NewGuid());
    }

    private static UpsellContextLineItem MapLineItem(LineItem lineItem, Product product)
    {
        // Basket line items are already in store currency (AmountInStoreCurrency is null);
        // Invoice/order line items are in presentment currency, so use AmountInStoreCurrency for store-currency rules.
        var storeCurrencyUnitPrice = lineItem.AmountInStoreCurrency ?? lineItem.Amount;
        return MapLineItem(product, lineItem.Quantity, storeCurrencyUnitPrice, lineItem.Id, lineItem.Sku);
    }

    private static UpsellContextLineItem MapLineItem(
        Product product,
        int quantity,
        decimal unitPrice,
        Guid lineItemId,
        string? skuOverride = null)
    {
        var filters = product.Filters?.ToList() ?? [];
        var supplierIds = ResolveSupplierIds(product);

        return new UpsellContextLineItem
        {
            LineItemId = lineItemId,
            ProductId = product.Id,
            ProductRootId = product.ProductRootId,
            ProductTypeId = product.ProductRoot?.ProductTypeId,
            CollectionIds = product.ProductRoot?.Collections?.Select(c => c.Id).ToList() ?? [],
            ProductFilterIds = filters.Select(f => f.Id).ToList(),
            FiltersByGroup = filters
                .GroupBy(f => f.ProductFilterGroupId)
                .ToDictionary(g => g.Key, g => g.Select(f => f.Id).ToList()),
            SupplierId = supplierIds.Count > 0 ? supplierIds[0] : null,
            SupplierIds = supplierIds,
            Sku = skuOverride ?? product.Sku ?? string.Empty,
            Quantity = quantity,
            UnitPrice = unitPrice
        };
    }

    private static List<Guid> ResolveSupplierIds(Product product)
    {
        var supplierIds = new List<Guid>();
        var seen = new HashSet<Guid>();

        foreach (var prw in (product.ProductRoot?.ProductRootWarehouses ?? []).OrderBy(w => w.PriorityOrder))
        {
            var sid = prw.Warehouse?.SupplierId;
            if (sid.HasValue && sid.Value != Guid.Empty && seen.Add(sid.Value))
            {
                supplierIds.Add(sid.Value);
            }
        }

        foreach (var pw in product.ProductWarehouses ?? [])
        {
            var sid = pw.Warehouse?.SupplierId;
            if (sid.HasValue && sid.Value != Guid.Empty && seen.Add(sid.Value))
            {
                supplierIds.Add(sid.Value);
            }
        }

        return supplierIds;
    }
}
