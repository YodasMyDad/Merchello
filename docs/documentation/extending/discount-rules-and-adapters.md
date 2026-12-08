---
title: Discount Rules, Price Adjusters & External Product Adapters
description: Extend Merchello's pricing and promotion pipeline with custom IDiscountRuleProvider rules, IPriceAdjuster / IAmountAdjuster hooks, and external IProductAdapter / IProductPricingResolver implementations.
---

# Discount Rules, Price Adjusters &amp; External Product Adapters

Real-world commerce rarely fits inside hardcoded percentage boxes. Whether you need a custom promotional rule (*"15% off if the buyer belongs to a Trade Guild and orders 3+ items from Summer Collection"*), a dynamic formula price for made-to-measure blinds (`width × height × fabricRate`), or a catalog sourced from an external ERP/PIM or Umbraco Document Nodes—Merchello exposes clean, non-breaking C# interfaces for all of them.

## Pricing &amp; Promotion Extensibility Pipeline

```mermaid
flowchart LR
    Src["IProductAdapter\n(Default DB or External ERP / CMS Nodes)"] --> Price["IProductPricingResolver\n(Dynamic Formula / Custom Dimensions)"]
    Price --> Market["IPriceResolutionService\n(Member Tier -> Market Fixed Price -> FX)"]
    Market --> Rules["Composable Discount Engine\nALL / ANY / FUNNEL Trees\n+ Custom IDiscountRuleProvider"]
    Rules --> Adj["IPriceAdjusterPipeline\nCustom IPriceAdjuster &amp; IAmountAdjuster"]
    Adj --> Tax["ITaxOrchestrationService\nGross / Net Single Source of Truth"]
```

## 1. Composable Discount Rule Providers (`IDiscountRuleProvider`)

Merchello's Composable Discount Engine evaluates nested **`ALL`**, **`ANY`**, and **`FUNNEL`** rule trees using 5 built-in rule providers (`OrderAmount`, `OrderLineQuantity`, `Property`, `PaymentMethod`, `ShippingMethod`) plus any custom `IDiscountRuleProvider` auto-discovered via `ExtensionManager`:

```csharp
public sealed class TradeAccountDiscountRuleProvider : IDiscountRuleProvider
{
    public string Alias => "trade-account-tier";
    public string DisplayName => "Trade Account Minimum Credit";

    public Task<DiscountRuleEvaluationResult> EvaluateAsync(
        DiscountRuleEvaluationContext context,
        CancellationToken ct = default)
    {
        var required = context.Config.TryGetValue("minOrderTotal", out var raw)
            && decimal.TryParse(raw?.ToString(), out var min) ? min : 500m;

        return Task.FromResult(context.SubTotal >= required
            ? DiscountRuleEvaluationResult.Pass()
            : DiscountRuleEvaluationResult.Fail($"Trade discount requires at least {required:F2}."));
    }
}
```

## 2. Custom Price &amp; Amount Adjusters (`IPriceAdjuster` / `IAmountAdjuster`)

Auto-discovered by `ExtensionManager` and executed in priority order through `IPriceAdjusterPipeline` to apply custom surcharges, eco-levies, member rebates, or tiered adjustments cleanly inside `ICheckoutService.CalculateBasketAsync()`.

## 3. External Product Adapters (`IProductAdapter` &amp; `IProductPricingResolver`)

Replace or decorate the default DB-backed `IProductAdapter` and `IProductPricingResolver` in DI to hydrate product snapshots from Umbraco content nodes, an ERP/PIM API, or compute custom formula prices from customer personalization inputs (`CustomPropertiesJson`):

```csharp
public sealed class BlindsFormulaPricingResolver(IProductPricingResolver inner) : IProductPricingResolver
{
    public async Task<decimal> ResolveUnitPriceAsync(
        ProductPricingContext context,
        CancellationToken ct = default)
    {
        if (context.CustomProperties is { } props &&
            props.TryGetValue("widthCm", out var wStr) &&
            props.TryGetValue("heightCm", out var hStr) &&
            decimal.TryParse(wStr, out var width) &&
            decimal.TryParse(hStr, out var height))
        {
            var sqMeters = Math.Max(0.5m, (width * height) / 10000m);
            return Math.Round(sqMeters * context.BaseUnitPrice, 2, MidpointRounding.AwayFromZero);
        }

        return await inner.ResolveUnitPriceAsync(context, ct);
    }
}
```

## Related Guides

- [Discount Engine](../discounts/discounts-overview.md)
- [Extension Manager](extension-manager.md)
- [Automated Testing with Merchello.Testing](automated-testing.md)
- [Markets &amp; Fixed Price Lists](../global-commerce/markets-and-price-lists.md)
