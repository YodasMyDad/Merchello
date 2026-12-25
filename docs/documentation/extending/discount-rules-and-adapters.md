---
title: Discount Rules, Price Adjusters & External Product Adapters
description: Extend Merchello's pricing and promotion pipeline with custom IDiscountRuleProvider rules, IPriceAdjuster / IAmountAdjuster hooks, and external IProductAdapter / IProductPricingResolver implementations.
---

# Discount Rules, Price Adjusters & External Product Adapters

Real-world commerce rarely fits inside hardcoded percentage boxes. Whether you need a custom promotional rule (*"15% off if the buyer belongs to a Trade Guild and orders 3+ items from Summer Collection"*), a dynamic formula price for made-to-measure blinds (`width × height × fabricRate`), or a catalog sourced from an external ERP/PIM or Umbraco Document Nodes—Merchello exposes clean, non-breaking C# interfaces for all of them.

## Pricing & Promotion Extensibility Pipeline

```mermaid
flowchart LR
    Src["IProductAdapter\n(Default DB or External ERP / CMS Nodes)"] --> Price["IProductPricingResolver\n(Dynamic Formula / Custom Dimensions)"]
    Price --> Market["IPriceResolutionService\n(Member Tier -> Market Fixed Price -> FX)"]
    Market --> Rules["Composable Discount Engine\nALL / ANY / FUNNEL Trees\n+ Custom IDiscountRuleProvider"]
    Rules --> Adj["IPriceAdjusterPipeline\nCustom IPriceAdjuster & IAmountAdjuster"]
    Adj --> Tax["ITaxOrchestrationService\nGross / Net Single Source of Truth"]
```

## 1. Composable Discount Rule Providers (`IDiscountRuleProvider`)

Merchello's Composable Discount Engine evaluates nested **`ALL`**, **`ANY`**, and **`FUNNEL`** rule trees using 5 built-in rule providers (`country`, `order-property`, `line-item-property`, `payment-method`, `shipping-method`) plus any custom `IDiscountRuleProvider` auto-discovered via `ExtensionManager`:

```csharp
using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;

public sealed class TradeAccountDiscountRuleProvider : IDiscountRuleProvider
{
    public string Alias => "trade-account-tier";
    public string DisplayName => "Trade Account Minimum Spend";
    public string Description => "Matches orders meeting a minimum trade subtotal threshold.";
    public IReadOnlyList<string> SettingKeys => ["minOrderTotal"];

    public DiscountRuleEvaluationResult Evaluate(DiscountRuleEvaluationContext context)
    {
        var required = context.Settings.TryGetValue("minOrderTotal", out var raw)
            && decimal.TryParse(raw, out var min) ? min : 500m;

        return context.DiscountContext.SubTotal >= required
            ? DiscountRuleEvaluationResult.Match(context.CandidateLineItems)
            : DiscountRuleEvaluationResult.Fail($"Trade discount requires at least {required:F2}.");
    }
}
```

## 2. Custom Price & Amount Adjusters (`IPriceAdjuster` / `IAmountAdjuster`)

Auto-discovered by `ExtensionManager` and executed in ascending `SortOrder` (default `1000`) through `IPriceAdjusterPipeline` inside `ICheckoutService.CalculateBasketAsync()`:

- **`IPriceAdjuster` (pre-tax):** Runs before tax calculation — ideal for eco-levies, packaging surcharges, or member rebates that affect taxable subtotal.
- **`IAmountAdjuster` (post-tax):** Runs after tax calculation — ideal for rounding adjustments, charitable round-ups, or non-taxable fees.

With an external tax provider, `context.Tax` and `context.Total` of an `IPriceAdjuster` hold the shop's own tax rates, because the provider is asked afterwards, with your adjustments included. The order takes over the adjustments that the shopper saw: your adjusters are not asked again when the order is made, unless the basket changed or had no adjustments. An order discount reduces the goods first, and a taxable charge of an adjuster only when the goods are fully discounted.

