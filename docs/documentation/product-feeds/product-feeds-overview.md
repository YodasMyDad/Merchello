---
description: Configure, validate, and serve cached Google Shopping (XML + Promotions) and OpenAI ChatGPT Shopping (JSONL, JSON, CSV, TSV, Gzip) product feeds with rich options and 18 built-in value resolvers.
---

# Product Feeds (Google Shopping & OpenAI)

Merchello generates multi-channel commerce feeds out of the box from backoffice-configured definitions (**Merchello > Product Feed**):

- **Google Shopping (`google-shopping`):** RSS 2.0 XML product feeds (`{slug}.xml`), Google Merchant Promotions XML feeds (`{slug}/promotions.xml`), and Google Automatic Discounts (PV2).
- **OpenAI / ChatGPT Shopping (`openai`):** OpenAI Agentic Commerce feeds in **JSON Lines (`.jsonl`, recommended)**, **JSON array (`.json`)**, **CSV (`.csv`)**, and **TSV (`.tsv`)** — plus `.gz` compressed archives ready for SFTP or bulk ingestion.

Snapshots are streamed in keyset-paged batches to disk artifacts (with inline DB fallback for feeds up to 1 MB), refreshed automatically on a schedule, and served at public URLs with automatic fallback to the last successful snapshot if a rebuild fails.

Core generators live in [`GoogleProductFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/GoogleProductFeedGenerator.cs), [`GooglePromotionFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/GooglePromotionFeedGenerator.cs), [`OpenAiProductFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/OpenAiProductFeedGenerator.cs), and the shared batch pipeline [`ProductFeedCatalogPipeline.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedCatalogPipeline.cs).

## Public Feed URLs

Served by [`ProductFeedsPublicController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ProductFeedsPublicController.cs) under the Storefront API:

| URL | Response | Description |
| --- | --- | --- |
| `GET /api/merchello/feeds/{slug}.xml` | `application/xml; charset=utf-8` | Google Shopping XML product feed (`404` if missing, disabled, or format mismatch) |
| `GET /api/merchello/feeds/{slug}/promotions.xml` | `application/xml; charset=utf-8` | Google Merchant Promotions XML feed (Google channel only) |
| `GET /api/merchello/feeds/{slug}.jsonl` | `application/x-ndjson; charset=utf-8` | OpenAI JSON Lines product feed (recommended by OpenAI) |
| `GET /api/merchello/feeds/{slug}.json` | `application/json; charset=utf-8` | OpenAI JSON array product feed |
| `GET /api/merchello/feeds/{slug}.csv` | `text/csv; charset=utf-8` | OpenAI RFC 4180 CSV product feed |
| `GET /api/merchello/feeds/{slug}.tsv` | `text/tab-separated-values; charset=utf-8` | OpenAI TSV product feed |
| `GET /api/merchello/feeds/{slug}.{format}.gz` | `application/gzip` | Gzip-compressed archive for any configured format (`xml`, `jsonl`, `json`, `csv`, `tsv`) |
| `GET /api/merchello/feeds/auto-discount/active` | `200 JSON` or `204 No Content` | Active Google Auto Discount payload for the current storefront session |

You can configure as many feeds as needed per channel, country, currency, language, format, or catalog subset (for example: `google-us-xml`, `google-uk-xml`, `openai-us-jsonl`, `openai-eu-csv`).

## Core Feed Properties

Defined on [`ProductFeed.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Models/ProductFeed.cs):

| Property | Default | Description |
| --- | --- | --- |
| `Name` | `""` | Backoffice display name |
| `Slug` | `""` | URL-safe slug (prefixed with an 8-character random token on creation to avoid predictable public URLs) |
| `Channel` | `"google-shopping"` | Target channel: `"google-shopping"` or `"openai"` |
| `Format` | `"xml"` | Output format: `"xml"` (Google) or `"jsonl"`, `"json"`, `"csv"`, `"tsv"` (OpenAI) |
| `CountryCode` | `"US"` | Primary target country (ISO 3166-1 alpha-2) |
| `CurrencyCode` | `"USD"` | Target currency (converted from store currency via `IExchangeRateCache`) |
| `LanguageCode` | `"en"` | Target language (ISO 639-1) |
| `IncludeTaxInPrice` | `null` | Tax-inclusive price override; when `null`, auto-detects (`false` for `US`/`CA`, `true` for all other countries) |
| `IsEnabled` | `true` | Enables public serving and scheduled refresh |

## Selection & Eligibility Filtering

Each feed stores a `ProductFeedFilterConfig` (configured on the **Selection** tab) controlling which products are emitted:

- **Catalog taxonomy:** `ProductTypeIds` (OR), `CollectionIds` (OR), and `FilterValueGroups` (OR within each group, AND across groups).
- **Warehouse restriction:** `WarehouseIds` — include only products assigned to at least one of the selected warehouses.
- **Eligibility & price rules:**
  - `ExcludeOutOfStock` — skip variants with zero sellable stock (scoped to `CountryCode` when `ScopeStockToTargetCountry = true`).
  - `ExcludeDigitalProducts` — exclude digital/downloadable products.
  - `ExcludeHiddenFromSearch` — exclude products with `HideFromSearch = true`.
  - `OnlyOnSale` — emit only variants with a valid active sale (`OnSale && PreviousPrice > Price`).
  - `MinPrice` / `MaxPrice` — inclusive store-currency price range filter.
- **Per-variant opt-out:** `Product.RemoveFromFeed = true` always excludes a variant while preserving `item_group_id` / `group_id` on remaining siblings of multi-variant roots.

## Configurable Feed Options

Every feed carries rich channel-shared and channel-specific options (`ProductFeedOptions` stored in `OptionsJson`):

### Shared Product, Pricing & Shipping Options

| Option | Default | Description |
| --- | --- | --- |
| `ProductIdSource` | `"productId"` | Emit Merchello variant GUID (`"productId"`) or variant SKU (`"sku"`, with GUID fallback) as `g:id` / `item_id` |
| `MpnSource` | `"supplierSku"` | Populate `mpn` from `"supplierSku"`, `"sku"`, `"supplierSkuOrSku"`, or `"none"` |
| `TitleFormat` | `"rootAndVariant"` | Fallback title when `ShoppingFeedTitle` is blank: `"rootAndVariant"`, `"rootOnly"`, or `"variantOnly"` |
| `TitlePrefix` / `TitleSuffix` | `null` | Optional text prepended/appended to every emitted title |
| `DefaultBrand` / `FallbackBrandToStoreName` | `null` / `true` | Fallback brand hierarchy: Variant → Root → Default Brand → Supplier → Store Name |
| `DefaultCondition` | `"new"` | Fallback condition (`"new"`, `"refurbished"`, `"used"`) |
| `DefaultProductCategory` | `null` | Fallback category taxonomy when `ProductRoot.GoogleShoppingFeedCategory` is blank |
| `StripHtmlFromDescription` | `true` | Unwraps TipTap JSON and strips HTML to clean plain text (recommended for Google; **always enforced** for OpenAI) |
| `TruncateLongFields` | `true` | Truncates titles at 150 chars and descriptions at 5,000 chars on word boundaries |
| `IncludeSalePrice` | `true` | Swaps regular price to `PreviousPrice` and emits `sale_price` when on sale |
| `IncludeAdditionalImages` / `MaxAdditionalImages` | `true` / `10` | Emit up to 0–10 gallery images (batch-preloaded via `IProductFeedMediaUrlResolver.PreloadMediaUrls`) |
| `ScopeStockToTargetCountry` | `true` | Compute stock availability & quantity only from warehouses serving the feed's `CountryCode` |
| `IncludeInventoryQuantity` | `true` | Emit numeric sellable stock (`inventory_quantity` in OpenAI) for tracked items |
| `IncludeShippingRates` / `IncludeTaxInShipping` | `false` (`true` for new OpenAI) / `null` | Calculate eligible flat-rate shipping costs via `IShippingCostResolver` and shipping tax via `ITaxProviderManager.GetShippingTaxConfigurationAsync` (honoring `Product.ShippingRestrictionMode`) |
| `IncludeShippingLabel` | `true` | Emit `g:shipping_label` from the highest-priority eligible shipping option (`AllowExternalCarrierShipping = false` blocks live-rate carriers) |
| `IncludeShippingWeight` / `WeightUnit` | `true` / `"kg"` | Convert package weight from stored kg to `"kg"`, `"g"`, `"lb"`, or `"oz"` |
| `IncludeDimensions` / `DimensionUnit` | `true` / `"cm"` | Convert package dimensions from stored cm to `"cm"`, `"in"`, `"mm"`, `"m"`, or `"ft"` |
| `DefaultMinHandlingDays` / `DefaultMaxHandlingDays` | `null` | Default carrier handoff handling window |
| `HandlingCutoffTime` | `null` | Google 2026 spec daily same-day processing cutoff (e.g. `"14:00"` → `g:handling_cutoff_time`) |
| `UtmSource` / `UtmMedium` / `UtmCampaign` | `null` | Automatically appended to product URLs (`g:link` / `url`) |

