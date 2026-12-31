---
description: Complete Storefront API reference covering baskets (with JS recipes), location/currency cookies, headless catalog & search, customer account portal, upsells, saved payment methods, and HMAC-signed digital downloads.
---

# Storefront, Account & Downloads API Reference

Public JSON APIs for server-rendered and headless storefronts: baskets, location/currency preferences, stock availability, headless catalog & search, customer self-service account portal, upsells, vaulted payment methods, and HMAC-signed digital downloads.

**Base URLs:** `/api/merchello/storefront`, `/api/merchello/account`, `/api/merchello/downloads` · **Authentication:** Anonymous unless noted.

!!! info "REST API vs. C# Service"
    Use these REST endpoints from browser JS and headless SPAs (Add to Basket buttons, mini-cart drawers, live quantity steppers, account portals). For server-side Razor rendering or backend basket mutations (e.g., merging guest carts on login), use [Basket Service (`ICheckoutService`)](../shopping/basket-service.md).

## Cookies, Headers & Headless Usage

| Cookie / Header | Purpose |
| --- | --- |
| `MerchBasketId` | `HttpOnly` guest basket cookie (30-day sliding expiry); automatically merged on sign-in. Suffixed with `_{storeKey}` (e.g. `MerchBasketId_uk`) in every store whose key is not `default`. When such a store is the default store, a cart in the cookie without a suffix, from before 2.17.0, moves to the new cookie. |
| `MerchOwnBasketId` | `HttpOnly`, 30 days. Remembers a guest's own basket while a [draft order](../orders/draft-orders-and-quotes.md) or the [checkout of an AI agent](../ucp/ucp-overview.md#steps-for-the-buyer-requires_escalation) takes its place, and is removed when the basket comes back. Same store suffix. |
| `MerchAgentCheckout` | `HttpOnly`. Marks that `MerchBasketId` holds the checkout of an AI agent. The checkout then uses the currency and country of that checkout, and the rest of the shop keeps the visitor's own. Same store suffix. |
| `Merchello.ShippingCountry` / `ShippingRegion` | ISO alpha-2 country and optional region code (drives tax display, warehouse eligibility, default currency). Suffixed with `_{storeKey}` on non-default stores. |
| `Merchello.Currency` | Explicit display currency override (stored basket amounts always stay in **store currency**; display amounts calculate on-the-fly). Suffixed with `_{storeKey}` on non-default stores. |
| `Merchello.PendingDiscount` | Captures a shareable discount link code (`/discount/{code}` or `?discount=`) so it auto-applies as soon as an eligible item enters the basket (cleared once applied; suffixed with `_{storeKey}` on non-default stores). |
| `Merchello.Attribution` | First/last-touch UTM and referrer attribution persisted through checkout onto the created invoice (suffixed with `_{storeKey}` on non-default stores). |
| `Merchello.ReviewPhotoPreview` | `HttpOnly` (`SameSite=Lax`, 30-min, scoped to `/api/merchello/storefront/reviews/photos`, max 10 tokens) cookie allowing a reviewer to preview their own uploaded, not-yet-submitted review photos before moderation approval. |
| `X-Merchello-Store` / `?storeId=` / `Accept-Language` | Multi-store routing (`storeKey` or store `Guid`) supported across **all** `/api/merchello/storefront/*`, `/api/merchello/checkout/*`, and `/api/merchello/account/*` endpoints (returns `404` for unknown/archived stores), plus culture negotiation via `Accept-Language`. |
| `X-Merchello-Api-Key` | Optional store-level API key when configured for `/api/merchello/storefront/catalog/*`. |

!!! warning "Headless / SPA Fetch Calls Must Include Cookies"
    Always pass `credentials: "include"` on `fetch()` (or `withCredentials: true` in Axios). For cross-origin SPAs, configure CORS with explicit origins + `.AllowCredentials()` and set `"Merchello:Cookies": { "SameSite": "None" }` in `appsettings.json` (see [Headless & SPA Guide](../getting-started/headless-spa-guide.md)).

## Typical 5-Step Storefront Flow