```csharp
using Merchello.Core.Accounting.Providers.Interfaces;
using Merchello.Core.Accounting.Providers.Models;

// Pre-tax adjuster example (e.g., pallet handling fee on large wholesale baskets)
public sealed class WholesalePalletFeeAdjuster : IPriceAdjuster
{
    public string Alias => "wholesale-pallet-fee";
    public int SortOrder => 500;

    public Task ApplyPriceAdjustmentsAsync(
        PriceAdjusterContext context,
        CancellationToken cancellationToken = default)
    {
        var totalQty = context.Basket.LineItems.Sum(li => li.Quantity);
        if (totalQty >= 50)
        {
            context.Adjustments.Add(new PriceAdjustment
            {
                AdjusterAlias = Alias,
                Name = "Pallet Handling Fee",
                Amount = 25.00m
            });
        }

        return Task.CompletedTask;
    }
}

// Post-tax adjuster example (e.g., round order total to nearest whole unit)
public sealed class CharitableRoundUpAdjuster : IAmountAdjuster
{
    public string Alias => "charitable-round-up";
    public int SortOrder => 1000;

    public Task ApplyAmountAdjustmentsAsync(
        PriceAdjusterContext context,
        CancellationToken cancellationToken = default)
    {
        var ceiling = Math.Ceiling(context.Total);
        var delta = ceiling - context.Total;
        if (delta > 0m)
        {
            context.Adjustments.Add(new PriceAdjustment
            {
                AdjusterAlias = Alias,
                Name = "Charity Round-Up",
                Amount = delta
            });
        }

        return Task.CompletedTask;
    }
}
```

## 3. External Product Adapters (`IProductAdapter` & `IProductPricingResolver`)

Replace or decorate the default DB-backed `IProductAdapter` and `IProductPricingResolver` in DI to hydrate product snapshots from Umbraco content nodes or an external ERP/PIM API, or compute dynamic formula prices from customer personalization inputs (`CustomProperties`):

```csharp
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;

public sealed class ErpCatalogProductAdapter(IProductAdapter inner, IErpClient erpClient) : IProductAdapter
{
    public async Task<ProductAdapterSnapshot?> GetProductSnapshotAsync(
        Guid productId,
        CancellationToken ct = default)
    {
        var snapshot = await inner.GetProductSnapshotAsync(productId, ct);
        if (snapshot is null) return null;

        // Enrich unit price or availability from an external ERP/PIM in store currency
        var liveErpPrice = await erpClient.TryGetPriceAsync(snapshot.Sku, ct);
        return liveErpPrice.HasValue
            ? snapshot with { UnitPriceInStoreCurrency = liveErpPrice.Value }
            : snapshot;
    }

    public Task<ProductAdapterSnapshot?> TryResolveBySkuAsync(string sku, CancellationToken ct = default)
        => inner.TryResolveBySkuAsync(sku, ct);
}
```

```csharp
using Merchello.Core.Markets.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;

public sealed class BlindsFormulaPricingResolver(IProductPricingResolver inner) : IProductPricingResolver
{
    public async Task<ResolvedProductPrice> ResolveUnitPriceAsync(
        ProductPricingResolutionContext context,
        CancellationToken ct = default)
    {
        var resolved = await inner.ResolveUnitPriceAsync(context, ct);

        if (context.CustomProperties is { } props &&
            props.TryGetValue("widthCm", out var wStr) &&
            props.TryGetValue("heightCm", out var hStr) &&
            decimal.TryParse(wStr, out var width) &&
            decimal.TryParse(hStr, out var height))
        {
            var sqMeters = Math.Max(0.5m, (width * height) / 10000m);
            var formulaPrice = Math.Round(sqMeters * resolved.UnitPrice, 2, MidpointRounding.AwayFromZero);
            return new ResolvedProductPrice
            {
                UnitPrice = formulaPrice,
                CompareAtPrice = resolved.CompareAtPrice,
                CurrencyCode = resolved.CurrencyCode,
                IsFixedPresentmentOverride = resolved.IsFixedPresentmentOverride,
                PriceListId = resolved.PriceListId,
                MarketId = resolved.MarketId,
                PricesIncludeTax = resolved.PricesIncludeTax,
                Source = "BlindsFormula"
            };
        }

        return resolved;
    }
}
```

## Related Guides

- [Discount Engine](../discounts/discounts-overview.md)
- [Extension Manager](extension-manager.md)
- [Automated Testing with Merchello.Testing](automated-testing.md)
- [Markets & Fixed Price Lists](../global-commerce/markets-and-price-lists.md)
