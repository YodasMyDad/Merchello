---
description: Implement IProductFeedValueResolver and IProductFeedPreloadableResolver to populate Google Shopping custom labels/attributes and OpenAI ads_metadata/custom attributes.
---

# Creating Product Feed Value Resolvers

Product feed value resolvers compute per-product values at generation time across **Google Shopping XML** and **OpenAI (ChatGPT Shopping) JSONL/JSON/CSV/TSV** feeds:

- **Custom Labels tab:** `g:custom_label_0`–`g:custom_label_4` (Google XML) and named keys inside `ads_metadata` (OpenAI, e.g., `best_seller`, `margin_tier`, `price_tier`).
- **Custom Fields tab:** `<g:{attribute}>` (including repeatable elements and nested `<g:product_detail>`) and OpenAI standard/custom attributes.

## Contracts

Implement `IProductFeedValueResolver`, plus optional `IProductFeedResolverMetadata` (Backoffice UI hints) and `IProductFeedPreloadableResolver` (zero-N+1 run-level batch preloading). Auto-discovered via [Extension Manager](extension-manager.md) and deduplicated case-insensitively by `Alias` in `IProductFeedResolverRegistry` (`GetResolvers()`, `GetResolver(alias)`).

| Interface | Members |
| --- | --- |
| `IProductFeedValueResolver` | `string Alias`, `string Description`, `Task<string?> ResolveAsync(ProductFeedResolverContext context, IReadOnlyDictionary<string, string> args, CancellationToken ct = default)` |
| `IProductFeedResolverMetadata` | `DisplayName`, `HelpText?`, `SupportsArgs`, `ArgsHelpText?`, `ArgsExampleJson?` |
| `IProductFeedPreloadableResolver` *(extends `IProductFeedValueResolver`)* | `Task PreloadAsync(ProductFeedRunContext runContext, IReadOnlyCollection<IReadOnlyDictionary<string, string>> configuredArgSets, CancellationToken ct = default)` |

## Minimal & Preloadable Examples

Never hit a DB or external API inside `ResolveAsync` (runs once per emitted variant). Implement `IProductFeedPreloadableResolver` to load once per run into `runContext.SetState(key, value)` and read in `O(1)`:

```csharp
// Simple ExtendedData resolver (always unwrap JsonElement first)
public class SustainabilityTierResolver : IProductFeedValueResolver
{
    public string Alias => "sustainability-tier";
    public string Description => "Returns sustainability rating from ExtendedData.";

    public Task<string?> ResolveAsync(ProductFeedResolverContext ctx, IReadOnlyDictionary<string, string> args, CancellationToken ct = default)
    {
        var rating = ctx.ProductRoot.ExtendedData.GetValueOrDefault("SustainabilityTier")?.UnwrapJsonElement()?.ToString();
        return Task.FromResult(string.IsNullOrWhiteSpace(rating) ? null : rating.Trim());
    }
}

// Batch-preloaded resolver with Backoffice metadata (inject Merchello's built-in IReviewService
// or preload approved ProductReviews once per feed run for native/external review providers)
public class ReviewRatingResolver(IReviewStatsRepository reviews) : IProductFeedPreloadableResolver, IProductFeedResolverMetadata
{
    private const string StateKey = "custom:review-ratings";
    public string Alias => "review-rating";
    public string Description => "Emits average review rating (e.g. 4.8).";
    public string DisplayName => "Average Review Rating";
    public string? HelpText => "Preloads approved review averages once per feed run (great for OpenAI product_review_rating).";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'minReviews' (minimum approved reviews required, default 1).";
    public string? ArgsExampleJson => """{"minReviews": "3"}""";

    public async Task PreloadAsync(ProductFeedRunContext runContext, IReadOnlyCollection<IReadOnlyDictionary<string, string>> argSets, CancellationToken ct = default)
        => runContext.SetState(StateKey, await reviews.GetAllProductAveragesAsync(ct));

    public Task<string?> ResolveAsync(ProductFeedResolverContext ctx, IReadOnlyDictionary<string, string> args, CancellationToken ct = default)
    {
        var map = ctx.RunContext?.GetState<Dictionary<Guid, (decimal Avg, int Count)>>(StateKey);
        if (map is null || !map.TryGetValue(ctx.ProductRoot.Id, out var stat)) return Task.FromResult<string?>(null);
        var min = args.TryGetValue("minReviews", out var raw) && int.TryParse(raw, out var n) ? n : 1;
        return Task.FromResult<string?>(stat.Count >= min ? $"{stat.Avg:0.0}" : null);
    }
}
```

## `ProductFeedResolverContext` & Value Conventions

