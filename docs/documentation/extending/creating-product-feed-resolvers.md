---
description: Implement IProductFeedValueResolver to populate custom labels and attributes in Google Shopping XML product feeds.
---

# Creating Product Feed Value Resolvers

Product feed value resolvers compute per-product values at feed generation time for Google Shopping XML feeds (and other exports). Resolvers can populate both **custom labels** (`g:custom_label_0`–`g:custom_label_4`) and **custom fields** (`<g:{attribute}>`).

## Contracts

Implement `IProductFeedValueResolver`, and optionally `IProductFeedResolverMetadata` for richer backoffice UI display. Any implementing class in a referenced assembly is auto-discovered by `ExtensionManager`.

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
```

## Minimal Example

```csharp
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Shared.Extensions;

public class BrandResolver : IProductFeedValueResolver
{
    public string Alias => "brand";
    public string Description => "Returns the product's brand name.";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        // ExtendedData values may be JsonElement after deserialization.
        var brand = context.ProductRoot.ExtendedData
            .GetValueOrDefault("Brand")?.UnwrapJsonElement()?.ToString();

        return Task.FromResult(brand);
    }
}
```

## Backoffice Metadata & Arguments

Implement `IProductFeedResolverMetadata` to expose a friendly name, help text, and JSON argument hints in the feed editor:

```csharp
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

public class PriceFormatResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "formatted-price";
    public string Description => "Returns the product price with a currency code.";
    public string DisplayName => "Formatted Price";
    public string? HelpText => "Formats the variant price with an optional currency override.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Specify 'currency' to override the feed's default currency code.";
    public string? ArgsExampleJson => """{"currency": "USD"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var currency = args.GetValueOrDefault("currency", context.Feed.CurrencyCode);
        return Task.FromResult<string?>($"{context.Product.Price:F2} {currency}");
    }
}
```

## Resolver Context

`ProductFeedResolverContext` passes three objects to `ResolveAsync`:

| Property | Type | Key Data Available |
|---|---|---|
| `Product` | `Product` | Variant `Sku`, `Price`, `OnSale`, `PreviousPrice`, `CanPurchase`, `AvailableForPurchase`, `Gtin`, `HsCode`, `ProductWarehouses` (stock), `PackageConfigurations` (weight/dimensions), `VariantOptionsKey`, `ShoppingFeed*` overrides |
| `ProductRoot` | `ProductRoot` | `RootName`, `Description`, `TaxGroup`, `ProductType`, `Collections`, `RootImages`, `Products` (all variants), `ProductOptions`, `ProductRootWarehouses`, `DefaultPackageConfigurations`, `ExtendedData` |
| `Feed` | `ProductFeed` | `Name`, `Slug`, `CountryCode`, `CurrencyCode`, `LanguageCode`, `IncludeTaxInPrice`, serialized filter/label/field configs |

## Google Shopping Value Conventions

Resolvers return plain strings placed directly inside `<g:{attribute}>` elements:

- **Booleans:** `"true"` / `"false"` (lowercase, not `"True"` or `"1"`).
- **Availability (`g:availability`):** `"in_stock"`, `"out_of_stock"`, `"preorder"`, or `"backorder"`.
- **Prices (`g:price`, `g:sale_price`):** `"<amount> <ISO currency>"` (e.g., `"19.99 GBP"`).
- **Condition (`g:condition`):** `"new"`, `"refurbished"`, or `"used"`.
- **Identifiers (`g:gtin`, `g:mpn`, `g:brand`):** Plain string with no markup.
- **Missing values:** Return `null` so the generator omits the tag rather than emitting an empty element.

## Built-in Resolvers

| Resolver | Alias | Behavior | Source |
|---|---|---|---|
| On Sale | `on-sale` | `"true"` when `OnSale && PreviousPrice > Price`, else `"false"` | [ProductFeedOnSaleResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedOnSaleResolver.cs) |
| Stock Status | `stock-status` | `"in_stock"` or `"out_of_stock"` from purchasability & tracked warehouse stock | [ProductFeedStockStatusResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedStockStatusResolver.cs) |
| Product Type | `product-type` | Merchello `ProductRoot.ProductType?.Name` | [ProductFeedProductTypeResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedProductTypeResolver.cs) |
| Collections | `collections` | Alphabetical comma-separated `ProductRoot.Collections` names (`null` if empty) | [ProductFeedCollectionsResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedCollectionsResolver.cs) |
| Supplier | `supplier` | Highest-priority warehouse supplier name from `ProductRootWarehouses` | [ProductFeedSupplierResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedSupplierResolver.cs) |
| Native Commerce | `native-commerce` | `"true"` when the UCP protocol adapter is enabled (enables Google's Buy button on AI surfaces), else `null` | [ProductFeedNativeCommerceResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedNativeCommerceResolver.cs) |

## Registry & Best Practices

Discovered resolvers are cached and deduplicated case-insensitively by `Alias` in `IProductFeedResolverRegistry` (`GetResolvers()`, `GetResolver(string alias)`), which feeds both `GoogleProductFeedGenerator` and the backoffice selector UI.

- **Keep resolvers fast:** `ResolveAsync` runs per product per feed generation (potentially thousands of calls). Avoid per-product database queries; derive values from the pre-loaded `context` or pre-cached lookups.
- **Return `null` when unknown:** The feed generator safely skips `null` outputs.
- **Unique aliases:** Duplicate aliases (case-insensitive) are collapsed to the first discovered instance.
- **Constructor injection only:** `ExtensionManager` instantiates resolvers via `ActivatorUtilities.CreateInstance`. See [Extension Manager](extension-manager.md).
- **Avoid `Task.WhenAll` with DB calls:** Umbraco's `EFCoreScope` relies on `AsyncLocal` ambient state that breaks under concurrent DB operations.

Reference: [IProductFeedValueResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/Interfaces/IProductFeedValueResolver.cs), [ProductFeedResolverContext.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Models/ProductFeedResolverContext.cs), [Google Shopping Feeds](../product-feeds/product-feeds-overview.md).
