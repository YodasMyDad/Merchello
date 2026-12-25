---
description: Configure, validate, and serve cached Google Shopping (XML, Promotions, Auto Discount PV2), Meta (Facebook/Instagram), TikTok Catalog, Pinterest Catalog, and OpenAI ChatGPT Shopping product feeds with 18 built-in value resolvers.
---

# Product Feeds (Google, Meta, TikTok, Pinterest & OpenAI)

Merchello generates multi-channel commerce feeds from backoffice-configured definitions (**Merchello → Catalog & Marketing → Products → Product Feeds**):

- **Google Shopping (`google-shopping`):** RSS 2.0 XML product feeds (`{slug}.xml`), Google Merchant Promotions XML (`{slug}/promotions.xml`), and Google Automatic Discounts (`?pv2=<jwt>`).
- **Meta Commerce Manager (`meta`):** Facebook & Instagram catalog feeds in **CSV (`.csv`, default)**, **TSV (`.tsv`)**, and **RSS 2.0 XML (`.xml`)** plus `.gz` archives with plain-text descriptions, space-separated availability (`in stock`, `out of stock`, `preorder`, `available for order`), and `inventory` stock counts.
- **TikTok Catalog (`tiktok`):** TikTok Ads Manager catalog feeds in **CSV (`.csv`, default)**, **TSV (`.tsv`)**, and **RSS 2.0 XML (`.xml`)** plus `.gz` archives emitting item identifiers in TikTok's required **`sku_id`** field, space-separated availability (`in stock`, `out of stock`, `preorder`), `inventory`, and shipping dimensions.
- **Pinterest Catalog (`pinterest`):** Pinterest catalog feeds in **CSV (`.csv`, default)**, **TSV (`.tsv`)**, and **RSS 2.0 XML (`.xml`)** plus `.gz` archives emitting plain-text descriptions, space-separated availability (`in stock`, `out of stock`, `preorder`, `back order`), `inventory_quantity`, and strict positive-price validation.
- **OpenAI / ChatGPT Shopping (`openai`):** OpenAI Agentic Commerce feeds in **JSON Lines (`.jsonl`, recommended)**, **JSON array (`.json`)**, **CSV (`.csv`)**, and **TSV (`.tsv`)**, plus `.gz` compressed archives.

Snapshots stream in keyset-paged batches to disk artifacts (inline DB fallback up to 1 MB), refresh on schedule, and serve at public URLs with fallback to the last successful snapshot on rebuild failure. Core generators: [`GoogleProductFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/GoogleProductFeedGenerator.cs), [`GooglePromotionFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/GooglePromotionFeedGenerator.cs), [`OpenAiProductFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/OpenAiProductFeedGenerator.cs), [`SocialProductFeedGenerator.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/SocialProductFeedGenerator.cs), and [`ProductFeedCatalogPipeline.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedCatalogPipeline.cs).

## Public Feed URLs

Served by [`ProductFeedsPublicController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ProductFeedsPublicController.cs) under the Storefront API (configure multiple feeds per channel, country, currency, language, format, or catalog subset):

| URL | Content-Type / Response | Description |
| --- | --- | --- |
| `GET /api/merchello/feeds/{slug}.xml` | `application/xml; charset=utf-8` | RSS 2.0 XML feed (`google-shopping`, `meta`, `tiktok`, `pinterest`; `404` if missing, disabled, or format mismatch) |
| `GET /api/merchello/feeds/{slug}/promotions.xml` | `application/xml; charset=utf-8` | Google Merchant Promotions XML feed (Google channel only) |
| `GET /api/merchello/feeds/{slug}.jsonl` | `application/x-ndjson; charset=utf-8` | OpenAI JSON Lines feed (recommended) |
| `GET /api/merchello/feeds/{slug}.json` | `application/json; charset=utf-8` | OpenAI JSON array feed |
| `GET /api/merchello/feeds/{slug}.csv` | `text/csv; charset=utf-8` | RFC 4180 CSV feed (`meta`, `tiktok`, `pinterest`, `openai`) with formula-injection neutralization |
| `GET /api/merchello/feeds/{slug}.tsv` | `text/tab-separated-values; charset=utf-8` | TSV feed (`meta`, `tiktok`, `pinterest`, `openai`) |
| `GET /api/merchello/feeds/{slug}.{format}.gz` | `application/gzip` | Gzip archive for any configured format (`xml`, `jsonl`, `json`, `csv`, `tsv`) |
| `GET /api/merchello/feeds/auto-discount/active` | `200 JSON` or `204 No Content` | Active Google Auto Discount payload (`GoogleAutoDiscountActiveDto`) for current session |

