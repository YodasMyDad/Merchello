---
description: Configure and serve cached Google Merchant Center XML product and promotions feeds with custom value resolvers.
---

# Product Feeds (Google Shopping)

Merchello generates Google Merchant Center XML product and promotions feeds from backoffice-configured feed definitions (**Settings > Product Feeds**). Snapshots are cached in the database, refreshed automatically on a schedule, and served at public XML URLs.

Core generators live in [`GoogleProductFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/GoogleProductFeedGenerator.cs) and [`GooglePromotionFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/GooglePromotionFeedGenerator.cs).

## Public Feed URLs

Served by [`ProductFeedsPublicController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ProductFeedsPublicController.cs) under the Storefront API:

| URL | Response | Description |
| --- | --- | --- |
| `GET /api/merchello/feeds/{slug}.xml` | `application/xml` (`404` if missing/disabled) | Main Google Shopping product feed |
| `GET /api/merchello/feeds/{slug}/promotions.xml` | `application/xml` (`404` if missing/disabled) | Google Merchant Promotions feed |
| `GET /api/merchello/feeds/auto-discount/active` | `200 JSON` or `204 No Content` | Active Google Auto Discount payload for current request |

Submit `https://your-site.com/api/merchello/feeds/{slug}.xml` (and optionally `.../promotions.xml`) to Google Merchant Center. You can configure multiple feeds per country, currency, language, or product subset (e.g. `us-shopping`, `gb-shopping`, `de-shopping`).

## Feed Properties & Filtering

Defined on [`ProductFeed.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Models/ProductFeed.cs):

| Property | Default | Description |
| --- | --- | --- |
| `Name` | `""` | Backoffice display name |
| `Slug` | `""` | URL-safe identifier used in public feed URLs |
| `CountryCode` | `"US"` | Target country (ISO 3166-1 alpha-2) |
| `CurrencyCode` | `"USD"` | Target currency (converted from store currency via `IExchangeRateCache`) |
| `LanguageCode` | `"en"` | Target language |
| `IncludeTaxInPrice` | `null` | Tax-inclusive price override; when `null`, auto-detects (`false` for `US`/`CA`, `true` for all other countries) |
| `IsEnabled` | `true` | Enables public serving and scheduled refresh |

Each feed supports filtering via `ProductFeedFilterConfig` (product types, collections, and product filter value groups), per-variant opt-out via `Product.RemoveFromFeed`, up to 5 custom labels (`custom_label_0`–`4`), and allow-listed custom Google attributes (e.g. `material`, `color`, `gender`, `age_group`, `native_commerce`).

## Promotions Feed & Google Auto Discount

- **Promotions feed (`/{slug}/promotions.xml`)** — emits Google Merchant Promotions from two sources: active Merchello `Discount` records flagged with `ShowInFeed = true`, and explicit feed-level `ManualPromotions`.
- **Google Auto Discount** — configured per feed (`AutoDiscountConfigJson`) to emit `g:cost_of_goods_sold` and `g:auto_pricing_min_price` in the **product feed** (when `CostOfGoods > 0` and `Price > 0`). Inbound `pv2` JWT tokens are verified by `GoogleAutoDiscountMiddleware` against the configured public key URL. See [Google Auto Discount](../advanced/google-auto-discount.md).

## Configuration & Automatic Refresh

[`ProductFeedRefreshJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedRefreshJob.cs) rebuilds enabled feeds periodically (2-minute startup delay; minimum interval 1 hour). Configure in `appsettings.json` (binds to [`ProductFeedSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/ProductFeedSettings.cs)):

```json
{
  "Merchello": {
    "ProductFeeds": {
      "AutoRefreshEnabled": true,
      "RefreshIntervalHours": 3,
      "GoogleAutoDiscountPublicKeyUrl": "https://www.gstatic.com/shopping/merchant/auto_discount/signing_key.json"
    }
  }
}
```

## Custom Field Resolvers

Custom labels and custom attributes can be populated by pluggable `IProductFeedValueResolver` implementations discovered via `ExtensionManager`. Each resolver receives a [`ProductFeedResolverContext`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Models/ProductFeedResolverContext.cs) (`Product`, `ProductRoot`, `Feed`) plus optional `args` dictionary.

Six built-in resolvers ship out of the box: `ProductFeedCollectionsResolver`, `ProductFeedNativeCommerceResolver`, `ProductFeedOnSaleResolver`, `ProductFeedProductTypeResolver`, `ProductFeedStockStatusResolver`, and `ProductFeedSupplierResolver`. See [Creating Product Feed Value Resolvers](../extending/creating-product-feed-resolvers.md) for authoring custom resolvers.

## Backoffice API

All endpoints live under `/umbraco/api/v1` on [`ProductFeedsApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ProductFeedsApiController.cs):

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/product-feeds` | List feeds |
| `GET` | `/umbraco/api/v1/product-feeds/{id}` | Get feed detail |
| `POST` | `/umbraco/api/v1/product-feeds` | Create feed |
| `PUT` | `/umbraco/api/v1/product-feeds/{id}` | Update feed |
| `DELETE` | `/umbraco/api/v1/product-feeds/{id}` | Delete feed |
| `POST` | `/umbraco/api/v1/product-feeds/{id}/rebuild` | Force immediate XML rebuild |
| `GET` | `/umbraco/api/v1/product-feeds/{id}/preview` | Preview generated items |
| `POST` | `/umbraco/api/v1/product-feeds/{id}/validate` | Validate feed output against Google rules |
| `GET` | `/umbraco/api/v1/product-feeds/resolvers` | List registered value resolvers |

## Related Topics

- [Products Overview](../products/products-overview.md)
- [Google Auto Discount](../advanced/google-auto-discount.md)
- [Creating Product Feed Value Resolvers](../extending/creating-product-feed-resolvers.md)
- [Background Jobs](../background-jobs/background-jobs.md)