| Property | Key Data |
| --- | --- |
| `Product` | `Sku`, `Price`, `OnSale`, `PreviousPrice`, `CostOfGoods`, `CanPurchase`, `AvailableForPurchase`, `Gtin`, `HsCode`, `DateCreated`, `ProductWarehouses` (stock + `ReorderPoint`), `PackageConfigurations`, `Filters` (`ParentGroup`), `VariantOptionsKey`, `ShoppingFeed*` |
| `ProductRoot` | `RootName`, `Description`, `TaxGroup`, `ProductType`, `Collections`, `RootImages`, `Products`, `ProductOptions`, `ProductRootWarehouses` (`Warehouse` & `Supplier`), `DefaultPackageConfigurations`, `ExtendedData`, `ElementPropertyData` |
| `Feed` | `Name`, `Slug`, `Channel`, `Format`, `CountryCode`, `CurrencyCode`, `LanguageCode`, `IncludeTaxInPrice` |
| `Price` | The price in the feed after Markets and price lists: `UnitPrice` and `CompareAtPrice` (feed currency), `UnitPriceInStoreCurrency`, `NetUnitPriceInStoreCurrency` (without tax, to compare with `CostOfGoods`), `PricesIncludeTax`, `PriceListId`, `IsOnSale`. Use it instead of `Product.Price`. Null outside a feed run. |
| `RunContext` | `Options`, `ConversionRate`, `LowStockThreshold`, `GeneratedAtUtc`, `GetState<T>` / `SetState<T>` |

- **Missing values:** return `null`/whitespace so the generator omits the tag/field.
- **Booleans / Prices:** lowercase `"true"`/`"false"` (native JSON booleans in OpenAI); prices `"<amount> <ISO currency>"` (`"19.99 GBP"`).
- **Repeatable / Nested:** newline-delimited `"\n"` (`product_highlight`, `product_detail`); `product_detail` lines use `Section:Attribute:Value` → `<g:section_name>`, `<g:attribute_name>`, `<g:attribute_value>`.
- **OpenAI plain text:** never return HTML for OpenAI text/description fields.
- **EF Core safety:** avoid `Task.WhenAll` over DB calls inside `PreloadAsync` (`EFCoreScope` `AsyncLocal`).

## Built-In Resolvers (18)

| Alias | Preloaded | Behavior & Key Args |
| --- | --- | --- |
| `best-sellers` | Yes | Flags top-selling variants from recent non-cancelled line items. Args: `days` (`30`), `metric` (`units`\|`revenue`), `topPercent` (`20`), `topCount`, `tiered` (`true` → `top_10`/`top_25`/`standard`/`no_sales`), `label` (`best_seller`), `otherLabel` |
| `sales-rank` | Yes | Rolling-window `units` (default), `rank`, or `revenue` (store currency); shares snapshot with `best-sellers`. Args: `days` (`30`), `mode` (`units`\|`rank`\|`revenue`), `metric`, `zeroValue` |
| `margin-tier` | No | Gross margin `(Price - COGS) / Price` with the price without tax → `high_margin`/`medium_margin`/`low_margin` or `percent`. Args: `mode` (`tier`\|`percent`), `highMin` (`50`), `mediumMin` (`25`), `highLabel`, `mediumLabel`, `lowLabel` |
| `price-tier` | No | Feed-currency price buckets. Args: `lowMax` (`25`), `midMax` (`100`), `lowLabel` (`budget`), `midLabel` (`mid_range`), `highLabel` (`premium`) |
| `discount-percent` | No | Sale % off (`PreviousPrice` → `Price`). Args: `mode` (`percent` `25%` \| `number` `25` \| `bucket` `25_to_50_off`), `minPercent` |
| `stock-level` | No | Uses warehouse `ReorderPoint` (fallback store `LowStockThreshold`) → `in_stock`/`low_stock`/`out_of_stock` or sellable count (`mode: "quantity"`). Args: `mode`, `lowThreshold` |
| `stock-status` | No | `"in_stock"` or `"out_of_stock"` honoring purchasability and target-country warehouse scope |
| `on-sale` | No | `"true"`/`"false"` (or custom `trueValue`/`falseValue`) when sale active |
| `new-arrival` | No | Tags recently created variants. Args: `days` (`30`), `label` (`new_arrival`), `otherLabel` |
| `product-highlights` | No | Newline bullets from `ExtendedData`/`ElementPropertyData` (`key`) or auto-extracted from brand/material/color/size/type/filters. Args: `key`, `max` (`6`), `min` (`2`) |
| `extended-data` | No | Reads `ProductRoot.ExtendedData` (`.UnwrapJsonElement()`) or `ElementPropertyData` (with TipTap extraction). Args: `key` *(required)*, `stripHtml` (`true`), `fallback` |
| `product-filter` | No | Filter values for a group or all groups. Args: `group`, `separator` (`", "`), `firstOnly` (`false`) |
| `variant-option` | No | Selected option value by name/alias (`Color`, `Size`). Args: `option` *(required)* |
| `shipping-weight` | No | Total package weight converted from kg (`kg`/`g`/`lb`/`oz`). Args: `unit` (defaults to feed `WeightUnit`), `includeUnit` (`true`) |
| `collections` | No | Joins `ProductRoot.Collections` alphabetically. Args: `separator` (`", "`), `max`, `firstOnly` (`false`) |
| `product-type` | No | `ProductRoot.ProductType?.Name` |
| `supplier` | No | Highest-priority target-country warehouse supplier name |
| `native-commerce` | Yes | Preloads UCP capability check once; returns `"true"` if enabled else `null` |

## Reference

- [IProductFeedValueResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/Interfaces/IProductFeedValueResolver.cs) · [IProductFeedPreloadableResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/Interfaces/IProductFeedPreloadableResolver.cs) · [ProductFeedResolverContext.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Models/ProductFeedResolverContext.cs) · [Product Feeds Overview](../product-feeds/product-feeds-overview.md) · [Extension Manager](extension-manager.md)