1. **Bootstrap:** Call `GET /api/merchello/storefront/context` once for country, region, currency, `displayPricesIncTax`, member status, and basket count.
2. **Switch location/currency (optional):** `POST /shipping/country` (auto-updates display currency) or `POST /currency`.
3. **Check product availability:** `GET /products/{productId}/availability` before enabling "Add to Basket".
4. **Mutate basket:** `POST /basket/add`, `POST /basket/update`, or `DELETE /basket/{lineItemId}` (update badges from returned `itemCount` & `formattedDisplayTotal`).
5. **Review cart & enter checkout:** `GET /basket?includeAvailability=true`, then transition to [Checkout API](checkout-api.md).

---

## Context, Basket, Location & Currency (`/api/merchello/storefront`)

### Endpoints

| Method | Route | Request / Query | Response (`200` unless noted) |
| --- | --- | --- | --- |
| `GET` | `/context` | — | Single-call bootstrap: `{ store: { id, storeKey, displayName, storeCurrencyCode, storeCurrencySymbol, pathPrefix }, country: { code, name }, regionCode, regionName, currency: { currencyCode, currencySymbol, decimalPlaces }, displayPricesIncTax, isLoggedIn, memberEmail, culture, marketId, pendingDiscountCode, basket: BasketCountDto }` |
| `GET` | `/localization` | `?culture=` *(optional; defaults to request culture)* | `{ culture, direction ("ltr" \| "rtl"), isRtl, strings }` — resolves Umbraco Dictionary `Merchello.*` overrides + built-in 28-language bundles |
| `POST` | `/basket/add` | `{ productId, quantity, addons?: [{ optionId, valueId }], customProperties?: { [key]: value }, sellingPlanId?: Guid }` *(pass variant `Product.Id`, not `ProductRoot.Id`; `quantity` must be `1`–`10,000` [`Constants.Basket.MaxLineItemQuantity`]; fresh-basket creation limited to **60 req/min/IP** [`429`]; auto-applies active [Google Auto Discount](../product-feeds/product-feeds-overview.md) and pending discount link cookies)* | `BasketOperationResultDto`: `{ success, message, itemCount, total, formattedTotal, displayTotal, formattedDisplayTotal, displayCurrencyCode, displayCurrencySymbol, pendingDiscountCode }` (`400` if missing/out of stock/invalid add-ons/draft-locked) |
| `POST` | `/custom-uploads` | Multipart `file` (`<= 25 MiB`, streaming validation) + `?productId=&optionId=` *(enforces `StorefrontCsrfValidator` — send `X-Requested-With: fetch` or `X-Merchello-Csrf: 1`; enforces published lifecycle, multi-store catalog scope, non-variant `FileUpload` option, ASP.NET `"downloads"` rate-limit policy + `10/min` & `50/hr` per IP)* | `CustomFileUploadResult`: `{ success, errorMessage, opaqueToken, originalFileName, verifiedContentType, sizeBytes }` (structured JSON on `200`, `400`, `403`, and `429`) — attach `opaqueToken` in `customProperties` on `/basket/add` |
| `GET` | `/basket` | `?includeAvailability=false&countryCode=&regionCode=` | `StorefrontBasketDto`: `items[]` (`id`, `sku`, `name`, `productRootName`, `selectedOptions[]`, `customProperties`, `quantity`, `unitPrice`, `lineTotal`, `displayUnitPrice`, `displayLineTotal`, `formattedDisplayLineTotal`, `taxRate`, `isTaxable`, `lineItemType`, `dependentLineItemSku`, `parentLineItemId`), `appliedDiscounts[]` (`id`, `name`, `code`, `amount`, `formattedAmount`, `isAutomatic`), store totals (`subTotal`, `discount`, `tax`, `shipping`, `isShippingPending` (`true` while the delivery cost is not known yet: `shipping` and `displayShipping` are then `0`, which does not mean free delivery), `total`, `isTaxEstimated`, `currencySymbol`), display totals (`displaySubTotal`, `displayDiscount`, `displayTax`, `displayShipping`, `displayTotal`, `formattedDisplayTotal`, `displayCurrencyCode`, `displayCurrencySymbol`, `exchangeRate`, `displayPricesIncTax`), `pendingDiscountCode`, `itemCount`, `isEmpty`, `allItemsAvailable`, `itemAvailability` |
| `GET` | `/basket/count` | — | `BasketCountDto`: `{ itemCount, total, formattedTotal, displayTotal, formattedDisplayTotal, displayCurrencyCode, displayCurrencySymbol }` |
| `POST` | `/basket/update` | `{ lineItemId, quantity }` (`<= 0` removes row; max `10,000`) | `BasketOperationResultDto` |
| `DELETE` | `/basket/{lineItemId}` | `lineItemId` (Guid) | `BasketOperationResultDto` — **prefer over `quantity: 0`** because it also cleans up linked add-on and product-discount line items |
| `POST` | `/basket/clear` | — *(enforces `StorefrontCsrfValidator` — send `X-Requested-With: XMLHttpRequest` or `X-Merchello-Csrf: 1`)* | `BasketOperationResultDto` (`itemCount: 0`, `total: 0`; `403` without trusted CSRF header/origin) |
| `GET` | `/basket/availability` | `?countryCode=&regionCode=` | `BasketAvailabilityDto`: `{ allItemsAvailable, items: [{ lineItemId, productId, canShipToLocation, hasStock, message }] }` |
| `GET` | `/basket/estimated-shipping` | `?countryCode=&regionCode=` | `EstimatedShippingDto`: `{ success, estimatedShipping, formattedEstimatedShipping, displayEstimatedShipping, formattedDisplayEstimatedShipping, displayTotal, formattedDisplayTotal, displayTax, formattedDisplayTax, displayPricesIncTax, groupCount, message }` (+ `taxInclusiveDisplay*` & `taxIncludedMessage` when inc-tax). Soft errors (empty basket/no location) return `200` with `success: false`. |
| `GET` | `/shipping/countries` | — | `ShippingCountriesDto`: `{ countries: CountryDto[], current, currentRegionCode, currentRegionName, currency }` (derived from active warehouse service regions) |
| `GET` | `/shipping/country` | — | `CountryDto`: `{ code, name }` |
| `POST` | `/shipping/country` | `{ countryCode, regionCode? }` | `SetCountryResultDto`: `{ countryCode, countryName, currencyCode, currencySymbol }` (`400` if invalid or no FX rate) |
| `GET` | `/shipping/countries/{countryCode}/regions` | `countryCode` (ISO alpha-2; rate-limited to **120 req/min/IP**) | `RegionDto[]`: `[{ countryCode, regionCode, name }]` |
| `GET` | `/currency` | — | `StorefrontCurrencyDto`: `{ currencyCode, currencySymbol, decimalPlaces }` |
| `POST` | `/currency` | `{ currencyCode }` | `StorefrontCurrencyDto` (updates cookie & `Basket.Currency`; `400` if invalid/no FX rate) |
| `GET` | `/products/{productId}/availability` | `?countryCode=&regionCode=&quantity=1` | `ProductAvailabilityDto`: `{ canShipToLocation, hasStock, availableStock, message, showStockLevels, lowStockThreshold, … }` (`404` if missing). `availableStock`, `lowStockThreshold` and `maxOrderableQuantity` are `null` when the store hides its stock levels; `maxOrderableQuantity` is then only sent as `0`, when there is nothing to buy. To know whether an amount can be bought, send it as `quantity` and look at `hasStock` |

