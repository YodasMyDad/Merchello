---
description: Implement IProductFeedValueResolver and IProductFeedPreloadableResolver to populate Google Shopping custom labels/attributes and OpenAI ads_metadata/custom attributes.
---

# Creating Product Feed Value Resolvers

Product feed value resolvers compute per-product values at feed generation time across **both Google Shopping XML feeds and OpenAI (ChatGPT Shopping) JSONL/JSON/CSV/TSV feeds**:

- **Custom Labels tab:** populates `g:custom_label_0`–`g:custom_label_4` in Google XML, and named keys inside OpenAI's `ads_metadata` JSON object (for example `best_seller`, `margin_tier`, `price_tier`).
- **Custom Fields tab:** populates `<g:{attribute}>` elements in Google XML (including repeatable elements and nested `<g:product_detail>` blocks) and standard or custom attributes in OpenAI feeds.

## Contracts

Implement `IProductFeedValueResolver`, and optionally `IProductFeedResolverMetadata` (for rich backoffice UI hints) and `IProductFeedPreloadableResolver` (for zero-N+1 run-level batch preloading). Any implementing class in a referenced assembly is auto-discovered by `ExtensionManager`.

```csharp
public interface IProductFeedValueResolver
{
    string Alias { get; }       // Unique, case-insensitive identifier used in feed config
    string Description { get; } // Brief summary

    Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default);
}

public interface IProductFeedResolverMetadata
{
    string DisplayName { get; }
    string? HelpText { get; }
    bool SupportsArgs { get; }
    string? ArgsHelpText { get; }
    string? ArgsExampleJson { get; }
}

public interface IProductFeedPreloadableResolver : IProductFeedValueResolver
{
    Task PreloadAsync(
        ProductFeedRunContext runContext,
        IReadOnlyCollection<IReadOnlyDictionary<string, string>> configuredArgSets,
        CancellationToken cancellationToken = default);
}
```

## Minimal Example

```csharp
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Shared.Extensions;

public class SustainabilityTierResolver : IProductFeedValueResolver
{
    public string Alias => "sustainability-tier";
    public string Description => "Returns the product's sustainability rating from ExtendedData.";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        // ExtendedData values deserialize as JsonElement — always unwrap first.
        var rating = context.ProductRoot.ExtendedData
            .GetValueOrDefault("SustainabilityTier")?.UnwrapJsonElement()?.ToString();

        return Task.FromResult(string.IsNullOrWhiteSpace(rating) ? null : rating.Trim());
    }
}
```

## Batch Preloading for Database/API Lookups (`IProductFeedPreloadableResolver`)

Never query a database or external HTTP service inside `ResolveAsync` — it runs once per emitted variant (potentially tens of thousands of times per feed rebuild). Instead, implement `IProductFeedPreloadableResolver` to load data **once per feed run** and stash the lookup dictionary in `runContext.SetState(key, value)`:

```csharp
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

public class ReviewRatingResolver(IReviewStatsRepository reviews)
    : IProductFeedPreloadableResolver, IProductFeedResolverMetadata
{
    private const string StateKey = "custom:review-ratings";

    public string Alias => "review-rating";
    public string Description => "Emits average customer review rating (e.g. 4.8).";
    public string DisplayName => "Average Review Rating";
    public string? HelpText => "Preloads approved review averages once per feed run (great for OpenAI product_review_rating).";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'minReviews' (minimum approved reviews required to emit a score, default 1).";
    public string? ArgsExampleJson => """{"minReviews": "3"}""";

    public async Task PreloadAsync(
        ProductFeedRunContext runContext,
        IReadOnlyCollection<IReadOnlyDictionary<string, string>> configuredArgSets,
        CancellationToken cancellationToken = default)
    {
        var averages = await reviews.GetAllProductAveragesAsync(cancellationToken);
        runContext.SetState(StateKey, averages);
    }

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var averages = context.RunContext?.GetState<Dictionary<Guid, (decimal Avg, int Count)>>(StateKey);
        if (averages == null || !averages.TryGetValue(context.ProductRoot.Id, out var stat))
        {
            return Task.FromResult<string?>(null);
        }

        var minReviews = args.TryGetValue("minReviews", out var raw) && int.TryParse(raw, out var n) ? n : 1;
        return Task.FromResult<string?>(stat.Count >= minReviews ? $"{stat.Avg:0.0}" : null);
    }
}
```