### Google Shopping Options (`options.google`)

| Option | Default | Description |
| --- | --- | --- |
| `IncludeProductType` | `true` | Emits `<g:product_type>` from Merchello Product Type and primary Collection (e.g. `Apparel > Winter Coats`) |
| `IdentifierExistsMode` | `"auto"` | `"auto"` (emits `no` when both GTIN and Brand+MPN are missing), `"alwaysNo"`, or `"omit"` |
| `ReturnPolicyLabel` | `null` | Emits `<g:return_policy_label>` matching a Google Merchant Center return policy |
| `PromotionDestinations` | `["Shopping_ads", "Free_listings"]` | Destinations emitted as `<g:promotion_destination>` in the promotions XML feed |

Google product XML also emits spec-compliant `<g:product_width>` / `<g:product_height>`, `<g:shipping_weight>`, `<g:shipping_length>` / `<g:shipping_width>` / `<g:shipping_height>`, structured `<g:shipping>` blocks (country, service, price, min/max handling & transit days), nested `<g:product_detail>` (`section_name`, `attribute_name`, `attribute_value`), and repeatable `<g:product_highlight>` tags — while preventing duplicate single-value XML tags when custom fields override core attributes.

### OpenAI Commerce Options (`options.openAi`)

Implements the OpenAI 2026 Product Feed Specification (9 core required fields: `item_id`, `title`, `description`, `url`, `brand`, `seller_name`, `image_url`, `availability`, `price`; 2 required geo fields: `target_countries`, `store_country`; conditional multi-variant `group_id`, `listing_has_variations`, `variant_dict`; plus shipping, seller policies, returns, and `ads_metadata`):

| Option | Default | Description |
| --- | --- | --- |
| `IsEligibleSearch` | `true` | Emits `is_eligible_search` (organic ChatGPT Shopping discovery; required when Instant Checkout is enabled) |
| `IsEligibleCheckout` | `false` | Emits `is_eligible_checkout` (in-chat checkout; requires `is_eligible_search = true`, `seller_privacy_policy`, and `seller_tos`) |
| `IsAdsEligible` | `null` | Optional `is_ads_eligible` flag for ChatGPT Ads Manager (`true`, `false`, or omitted) |
| `TargetCountries` | `[CountryCode]` | ISO2 array emitted as `target_countries` (defaults to the feed's primary `CountryCode`) |
| `StoreCountry` | Store country | ISO2 code emitted as `store_country` (defaults to Store Settings country) |
| `SellerName` / `SellerUrl` | Store Settings | Overrides for `seller_name` and `seller_url` |
| `SellerPrivacyPolicyUrl` / `SellerTosUrl` | Store Policies | Overrides for `seller_privacy_policy` and `seller_tos` (automatically inherited from Store Settings Policies when blank) |
| `AcceptsReturns` / `ReturnDeadlineInDays` / `ReturnPolicyUrl` | `null` | Return policy fields (`accepts_returns`, `return_deadline_in_days`, `return_policy`) |
| `ShippingFormat` | `"both"` | Emit structured `shipping` (`country:region:service:price`), flat `shipping_price`, `"both"`, or `"none"` |
| `IncludeVariantDict` | `true` | Emit structured `variant_dict` JSON object of variant option pairs on multi-variant items |
| `IncludeAdsMetadata` | `true` | Serialize configured Custom Labels tab slots into OpenAI's `ads_metadata` JSON object |
| `AllowCustomAttributes` | `true` | Allow arbitrary merchant-defined attribute names beyond OpenAI's standard fields |

## Custom Labels, Ads Metadata & Custom Fields

- **Google Custom Labels (`custom_label_0`–`4`):** 5 slots configurable with static text or any value resolver.
- **OpenAI Ads Metadata (`ads_metadata`):** The same 5 slots map into OpenAI's `ads_metadata` JSON object (stringified JSON in CSV/TSV). Each slot accepts an optional custom **Metadata Key** (e.g. `best_seller`, `margin_tier`, `price_tier`, `stock_level`), defaulting to `custom_label_N` if left blank.
- **Custom Fields:**
  - **Google Shopping:** Over 50 allow-listed Merchant Center attributes (`product_highlight`, `product_detail`, `color`, `size`, `material`, `pattern`, `age_group`, `gender`, `shipping_label`, `native_commerce`, sustainability/energy labels, unit pricing, etc.). Repeatable attributes accept newline-delimited values or multi-value resolvers like `product-highlights`; `product_detail` lines formatted as `Section:Attribute:Value` emit proper nested XML children.
  - **OpenAI:** Over 38 standard OpenAI attributes (`material`, `color`, `size`, `age_group`, `gender`, `video_link`, `q_and_a`, `product_review_count`, `product_review_rating`, `warning`, `relationship_type`, etc.) plus arbitrary custom attribute keys when `AllowCustomAttributes = true`.

## Promotions Feed & Google Auto Discount

- **Promotions feed (`/{slug}/promotions.xml`, Google channel only):** Emits Google Merchant Promotions from active Merchello `Discount` records flagged with `ShowInFeed = true` and explicit feed-level `ManualPromotions`. Enforces Google's spec rules including `<g:generic_redemption_code>` for coupon offers, 183-day maximum effective duration (180-day default when `EndsAtUtc` is omitted), 60-character `long_title` limit, currency conversion, and configurable `<g:promotion_destination>` elements.
- **Google Auto Discount:** Configured per Google feed (`AutoDiscountConfigJson`) to emit `g:cost_of_goods_sold` and `g:auto_pricing_min_price` in the product feed (when `0.05 <= COGS / Price <= 0.95`). Inbound `pv2` JWT tokens are verified by `GoogleAutoDiscountMiddleware` against enabled Google feed merchant IDs. See [Google Auto Discount](../advanced/google-auto-discount.md).

## Built-in Value Resolvers

Merchello ships **18 built-in `IProductFeedValueResolver` implementations** (including run-level preloaded resolvers via `IProductFeedPreloadableResolver` for zero N+1 queries):

- **Sales & Merchandising:** `best-sellers` *(preloaded)*, `sales-rank` *(preloaded)*, `margin-tier`, `price-tier`, `discount-percent`, `on-sale`, `new-arrival`
- **Inventory & Shipping:** `stock-level`, `stock-status`, `shipping-weight`
- **Catalog & Rich Data:** `product-highlights`, `extended-data`, `product-filter`, `variant-option`, `collections`, `product-type`, `supplier`
- **AI / Protocols:** `native-commerce` *(preloaded)*

See [Creating Product Feed Value Resolvers](../extending/creating-product-feed-resolvers.md) for the complete argument reference and custom resolver authoring guide.

## Configuration & Automatic Refresh

[`ProductFeedRefreshJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedRefreshJob.cs) rebuilds enabled feeds periodically (2-minute startup delay; minimum interval 1 hour; skips during seed-data installation). Configure in `appsettings.json` (binds to [`ProductFeedSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/ProductFeedSettings.cs)):