### JavaScript Basket Recipes

```javascript
// 1. Add variant to basket (pass Product.Id, NOT ProductRoot.Id)
async function addToBasket(variantId, quantity = 1, addons = []) {
  const res = await fetch('/api/merchello/storefront/basket/add', {
    method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ productId: variantId, quantity, addons })
  });
  const data = await res.json();
  if (!res.ok || !data.success) throw new Error(data.message || 'Could not add item');
  return data;
}

// 2. Refresh header mini-cart badge (or use GET /context on initial load)
async function refreshMiniCart() {
  const { itemCount, formattedDisplayTotal } = await fetch('/api/merchello/storefront/basket/count', {
    credentials: 'include'
  }).then(r => r.json());
  document.querySelector('#cart-count').textContent = itemCount;
  document.querySelector('#cart-total').textContent = formattedDisplayTotal;
}

// 3. Load full cart, update quantity, remove item, or estimate shipping
const loadBasket = () => fetch('/api/merchello/storefront/basket?includeAvailability=true', { credentials: 'include' }).then(r => r.json());
async function removeItem(lineItemId) {
  await fetch(`/api/merchello/storefront/basket/${lineItemId}`, { method: 'DELETE', credentials: 'include' });
  return loadBasket();
}
async function estimateShipping(countryCode = '', regionCode = '') {
  const params = new URLSearchParams({ ...(countryCode && { countryCode }), ...(regionCode && { regionCode }) });
  const data = await fetch(`/api/merchello/storefront/basket/estimated-shipping?${params}`, { credentials: 'include' }).then(r => r.json());
  return data.success ? data : { error: data.message }; // render data.formattedDisplayTotal directly
}
```

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/basket</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Interactive Storefront Basket Powered by Basket API](../assets/screenshots/storefront-basket.png){ loading=lazy }