## Resolver Context

`ProductFeedResolverContext` provides four properties to `ResolveAsync`:

| Property | Type | Key Data Available |
| --- | --- | --- |
| `Product` | `Product` | Variant `Sku`, `Price`, `OnSale`, `PreviousPrice`, `CostOfGoods`, `CanPurchase`, `AvailableForPurchase`, `Gtin`, `HsCode`, `DateCreated`, `ProductWarehouses` (stock + `ReorderPoint`), `PackageConfigurations` (weight/dimensions), `Filters` (with `ParentGroup`), `VariantOptionsKey`, `ShoppingFeed*` overrides |
| `ProductRoot` | `ProductRoot` | `RootName`, `Description`, `TaxGroup`, `ProductType`, `Collections`, `RootImages`, `Products` (all variants), `ProductOptions`, `ProductRootWarehouses` (with `Warehouse` & `Supplier`), `DefaultPackageConfigurations`, `ExtendedData`, `ElementPropertyData` |
| `Feed` | `ProductFeed` | `Name`, `Slug`, `Channel`, `Format`, `CountryCode`, `CurrencyCode`, `LanguageCode`, `IncludeTaxInPrice` |
| `RunContext` | `ProductFeedRunContext?` | Per-run `Options`, `ConversionRate`, `LowStockThreshold`, `GeneratedAtUtc`, and `GetState<T>` / `SetState<T>` shared cache |

## Value Conventions (Google & OpenAI)

- **Missing values:** Return `null` (or whitespace) so the generator cleanly omits the field/tag instead of writing `"null"` or `"N/A"`.
- **Booleans:** `"true"` / `"false"` (lowercase). In OpenAI JSONL/JSON, known boolean fields are emitted as native JSON booleans.
- **Prices:** `"<amount> <ISO currency>"` (e.g. `"19.99 GBP"`).
- **Repeatable attributes** (e.g. Google `product_highlight` or `product_detail`): Return newline-delimited lines (`"\n"`). For Google `product_detail`, format each line as `Section:Attribute:Value` to emit nested `<g:section_name>`, `<g:attribute_name>`, and `<g:attribute_value>` tags.
- **OpenAI plain text:** Never return HTML for OpenAI `description` or text fields; OpenAI strictly requires plain text.

## Built-in Resolvers (18 Out of the Box)