```json
{
  "Merchello": {
    "ProductFeeds": {
      "AutoRefreshEnabled": true,
      "RefreshIntervalHours": 3,
      "ArtifactStoragePath": "App_Data/ProductFeeds",
      "GoogleAutoDiscountPublicKeyUrl": "https://www.gstatic.com/shopping/merchant/auto_discount/signing_key.json"
    }
  }
}
```

## Backoffice API

All endpoints live under `/umbraco/api/v1` on [`ProductFeedsApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ProductFeedsApiController.cs):

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/product-feeds` | List all configured feeds across channels |
| `GET` | `/umbraco/api/v1/product-feeds/metadata` | Get channel descriptors, supported formats, allowed attributes, and registered resolvers |
| `GET` | `/umbraco/api/v1/product-feeds/{id}` | Get feed detail |
| `POST` | `/umbraco/api/v1/product-feeds` | Create feed (Google Shopping or OpenAI) |
| `PUT` | `/umbraco/api/v1/product-feeds/{id}` | Update feed |
| `DELETE` | `/umbraco/api/v1/product-feeds/{id}` | Delete feed and clean up disk artifacts |
| `POST` | `/umbraco/api/v1/product-feeds/{id}/rebuild` | Force immediate rebuild |
| `GET` | `/umbraco/api/v1/product-feeds/{id}/preview` | Preview item counts, warnings, and sample IDs |
| `POST` | `/umbraco/api/v1/product-feeds/{id}/validate` | Validate generated feed against Google or OpenAI spec rules (including GS1 GTIN check digit, HTML rules, checkout policy checks, and product previews) |
| `GET` | `/umbraco/api/v1/product-feeds/resolvers` | List registered value resolvers |

## Related Topics

- [Products Overview](../products/products-overview.md)
- [Google Auto Discount](../advanced/google-auto-discount.md)
- [Creating Product Feed Value Resolvers](../extending/creating-product-feed-resolvers.md)
- [Background Jobs](../background-jobs/background-jobs.md)