## Core Properties & Eligibility Filtering

Core properties on [`ProductFeed.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Models/ProductFeed.cs):

| Property | Default | Notes |
| --- | --- | --- |
| `Name` / `Slug` | `""` | `Slug` is prefixed with an 8-character random token on creation to avoid predictable URLs |
| `Channel` / `Format` | `"google-shopping"` / `"xml"` | `"google-shopping"` (`xml`), `"meta"` / `"tiktok"` / `"pinterest"` (`csv`, `tsv`, `xml`), or `"openai"` (`jsonl`, `json`, `csv`, `tsv`) |
| `CountryCode` / `CurrencyCode` / `LanguageCode` | `"US"` / `"USD"` / `"en"` | ISO 3166-1 alpha-2, ISO 4217 (converted via `IExchangeRateCache`), ISO 639-1 |
| `IncludeTaxInPrice` | `null` | When `null`, auto-detects (`false` for `US`/`CA`, `true` otherwise) |
| `IsEnabled` | `true` | Enables public serving and scheduled refresh |

**Which price a feed shows:** the price that a new shopper from `CountryCode` pays for one unit in `CurrencyCode`, in the store of the feed. It comes from the same `IPriceResolutionService` as the shop and the checkout, so [Markets and price lists](../global-commerce/markets-and-price-lists.md) apply: a fixed price list price, a Market percentage with its price endings, or else the converted catalog price.

- A Market or price list can say whether its prices include tax. The feed then adds or removes tax as checkout does.
- A price list price with a higher `CompareAtPrice` is a sale (`price` and `sale_price`), without `sale_price_effective_date`. The sale dates of the product belong to its catalog price.
- Prices for a customer segment, a member group or a larger quantity are never in a feed.
- `MinPrice`, `MaxPrice` and `OnlyOnSale` below compare the catalog price of the product in the store currency.

!!! warning "The product page must show the same price"
    Google compares the feed with the product page and disapproves an item when the prices differ. The product page shows the prices for the country that the visitor chose in the shop. Without a choice, it uses the **Default Shipping Country** of the store. Merchello does not look at the visitor's IP address.

    A feed is safe when its `CountryCode` and `CurrencyCode` are those of the default country. In a feed for another country, every product link ends with `?shippingCountry=DE`. A new visitor, such as Google's crawler, then sees the prices and the currency of that country. A visitor who already chose a country or has a basket keeps their own. For this to work:

    - The store must deliver to the country.
    - `CurrencyCode` must be the currency the shop uses for the country: the currency of its Market, or else the country's own currency.
    - A page cache or CDN must include the query string in its cache key. It must not store a page together with its `Set-Cookie` headers.

    If you cannot meet these points, give the country its own [store](../global-commerce/multi-store.md) with its own hostname or path prefix (such as `/de`), **Website URL** and default shipping country, and make the feed in that store.

**Selection filtering (`ProductFeedFilterConfig`, Selection tab):**

- **Taxonomy & warehouses:** `ProductTypeIds` (OR), `CollectionIds` (OR), `FilterValueGroups` (OR within group, AND across groups), `WarehouseIds` (include products assigned to ≥1 selected warehouse).
- **Eligibility & price:** `ExcludeOutOfStock` (scoped to `CountryCode` when `ScopeStockToTargetCountry = true`), `ExcludeDigitalProducts`, `ExcludeHiddenFromSearch` (`HideFromSearch = true`), `OnlyOnSale` (`OnSale && PreviousPrice > Price`), inclusive store-currency `MinPrice` / `MaxPrice`.
- **Per-variant opt-out:** `Product.RemoveFromFeed = true` excludes a variant while keeping `item_group_id` / `group_id` on remaining siblings.

## Configurable Feed Options (`ProductFeedOptions` / `OptionsJson`)

### Shared Options

| Option | Default | Behavior |
| --- | --- | --- |
| `ProductIdSource` | `"productId"` | Variant GUID (`"productId"`) or SKU (`"sku"`, GUID fallback) as `g:id` / `id` / `sku_id` (TikTok) / `item_id` (OpenAI) |
| `MpnSource` | `"supplierSku"` | `"supplierSku"`, `"sku"`, `"supplierSkuOrSku"`, or `"none"` |
| `TitleFormat` / `TitlePrefix` / `TitleSuffix` | `"rootAndVariant"` / `null` | Fallback when `ShoppingFeedTitle` is blank: `"rootAndVariant"`, `"rootOnly"`, `"variantOnly"` |
| `DefaultBrand` / `FallbackBrandToStoreName` | `null` / `true` | Hierarchy: Variant → Root → Default Brand → Supplier → Store Name |
| `DefaultCondition` / `DefaultProductCategory` | `"new"` / `null` | `"new"`, `"refurbished"`, `"used"`; fallback when `ProductRoot.GoogleShoppingFeedCategory` is blank |
| `StripHtmlFromDescription` / `TruncateLongFields` | `true` / `true` | Unwraps TipTap JSON + strips HTML (**always enforced** for OpenAI, Meta, TikTok & Pinterest); word-boundary length enforcement per channel spec |
| `IncludeSalePrice` | `true` | Emits `PreviousPrice` as regular price and current price as `sale_price` when on sale |
| `IncludeAdditionalImages` / `MaxAdditionalImages` | `true` / `10` | Up to 0–10 gallery images (batch-preloaded via `IProductFeedMediaUrlResolver.PreloadMediaUrls`) |
| `ScopeStockToTargetCountry` / `IncludeInventoryQuantity` | `true` / `true` | Restrict stock to warehouses serving `CountryCode`; emit tracked sellable quantity; a physical variant without a stock record in any of its warehouses is `out_of_stock`, as at checkout (`inventory` for Meta/TikTok, `inventory_quantity` for Pinterest/OpenAI) |
| `IncludeShippingRates` / `IncludeTaxInShipping` | `false` (`true` new OpenAI) / `null` | Flat-rate shipping via `IShippingCostResolver` + shipping tax via `ITaxProviderManager.GetShippingTaxConfigurationAsync` (honors `Product.ShippingRestrictionMode`) |
| `IncludeShippingLabel` | `true` | Emits `g:shipping_label` from highest-priority eligible option (`AllowExternalCarrierShipping = false` blocks dynamic carriers) |
| `IncludeShippingWeight` / `WeightUnit` | `true` / `"kg"` | Converts stored kg to `"kg"`, `"g"`, `"lb"`, or `"oz"` |
| `IncludeDimensions` / `DimensionUnit` | `true` / `"cm"` | Converts stored cm to `"cm"`, `"in"`, `"mm"`, `"m"`, or `"ft"` |
| `DefaultMinHandlingDays` / `DefaultMaxHandlingDays` / `HandlingCutoffTime` | `null` | Default carrier handoff window; Google 2026 daily cutoff (e.g. `"14:00"` → `g:handling_cutoff_time`) |
| `UtmSource` / `UtmMedium` / `UtmCampaign` | `null` | Appended to product URLs (`g:link` / `url`) |

### Google Shopping (`options.google`) & OpenAI (`options.openAi`)

**Google Shopping:** `IncludeProductType` (`true`, `<g:product_type>` from Product Type + primary Collection, e.g. `Apparel > Winter Coats`), `IdentifierExistsMode` (`"auto"` emits `no` when both GTIN and Brand+MPN are missing, `"alwaysNo"`, `"omit"`), `ReturnPolicyLabel` (`<g:return_policy_label>`), `PromotionDestinations` (default `["Shopping_ads", "Free_listings"]` → `<g:promotion_destination>`). Emits `<g:product_width>`/`<g:product_height>`, `<g:shipping_weight>`, `<g:shipping_length|width|height>`, structured `<g:shipping>` (country, service, price, min/max handling & transit days), nested `<g:product_detail>` (`section_name`, `attribute_name`, `attribute_value`), and repeatable `<g:product_highlight>`, deduplicating single-value XML tags when overridden by custom fields.

**OpenAI 2026 Product Feed Spec** (9 core fields: `item_id`, `title`, `description`, `url`, `brand`, `seller_name`, `image_url`, `availability`, `price`; 2 geo fields: `target_countries`, `store_country`; multi-variant `group_id`, `listing_has_variations`, `variant_dict`; shipping, policies, returns, `ads_metadata`):

| Option | Default | Behavior |
| --- | --- | --- |
| `IsEligibleSearch` / `IsEligibleCheckout` / `IsAdsEligible` | `true` / `false` / `null` | `is_eligible_search`; `is_eligible_checkout` (requires search + `seller_privacy_policy` + `seller_tos`); optional `is_ads_eligible` |
| `TargetCountries` / `StoreCountry` | `[CountryCode]` / Store country | ISO2 array (`target_countries`) and `store_country` |
| `SellerName` / `SellerUrl` / `SellerPrivacyPolicyUrl` / `SellerTosUrl` | Store Settings / Policies | Overrides for `seller_name`, `seller_url`, `seller_privacy_policy`, `seller_tos` |
| `AcceptsReturns` / `ReturnDeadlineInDays` / `ReturnPolicyUrl` | `null` | `accepts_returns`, `return_deadline_in_days`, `return_policy` |
| `ShippingFormat` | `"both"` | Structured `shipping` (`country:region:service:price`), flat `shipping_price`, `"both"`, or `"none"` |
| `IncludeVariantDict` / `IncludeAdsMetadata` / `AllowCustomAttributes` | `true` / `true` / `true` | Emit `variant_dict`, map Custom Labels to `ads_metadata`, allow non-standard keys |

### Custom Labels, Ads Metadata & Custom Fields

- **5 label slots:** Emit `custom_label_0`–`4` in Google XML, or serialize into OpenAI `ads_metadata` JSON (stringified in CSV/TSV) with optional custom **Metadata Key** (e.g. `best_seller`, `margin_tier`, `price_tier`, `stock_level`, defaulting to `custom_label_N`).
- **Custom fields:** Google allows 50+ Merchant Center attributes (`product_highlight`, `product_detail` as `Section:Attribute:Value` nested XML, `color`, `size`, `material`, `pattern`, `age_group`, `gender`, `shipping_label`, `native_commerce`, sustainability/energy labels, unit pricing; newline-delimited or multi-value resolvers for repeatables). OpenAI allows 38+ standard attributes (`material`, `color`, `size`, `age_group`, `gender`, `video_link`, `q_and_a`, `product_review_count`, `product_review_rating`, `warning`, `relationship_type`, etc.) plus arbitrary keys when `AllowCustomAttributes = true`.

## Promotions Feed & Google Auto Discount (PV2)

- **Promotions feed (`/{slug}/promotions.xml`, Google only):** Emits active `Discount` records with `ShowInFeed = true` plus feed-level `ManualPromotions`. Enforces `<g:generic_redemption_code>` for coupons, 183-day max effective duration (180-day default if `EndsAtUtc` is omitted), 60-char `long_title` limit, currency conversion, and `<g:promotion_destination>`.

### Google Auto Discount (`?pv2=<jwt>`) { #google-auto-discount-pv2jwt }

Configure per enabled Google feed via `AutoDiscountConfigJson` (Merchant Center ID + auto-discount settings). The feed emits `g:cost_of_goods_sold` and `g:auto_pricing_min_price` whenever `0.05 <= COGS / Price <= 0.95`.

`MerchelloStartupFilter` automatically registers `GoogleAutoDiscountMiddleware` (`app.UseGoogleAutoDiscount()`):

1. Shopper clicks Google listing (`?pv2=<jwt>`). Middleware enforces a per-IP rate limit of **30 requests/min per IP** (`google-auto-discount-pv2:{ip}`; excess requests skip token validation and continue the pipeline cleanly so normal browsing is never blocked) and reads enabled feed merchant IDs via `IProductFeedService.GetAutoDiscountMerchantIdsAsync()` (no separate merchant ID config needed).
2. `IGoogleAutoDiscountService.ValidateAndParseAsync(pv2Token, expectedMerchantId)` verifies 3-part JWT structure, `m == expectedMerchantId`, future `exp`, and **ES256** signature (supports JWK `keys[0]` / `kid` matching with 5-minute cooldown key-rotation refresh and PEM; P1363 64-byte and DER signatures). Google's public keys are fetched from `Merchello:ProductFeeds:GoogleAutoDiscountPublicKeyUrl` (default `https://www.gstatic.com/shopping/merchant/auto_discount/signing_key.json`) via named `HttpClient` `"GoogleAutoDiscount"` and cached **24 hours** under key `merchello:google-auto-discount:public-keys` (tag `merchello:google-auto-discount`). Parsed claims: `p` (`DiscountedPrice`, required), `dp` (`DiscountPercentage`), `dc` (`DiscountCode`), `c` (`CurrencyCode`), `o` (`OfferId`). The `o` claim is the item ID of the feed. The service looks up the variant for it, by variant ID or by SKU (`ProductIdSource = "sku"`), within the products of the active store, so `OfferId` is always the variant ID. A SKU that more than one variant in the store has gets no discount, because the price could be for the other variant; a warning is logged.
3. Middleware stores `GoogleAutoDiscountActiveDto` in `HttpContext.Items["MerchelloGoogleAutoDiscount"]` and Data-Protection-encrypted cookie **`merchello_gad`** (purpose `"MerchelloGoogleAutoDiscount"`, `HttpOnly = true`, `Secure = true`, `IsEssential = true`, `SameSite = Lax` by default respecting `Merchello:Cookies` via `StorefrontCookieHelper` with `Secure = true` enforced for `SameSite = None`, `Expires = CheckoutExpiryUtc`), then issues a `302` redirect stripping `pv2` while preserving other query parameters.
4. The shopper pays the price Google signed, or your own price when that is lower. The basket works this out again after every change of price, quantity or country. The percentage in the token is only used when the token has no price, or when there is no exchange rate for its currency.
5. **Expiry windows** (each capped at `min(now + window, jwtExpiry)`): `PageExpiryUtc` = **30 minutes** (product-page display); `CheckoutExpiryUtc` = **48 hours** (add-to-basket and checkout; cookie deleted on expiry).
6. **Application & consumption:** `POST /api/merchello/storefront/basket/add` (`StorefrontApiController`) checks `HttpContext.Items["MerchelloGoogleAutoDiscount"]` and, when unexpired and `OfferId == ProductId`, calls `ICheckoutDiscountService.ApplyGoogleAutoDiscountAsync(...)`. SPAs call `GET /api/merchello/feeds/auto-discount/active` with `credentials: "include"` (`200 OK` with `GoogleAutoDiscountActiveDto` or `204 No Content`). Server-side Razor/C# can inspect `httpContext.Items["MerchelloGoogleAutoDiscount"] is GoogleAutoDiscountActiveDto d` (`d.PageExpiryUtc > DateTime.UtcNow`, `d.CheckoutExpiryUtc > DateTime.UtcNow`).
7. **Fault tolerance:** Validation, key-fetch, and cookie-decryption failures are logged (Warning/Debug) and swallowed so storefront traffic is never blocked; corrupted/expired cookies are deleted automatically.

*Key files:* `Middleware/GoogleAutoDiscountMiddleware.cs`, `ProductFeeds/Services/GoogleAutoDiscountService.cs`, `ProductFeeds/Dtos/GoogleAutoDiscountActiveDto.cs`, `ProductFeeds/ProductFeedSettings.cs`, `Controllers/ProductFeedsPublicController.cs`, `Controllers/StorefrontApiController.cs`.

## Built-in Value Resolvers (18)

`IProductFeedValueResolver` implementations (including run-level `IProductFeedPreloadableResolver` for zero N+1 queries):

- **Sales & Merchandising:** `best-sellers` *(preloaded)*, `sales-rank` *(preloaded)*, `margin-tier`, `price-tier`, `discount-percent`, `on-sale`, `new-arrival`
- **Inventory & Shipping:** `stock-level`, `stock-status`, `shipping-weight`
- **Catalog & Rich Data:** `product-highlights`, `extended-data`, `product-filter`, `variant-option`, `collections`, `product-type`, `supplier`
- **AI / Protocols:** `native-commerce` *(preloaded)*

See [Creating Product Feed Value Resolvers](../extending/creating-product-feed-resolvers.md) for argument references and custom resolvers.

## Configuration, Refresh & Backoffice API

[`ProductFeedRefreshJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/ProductFeedRefreshJob.cs) rebuilds enabled feeds periodically (2-minute startup delay, minimum 1-hour interval, skips during seed installation). `appsettings.json` (`Merchello:ProductFeeds` → [`ProductFeedSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/ProductFeedSettings.cs)): `AutoRefreshEnabled` (`true`), `RefreshIntervalHours` (`3`), `ArtifactStoragePath` (`"App_Data/ProductFeeds"`), `GoogleAutoDiscountPublicKeyUrl` (`"https://www.gstatic.com/shopping/merchant/auto_discount/signing_key.json"`). See [Configuration Reference](../getting-started/configuration-reference.md).