| Resolver | Alias | Preloaded | Behavior & Key Args |
| --- | --- | --- | --- |
| Best Sellers | `best-sellers` | Yes | Flags top-selling variants from recent non-cancelled order line items. Args: `days` (`30`), `metric` (`units`\|`revenue`), `topPercent` (`20`), `topCount`, `tiered` (`true` → `top_10`/`top_25`/`standard`/`no_sales`), `label` (`best_seller`), `otherLabel` |
| Sales Rank / Volume | `sales-rank` | Yes | Outputs rolling-window `units` (default), `rank` (by `units` or `revenue`), or `revenue` (store currency). Shares the per-run sales snapshot with `best-sellers`. Args: `days` (`30`), `mode` (`units`\|`rank`\|`revenue`), `metric` (`units`\|`revenue`), `zeroValue` |
| Margin Tier | `margin-tier` | No | Classifies gross margin `(Price - COGS) / Price` into `high_margin` / `medium_margin` / `low_margin` (or exact `percent`). Args: `mode` (`tier`\|`percent`), `highMin` (`50`), `mediumMin` (`25`), `highLabel`, `mediumLabel`, `lowLabel` |
| Price Tier | `price-tier` | No | Segments feed-currency price into buckets. Args: `lowMax` (`25`), `midMax` (`100`), `lowLabel` (`budget`), `midLabel` (`mid_range`), `highLabel` (`premium`) |
| Discount Percentage | `discount-percent` | No | Computes active sale % off (`PreviousPrice` → `Price`). Args: `mode` (`percent` e.g. `25%`, `number` e.g. `25`, `bucket` e.g. `25_to_50_off`), `minPercent` |
| Stock Level | `stock-level` | No | Classifies tracked stock using warehouse `ReorderPoint` (falling back to store `LowStockThreshold`) as `in_stock` / `low_stock` / `out_of_stock`, or emits numeric sellable stock (`mode: "quantity"`). Args: `mode` (`tier`\|`quantity`), `lowThreshold` |
| Stock Status | `stock-status` | No | Returns `"in_stock"` or `"out_of_stock"` honoring purchasability and target-country warehouse scope |
| On Sale | `on-sale` | No | Returns `"true"` / `"false"` (or custom `trueValue` / `falseValue`) when a valid sale is active |
| New Arrival | `new-arrival` | No | Tags recently created variants within a rolling day window. Args: `days` (`30`), `label` (`new_arrival`), `otherLabel` |
| Product Highlights | `product-highlights` | No | Builds newline-delimited bullet points from `ExtendedData`/`ElementPropertyData` (`key`) or auto-extracts from brand, material, color, size, type, and filters. Args: `key`, `max` (`6`), `min` (`2`) |
| Extended Data / Element Property | `extended-data` | No | Reads a named key from `ProductRoot.ExtendedData` (safely unwrapped via `.UnwrapJsonElement()`) or Umbraco `ElementPropertyData` (with TipTap markup extraction). Args: `key` *(required)*, `stripHtml` (`true`), `fallback` |
| Product Filter Value | `product-filter` | No | Extracts product filter values for a specific filter group (or all groups). Args: `group`, `separator` (`", "`), `firstOnly` (`false`) |
| Variant Option Value | `variant-option` | No | Extracts a variant's selected option value by option name/alias (e.g. `Color`, `Size`, `Material`). Args: `option` *(required)* |
| Shipping Weight | `shipping-weight` | No | Formats total package weight converted from kg into `"kg"`, `"g"`, `"lb"`, or `"oz"`. Args: `unit` (defaults to feed `WeightUnit`), `includeUnit` (`true`) |
| Collections | `collections` | No | Joins `ProductRoot.Collections` names alphabetically. Args: `separator` (`", "`), `max`, `firstOnly` (`false`) |
| Product Type | `product-type` | No | Returns `ProductRoot.ProductType?.Name` |
| Supplier | `supplier` | No | Returns highest-priority target-country warehouse supplier name |
| Native Commerce | `native-commerce` | Yes | Preloads UCP capability check once per run; returns `"true"` when UCP is enabled, else `null` |

## Registry & Best Practices

Discovered resolvers are cached per DI scope and deduplicated case-insensitively by `Alias` in `IProductFeedResolverRegistry` (`GetResolvers()`, `GetResolver(string alias)`), feeding both feed generators and the backoffice UI.

- **Preload expensive lookups:** Implement `IProductFeedPreloadableResolver` for any DB or remote lookup; store the result in `ProductFeedRunContext.SetState(...)` so both `best-sellers` and custom resolvers run in `O(1)` per product.
- **Unwrap `ExtendedData`:** Always call `.UnwrapJsonElement()` before converting or stringifying `ExtendedData` values.
- **Constructor injection only:** `ExtensionManager` instantiates resolvers via `ActivatorUtilities.CreateInstance`. See [Extension Manager](extension-manager.md).
- **Avoid `Task.WhenAll` with DB calls:** Umbraco's `EFCoreScope` relies on `AsyncLocal` ambient state that breaks under concurrent DB operations.

Reference: [IProductFeedValueResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/Interfaces/IProductFeedValueResolver.cs), [IProductFeedPreloadableResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/Interfaces/IProductFeedPreloadableResolver.cs), [ProductFeedResolverContext.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Models/ProductFeedResolverContext.cs), [Product Feeds Overview](../product-feeds/product-feeds-overview.md).