<figcaption><strong>Cookie-Backed Storefront Basket:</strong> Powered directly by <code>/api/merchello/storefront/basket/*</code>; live quantity steppers, item removal, shipping estimator, automatic discounts, and upsells.</figcaption>
</figure>

---

## Headless Catalog & Search (`/api/merchello/storefront/catalog`)

Powered by `StorefrontCatalogApiController` for SPA / Next.js / Nuxt / Astro / mobile storefronts. Honors `X-Merchello-Store`, `Accept-Language` (or `?culture=`), Market pricing (`?currency=`, `?country=`), published lifecycle visibility, optional store-level `X-Merchello-Api-Key` (`401` if required and invalid), and a shared **120 req/min/IP** rate limit across all 9 endpoints (`429` with `Retry-After`, key `storefront-catalog:{ip}`).

| Method | Route | Key Query Parameters | Response |
| --- | --- | --- | --- |
| `GET` | `/products` | `page` (`1`), `pageSize` (`24`), `q`, `collectionId`, `productTypeId`, `productTypeAlias`, `filterIds[]`, `minPrice`, `maxPrice`, `inStockOnly`, `sortBy` (`name-asc`), `culture`, `currency`, `country` | `CatalogProductPageDto` (`items[]` include `minPrice`, `maxPrice`, `compareAtPrice`, `formattedCompareAtPrice`, `onSale`, `discountPercentage`) |
| `GET` | `/products/{*slugOrId}` | `culture`, `currency`, `country` | `CatalogProductDetailDto` (`404` if unpublished/missing; includes default-variant `priceTiers[]`, plus per-variant `priceTiers[]` and `bundleComponents[]`) |
| `GET` | `/collections` | `culture` | `CatalogCollectionDto[]` (includes `slug`, `description`, `imageUrl`, `pageTitle`, `metaDescription`, `noIndex`, `defaultSortOrder`, `collectionType`, `productCount`) |
| `GET` | `/collections/{slug}` | `culture` | `CatalogCollectionDto` (`404` if collection missing; accepts slug or GUID) |
| `GET` | `/collections/{slug}/products` | `page`, `pageSize`, `q`, `productTypeId`, `productTypeAlias`, `minPrice`, `maxPrice`, `inStockOnly`, `sortBy` *(omit to honor collection `DefaultSortOrder`; supports `featured`, `bestselling`, `name-asc`, `name-desc`, `price-asc`, `price-desc`, `newest`, `oldest`)*, `culture`, `currency`, `country` | `CatalogProductPageDto` (`404` if collection missing) |
| `GET` | `/product-types` | — | `CatalogProductTypeDto[]` |
| `GET` | `/filters` | `culture` | `CatalogFilterGroupDto[]` |
| `GET` | `/search` | `q`, `page`, `pageSize`, `collectionId`, `productTypeId`, `filterIds[]`, `minPrice`, `maxPrice`, `inStockOnly`, `sortBy` (`relevance`), `culture`, `currency`, `country` | `CatalogSearchResultDto` (routed through active `ISearchProvider`) |
| `GET` | `/search/suggest` | `q`, `maxResults` (`8`), `culture` | `string[]` autocomplete suggestions |

---

## Product Reviews (`/api/merchello/storefront/reviews`)

Powered by `StorefrontReviewsApiController` for product ratings, verified buyer reviews, customer review photo uploads, and helpfulness voting (see [Product Reviews](../products/product-reviews.md)).

| Method | Route | Parameters / Request | Response / Limits |
| --- | --- | --- | --- |
| `GET` | `/products/{productRootId}/summary` | `productRootId` (Guid) | `ReviewSummaryDto` (average rating, total approved count, 1–5 star distribution) |
| `GET` | `/products/{productRootId}` | `?rating=&verifiedOnly=&withPhotosOnly=&sortBy=&page=1&pageSize=10` | `ProductReviewPageDto` (paginated approved reviews; defaults `sortBy` to Store Settings → **Product Reviews** `DefaultSort`) |
| `GET` | `/store` | `?count=6&minRating=4` | `StoreReviewCarouselDto` (top-rated approved reviews across the active store for carousels/social proof) |
| `POST` | `/` | `CreateProductReviewDto`: `{ productRootId, productId?, authorName, authorEmail?, reviewerLocation?, variantSummary?, rating, title?, body, photoTokens?, invitationToken?, website? }` *(hidden `website` honeypot must remain empty)* | `201 Created` `ProductReviewDto` (`400` on validation failure). Rate limit: **3 req/min** & **12 req/hr** per IP (`429`). |
| `POST` | `/photos` | Multipart `file` (`<= 21 MiB`, `22,020,096` bytes) + optional `?invitationToken=` (or `X-Merchello-Review-Invitation-Token` header / `invitationToken` form field when guest uploads are restricted). **Enforces `StorefrontCsrfValidator`** (`X-Requested-With` / `X-Merchello-Csrf` + trusted origin). | `200 OK` `ReviewPhotoUploadResultDto`: `{ token, url, fileName, contentType, sizeBytes }`. Sets `Merchello.ReviewPhotoPreview` cookie for pre-submit preview. Rate limit: **12 req/min** & **60 req/hr** per IP (`400`/`401`/`403`/`429`). |
| `GET` | `/photos/{token}` | `token` (opaque photo token) | Streams image bytes (`X-Content-Type-Options: nosniff`). Approved photos return `Cache-Control: public, max-age=31536000, immutable`; unreferenced uploads require the uploader's `Merchello.ReviewPhotoPreview` cookie or an authenticated Backoffice user (`Cache-Control: private, no-store`; `404` otherwise). |
| `POST` | `/{reviewId}/vote` | `ReviewVoteDto`: `{ isHelpful }` | `ReviewVoteResultDto` (deduplicated per authenticated customer or IP). Rate limit: **60 req/min/IP** (`400`/`429`). |

---

## Back-in-Stock Waitlist (`/api/merchello/storefront/back-in-stock`)

Powered by `StorefrontBackInStockApiController` for out-of-stock "Notify Me" signups and one-click token unsubscribes.

| Method | Route | Parameters / Request | Response / Limits |
| --- | --- | --- | --- |
| `GET` | `/product/{productId}/status` | `productId` (variant Guid) | `BackInStockProductStatusDto`: `{ productId, isWaitlistEnabled, canSubscribe, isInStock }` |
| `POST` | `/subscribe` | `SubscribeBackInStockDto`: `{ productId, email, culture?, website? }` *(hidden `website` honeypot triggers silent `200` without persisting)* | `BackInStockSubscribeResultDto`: `{ success, isWaitlistEnabled, alreadySubscribed, message }` (returns a uniform `200` response to prevent subscriber enumeration; `400` on validation error). Rate limit: **10 req/min** & **40 req/hr** per IP (`429`). |
| `POST` | `/unsubscribe` | `UnsubscribeBackInStockDto`: `{ token }` | `{ success, message }` (`400` if invalid/expired token). Rate limit: **20 req/min/IP** (`429`). |

---

## Upsells (`/api/merchello/storefront/upsells`)

| Method | Route | Parameters / Request | Response / Limits |
| --- | --- | --- | --- |
| `GET` | `/` | `?location=<UpsellDisplayLocation>&countryCode=&regionCode=` (`1` Checkout, `2` Basket, `4` ProductPage, `8` Email, `16` Confirmation, `31` All) | `UpsellSuggestionDto[]` (`upsellRuleId`, `heading`, `message`, `checkoutMode` [`Inline`/`Interstitial`/`OrderBump`/`PostPurchase`], `defaultChecked`, `displayStyles`, `products[]`). Auto-records basket session impressions. |
| `GET` | `/product/{productId}` | `productId` (Guid), `?countryCode=&regionCode=` | `UpsellSuggestionDto[]` for `ProductPage`. |
| `POST` | `/events` | `{ events: [{ upsellRuleId, displayLocation, productId, eventType }] }` (`displayLocation` = int flag; `eventType` = `"Impression"` \| `"Click"`) | `204 No Content`. Max **50 events/batch** (`400`); **60 req/min/IP** (`429`, key `upsell-events:{ip}`). |

---

## Saved Payment Methods (`/api/merchello/storefront/payment-methods`)

All endpoints (including `/providers`) require Umbraco member authentication (`401` if unauthenticated). Customers can only access their own methods within the active store's provider scope (`404` otherwise).

!!! note "CSRF protection (`StorefrontCsrfValidator`) on mutating calls"
    Every `POST`/`DELETE` to `/api/merchello/storefront/payment-methods/*` (`/setup`, `/confirm`, `/{id}/set-default`, `DELETE /{id}`), as well as `/api/merchello/storefront/basket/clear`, `/api/merchello/storefront/custom-uploads`, `/api/merchello/storefront/reviews/photos`, `/api/merchello/account/*` mutations, and the 9 CSRF-protected [Checkout API](checkout-api.md) endpoints, enforces `StorefrontCsrfValidator`: headless callers must send `X-Requested-With: XMLHttpRequest` (or `fetch`) or `X-Merchello-Csrf: 1` from a trusted `Origin`/`Referer` (the API host, the store's **Website URL** origin, or an origin allowed by your CORS policy with `.AllowCredentials()`), otherwise the endpoint returns `403`. Built-in checkout adapters and storefront widgets add this header automatically.

| Method | Route | Request | Response |
| --- | --- | --- | --- |
| `GET` | `/` | — | `StorefrontSavedMethodDto[]`: `id`, `providerAlias`, `methodType` (`0` Card, `1` PayPal, `2` BankAccount, `3` Other), `cardBrand`, `last4`, `expiryFormatted`, `isExpired`, `displayLabel`, `isDefault`, `iconHtml` |
| `POST` | `/setup` | `VaultSetupRequestDto`: `{ providerAlias, methodAlias, returnUrl, cancelUrl }` | `VaultSetupResponseDto`: `{ success, setupSessionId, clientSecret, redirectUrl, providerCustomerId, sdkConfig }` (`400` on error) |
| `POST` | `/confirm` | `VaultConfirmRequestDto`: `{ providerAlias, setupSessionId, paymentMethodToken, providerCustomerId, setAsDefault }` | `{ success: true, paymentMethod: StorefrontSavedMethodDto }` (`400` on error) |
| `POST` | `/{id}/set-default` | `id` (Guid) | `{ success, message }` (`404` / `400`) |
| `DELETE` | `/{id}` | `id` (Guid) | `{ success, message }` (`404` / `400`) |
| `GET` | `/providers` | — | Enabled vault-capable providers: `[{ alias, displayName, iconHtml, requiresProviderCustomerId }]` |

---

## Customer Account Portal (`/api/merchello/account`)

Self-service endpoints (**36** actions) backing the drop-in `<merchello-account-portal>` widget and custom SPA account portals (`CustomerAccountApiController`). All endpoints require Umbraco member authentication (`401` JSON when unauthenticated) and enforce strict customer ownership. A signed-in member without a customer record gets `404` with `code: "no_customer"`. Orders placed without signing in are left out until the member [confirmed the address](../storefront/drop-in-widgets.md#orders-placed-without-signing-in).

!!! note "CSRF protection (`StorefrontCsrfValidator`) on mutating calls"
    Every `POST`/`PUT`/`DELETE` to `/api/merchello/account/*` enforces `StorefrontCsrfValidator` and must send `X-Requested-With: XMLHttpRequest` or `X-Merchello-Csrf: 1` (the drop-in widget does this for you), otherwise it returns `403`. A browser `Origin`/`Referer` must be the API host itself, the store's **Website URL** origin, or an origin your CORS policy allows **with credentials** (`.WithOrigins(...)` + `.AllowCredentials()`; `AllowAnyOrigin()` is never trusted). Split-origin SPAs must also allow the custom header in the CORS policy (`.AllowAnyHeader()` or `.WithHeaders("Content-Type", "X-Requested-With")`). Mutations are also dual-rate-limited per IP (`60/min`) and per customer/action.

| Area | Method & Route | Purpose |
| --- | --- | --- |
| **Profile & Auth (6)** | `GET /profile`, `PUT /profile`, `POST /profile/resend-marketing-confirmation`, `POST /confirm-email`, `POST /change-password`, `POST /sign-out` | Read or update customer profile (`UpdateCustomerProfileDto`), resend double-opt-in marketing confirmation email (`5/5min`), email the member a password reset link that also confirms their address (`3/hour`, `{ success, isEmailSent }`; `isEmailSent` is `false` when the Password Reset email is not enabled), change signed-in member password (`ChangePasswordRequestDto`, `5/15min`), and sign out (pruning account store credit and clearing storefront basket/confirmation cookies) |
| **Orders (4)** | `GET /orders`, `GET /orders/{id}`, `GET /orders/{invoiceId}/invoice-pdf`, `POST /orders/{id}/reorder` | Paginated order history, invoice/order detail, customer-scoped PDF invoice download (`application/pdf`, `Cache-Control: private, no-store`, `20/min`), and one-click reorder into basket (`15/min`) |
| **Addresses (6)** | `GET /addresses`, `GET /addresses/{id}`, `POST /addresses`, `PUT /addresses/{id}`, `POST /addresses/{id}/set-default`, `DELETE /addresses/{id}` | Saved address book CRUD (`CreateCustomerAddressDto`, `UpdateCustomerAddressDto`) and default toggle |
| **Gift Cards, Downloads & Cards (3)** | `GET /gift-cards`, `GET /downloads`, `GET /payment-methods` | List customer's gift cards/store credit balances, digital downloads, and vaulted payment methods |
| **Subscriptions (10)** | `GET /subscriptions`, `GET /subscriptions/{id}`, `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/portal`, `PUT /subscriptions/{id}/shipping-address`, `POST /subscriptions/{id}/skip`, `PUT /subscriptions/{id}/quantity`, `PUT /subscriptions/{id}/payment-method` | Inspect recurring subscriptions; self-service cancel, pause, resume, skip next delivery, update shipping address (`409` with the new total when each renewal would cost more; send it back as `confirmedRenewalTotal`), adjust quantity (an optional `confirmedRenewalTotal` that is not the real total gets the same `409`), switch vaulted payment method, and open provider billing portal sessions |
| **Returns / RMA (7)** | `GET /returns`, `GET /returns/{id}`, `GET /return-reasons`, `GET /orders/{invoiceId}/return-eligibility`, `POST /orders/{invoiceId}/returns`, `POST /returns/{id}/tracking`, `POST /returns/{id}/cancel` | List customer returns (`X-Total-Count` / `X-Has-More` headers), view RMA detail & return address, fetch active return reasons, inspect per-line return eligibility, submit return requests (`201 Created`, `10/5min`), attach return shipment tracking (`15/5min`), and cancel pending/approved RMAs (`10/5min`) |

---

## Digital Downloads (`/api/merchello/downloads`)

HMAC-SHA256 signed file delivery for purchased [digital products](../products/digital-products.md) (`DownloadsController`). All endpoints explicitly enforce Umbraco member authentication and return **`401 Unauthorized` JSON** (`{ "error": "Please sign in to access your downloads." }`) rather than an HTML redirect. Digital products require a customer account (no guest checkout).

On payment, links inherit `ProductRoot.ExtendedData` (`DownloadLinkExpiryDays`, `MaxDownloadsPerLink`) with fallbacks `Merchello:DefaultDownloadLinkExpiryDays` (`30`) and `Merchello:DefaultMaxDownloadsPerLink` (`0` = unlimited).

| Method | Route | Behavior & Status Codes |
| --- | --- | --- |
| `GET` | `/{token}` | Verifies member auth, HMAC signature, customer ownership, expiry, download limit, and media folder containment, then opens the file from Umbraco's media storage, records the download and streams it (`Content-Disposition` + MIME type: `.pdf`, `.zip`, `.mp3`, `.mp4`, `.jpg`/`.jpeg`, `.png`, `.gif`, `.doc`/`.docx`, `.xls`/`.xlsx`, `.epub`, `.mobi`, fallback `application/octet-stream`). Rate limit: `"downloads"` policy (**30 req/min**, queue 5, oldest-first). Errors: `400` token failure, `401` unauthenticated/no customer, `403` limit reached or path escape, `404` invalid/foreign/expired token or missing file, `503` media storage cannot be read. |
| `GET` | `/customer` | Lists customer's download links (`?includeExpired=false`) → `DownloadLinkDto[]` (`id`, `fileName`, `downloadUrl`, `expiresUtc`, `productName`, `maxDownloads`, `downloadCount`, `remainingDownloads`, `lastDownloadUtc`, `isExpired`, `isDownloadLimitReached`; nullable when unlimited/unused). `401` unauthenticated, `404` no linked customer. |
| `GET` | `/invoice/{invoiceId}` | Lists download links for `invoiceId` (Guid) → `DownloadLinkDto[]`. `401` unauthenticated, `403` foreign invoice, `404` missing. |

```javascript
const downloads = await fetch('/api/merchello/downloads/customer', { credentials: 'include' }).then(r => r.json());
for (const d of downloads) {
  if (!d.isExpired && !d.isDownloadLimitReached) renderDownloadLink(d.downloadUrl, d.fileName, d.downloadCount, d.maxDownloads);
}
```

---

## Public Storefront HTML, Feed & Sitemap Controllers

In addition to the JSON APIs above, Merchello exposes public storefront routes (all multi-store prefix aware via optional `/{storePrefix}` or `/{storePrefix1}/{storePrefix2}` segments unless under `/api/merchello/feeds`):

| Controller | Route(s) | Purpose |
| --- | --- | --- |
| `ProductFeedsPublicController` | `GET /api/merchello/feeds/{slug}.{xml\|jsonl\|json\|csv\|tsv}` (`+.gz`), `/feeds/{slug}/promotions.xml`, `/feeds/auto-discount/active` | Public Google Shopping, OpenAI, Meta, TikTok, and Pinterest product feeds, promotions feed, and active Google Auto Discount state |
| `ProductSitemapController` | `GET`/`HEAD /sitemap-products.xml`, `/sitemap-products-{page}.xml` | Multi-store XML product sitemaps (supports paginated index/chunks) |
| `MerchelloProductController` / `MerchelloCheckoutController` | Product detail slugs, `/checkout/*` | Virtual product page rendering and hosted checkout pages |
| `OrderStatusController` | `GET`/`POST /checkout/order-lookup`, `GET /checkout/order-status/{token}` | Hosted guest order lookup form and signed persistent order-status receipt page |
| `CheckoutPoliciesController` | `GET /checkout/refund-policy`, `GET /checkout/shipping-policy` | Hosted storefront legal policy pages backed by Store Settings → **Policies & Legal** |
| `CheckoutPasswordResetController` / `CheckoutRecoveryUnsubscribeController` | `GET /checkout/reset-password`, `GET`/`POST /checkout/recovery/unsubscribe` | Hosted member password reset and abandoned-checkout recovery unsubscribe flows |
| `CustomerAccountActivationController` / `CustomerMarketingConsentController` | `GET`/`POST /account/activate`, `GET`/`POST /marketing/confirm` | Guest-to-member account activation invitations and double-opt-in marketing confirmation |
| `DiscountLinkController` | `GET /discount/{code}` | Shareable discount URL that sets `Merchello.PendingDiscount` and redirects cleanly |
| `ReviewSubmissionController` | `GET /reviews/submit/{token}`, `GET`/`POST /reviews/unsubscribe` | Signed post-purchase review invitation form and review-email unsubscribe flow |
| `BackInStockUnsubscribeController` | `GET`/`POST /waitlist/unsubscribe` | One-click waitlist unsubscribe landing page |

---

## Next Steps

- [Checkout API Reference](checkout-api.md) — complete checkout, gift card, discount, and payment endpoints
- [Basket Service (C#)](../shopping/basket-service.md) — server-side `ICheckoutService` usage and login merging
- [Storefront Context](../storefront/storefront-context.md) — server-side location, currency, and tax-inclusive helpers
- [OpenAPI / Swagger Documentation](openapi-swagger.md) — generating typed TypeScript clients