Backoffice API ([`ProductFeedsApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ProductFeedsApiController.cs)) under `/umbraco/api/v1/product-feeds` requires `MerchelloAuthorizationPolicies.SectionAccessMerchello` plus `CatalogRead`, `CatalogWrite`, or `CatalogDelete`:

| Method | Route | Policy | Description |
| --- | --- | --- | --- |
| `GET` / `POST` | `/product-feeds` | `CatalogRead` / `CatalogWrite` | List all feeds across channels / create feed |
| `GET` / `PUT` / `DELETE` | `/product-feeds/{id}` | `CatalogRead` / `CatalogWrite` / `CatalogDelete` | Get, update, or delete feed (cleans up disk artifacts) |
| `GET` | `/product-feeds/metadata` | `CatalogRead` | Channel descriptors, formats, allowed attributes, and registered resolvers |
| `POST` | `/product-feeds/{id}/rebuild` | `CatalogWrite` | Force immediate rebuild |
| `GET` | `/product-feeds/{id}/preview` | `CatalogRead` | Preview item counts, warnings, and sample IDs |
| `POST` | `/product-feeds/{id}/validate` | `CatalogRead` | Validate against Google/Meta/TikTok/Pinterest/OpenAI spec rules (GS1 GTIN check digit, space-separated availability, TikTok `sku_id` & required brand, Pinterest positive price & no-HTML rules, OpenAI checkout checks, live previews) |
| `GET` | `/product-feeds/resolvers` | `CatalogRead` | List registered value resolvers |

## Related Topics

- [Products Overview](../products/products-overview.md)
- [Discounts Overview](../discounts/discounts-overview.md)
- [Storefront API Reference](../api/storefront-api.md)
- [Creating Product Feed Value Resolvers](../extending/creating-product-feed-resolvers.md)
- [Background Jobs](../background-jobs/background-jobs.md)
