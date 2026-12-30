---
description: End-to-end guide to running Merchello headless with Next.js, Nuxt, React, Vue, or Vite, covering same-origin vs split-origin cookies, CORS, Umbraco Delivery API, built-in catalog/search APIs, checkout payments, and order confirmation.
---

# Headless & SPA Guide

Merchello runs fully headless behind Next.js, Nuxt, React, Vue, Astro, or mobile webviews while Umbraco manages CMS content and Merchello powers catalog, pricing, tax, shipping, discounts, payments, fulfilment, and orders.

When integrated Razor views are disabled (`EnableCheckout: false`, `EnableProductRendering: false`), **all public JSON APIs under `/api/merchello/*` stay active** and publish under the [`merchello-storefront` OpenAPI specification](../api/openapi-swagger.md) (**16** public storefront controllers).

## 1. Choose Your Deployment Architecture

Merchello tracks guest baskets (`MerchBasketId`), checkout sessions (`.AspNetCore.Session`), preferences (`Merchello.ShippingCountry`, `Merchello.Currency`), member logins, and order confirmation tokens (`Merchello.ConfirmationToken`) via HTTP cookies:

=== "Option A: Same-Origin Proxy / BFF (Recommended)"

    Proxy `/api/merchello/*`, `/umbraco/delivery/*`, and `/media/*` through the SPA's origin (e.g. `https://shop.example.com`) using Next.js `rewrites()`, Vite `server.proxy`, Nginx, YARP, or Cloudflare Workers:

    - **Zero CORS setup** and **no third-party cookie blocking** (Safari ITP, Firefox, Brave); standard `SameSite=Lax`/`Strict` cookies work everywhere, including plain `http://localhost` in dev.

    ```ts
    // next.config.ts
    const umbracoOrigin = process.env.UMBRACO_ORIGIN ?? 'https://localhost:44350';
    export default {
      async rewrites() {
        return [
          { source: '/api/merchello/:path*', destination: `${umbracoOrigin}/api/merchello/:path*` },
          { source: '/umbraco/delivery/:path*', destination: `${umbracoOrigin}/umbraco/delivery/:path*` },
          { source: '/media/:path*', destination: `${umbracoOrigin}/media/:path*` },
        ];
      },
    };
    ```

    ```ts
    // vite.config.ts
    export default {
      server: {
        proxy: {
          '/api/merchello': { target: 'https://localhost:44350', changeOrigin: true, secure: false },
          '/umbraco/delivery': { target: 'https://localhost:44350', changeOrigin: true, secure: false },
          '/media': { target: 'https://localhost:44350', changeOrigin: true, secure: false },
        },
      },
    };
    ```

=== "Option B: Split-Origin / Cross-Site SPA"

    Hosting the SPA on `https://shop.example.com` and calling Umbraco on `https://api.example.com` requires all four pieces:

    1. **Explicit CORS with credentials** in `Program.cs` (`.WithOrigins(...)` + `.AllowCredentials()`, and ensuring `Access-Control-Allow-Headers` permits `X-Requested-With` or `X-Merchello-Csrf` for storefront/checkout/account/review mutations).
    2. **Cross-site Merchello & Session cookies** via `"Merchello:Cookies": { "SameSite": "None" }` in `appsettings.json`.
    3. **Cross-site Umbraco member auth cookie** via `ConfigureApplicationCookie` in `Program.cs` (required for sign-in, account portal, saved cards, post-purchase upsells, and digital downloads).
    4. **HTTPS on both origins:** browsers drop `SameSite=None; Secure` cookies on `http://` pages (use Option A's dev proxy locally if your SPA runs on `http://localhost:3000`).

## 2. Choose Pure API vs. Hybrid Web Components

You can build your entire UI from JSON APIs, **or** drop Merchello's self-hosted, zero-CDN `<merchello-*>` web components straight into Next.js, Nuxt, Astro, React, Vue, or static HTML to skip building cart drawers, live search, gift card checkers, and account portals from scratch:

```html
<!-- Served from your Umbraco backend (or proxied via your BFF) -->
<link rel="stylesheet" href="/App_Plugins/Merchello/css/widgets.css" />
<script type="module" src="/App_Plugins/Merchello/js/storefront/widgets.js"></script>

<merchello-product-search store-key="uk" credentials="include"></merchello-product-search>
<merchello-mini-cart store-key="uk" checkout-url="/checkout" credentials="include"></merchello-mini-cart>
<merchello-account-portal store-key="uk" login-url="/login" checkout-url="/checkout" credentials="include"></merchello-account-portal>
```

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://shop.example.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Headless Mini-Cart Web Component](../assets/screenshots/storefront-mini-cart-drawer.png){ loading=lazy }

<figcaption><strong>Hybrid Headless Mini-Cart:</strong> Works identically inside Next.js, Nuxt, Astro, or static HTML via <code>credentials="include"</code>.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://shop.example.com/checkout (RTL)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![RTL Arabic Localized Checkout](../assets/screenshots/checkout-rtl-arabic.png){ loading=lazy }

<figcaption><strong>28-Language Localization &amp; RTL:</strong> Fetch localized strings + <code>direction</code> from <code>GET /api/merchello/storefront/localization</code> or pass <code>culture="ar"</code> on any widget.</figcaption>
</figure>
</div>

See [Web Components Reference](../widgets/web-components.md) for all 13 elements and attributes.

## 3. Configure `appsettings.json`, Store Settings & `Program.cs`

Disable Razor route hijacking in `appsettings.json` and set **Website URL** (e.g. `https://shop.example.com`) under **Merchello → Store Settings → General & Policies → Store & Currency**:

```json
{
  "Merchello": {
    "EnableCheckout": false,
    "EnableProductRendering": false,
    "InstallSeedData": false,
    "DownloadTokenSecret": "",
    "Cookies": { "SameSite": "None", "Domain": null, "Path": "/" },
    "AbandonedCheckout": { "RecoveryUrlBase": "/recover-cart" }
  }
}
```

| Setting | Effect in Headless / SPA Mode |
| --- | --- |
| `EnableCheckout: false` | Disables `/checkout/*` and `/checkout/reset-password` (`404`); all `/api/merchello/checkout/*` endpoints stay active. |
| `EnableProductRendering: false` | Disables `ProductContentFinder` virtual product URLs. |
| **Store Settings → General & Policies → Store & Currency → Website URL** | Canonical origin for email links, `POST /forgot-password` `resetBaseUrl` validation, and trusted WorldPay 3DS `postMessage` origin. |
| `Cookies:SameSite` / `Domain` / `Path` | Omit `SameSite` behind a same-origin proxy (keeps `Lax` + `Strict` for `ConfirmationToken`). Setting `"None"` enforces `Secure = true` across all storefront/checkout cookies and aligns `SessionOptions.Cookie`. Set `Domain` (e.g. `".example.com"`) to share cookies across subdomains. |
| `AbandonedCheckout:RecoveryUrlBase` | Appended to `WebsiteUrl` in recovery emails (e.g. `/recover-cart/{token}`); your SPA calls `POST /api/merchello/checkout/recover/{token}` when the shopper goes on to the checkout. |

```csharp
// Program.cs (split-origin CORS + member cookie + Delivery API)
var spaOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? ["https://shop.example.com"];
builder.Services.AddCors(o => o.AddPolicy("HeadlessSpa", p => p
    .WithOrigins(spaOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

// Split-origin SPAs only:
builder.Services.ConfigureApplicationCookie(o => {
    o.Cookie.SameSite = SameSiteMode.None;
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});

builder.CreateUmbracoBuilder()
    .AddBackOffice().AddWebsite().AddDeliveryApi().AddComposers().AddMerchello().Build();
// Call app.UseCors("HeadlessSpa"); before app.UseUmbraco()...
```

## 4. Catalog Data, Delivery API & Typed Client

### Built-In Headless Catalog & Search API (`/api/merchello/storefront/catalog/*`)

`StorefrontCatalogApiController` exposes cached, multi-store (`X-Merchello-Store`), localized (`Accept-Language` / `?culture=`), Market/Price-List-aware endpoints serving only active published products with zero merchant internals (`CostOfGoods`, `ProtectedExtendedData`) exposed:

- `GET /api/merchello/storefront/catalog/products` & `/products/{*slugOrId}`
- `GET /api/merchello/storefront/catalog/collections`, `/collections/{slug}` & `/collections/{slug}/products`
- `GET /api/merchello/storefront/catalog/product-types` & `/filters`
- `GET /api/merchello/storefront/catalog/search?q=...` & `/search/suggest?q=...`
- `GET/POST /api/merchello/storefront/reviews/*` (product/store reviews, summaries, photos, helpful votes) & `/api/merchello/storefront/back-in-stock/*` (waitlist status, subscribe, unsubscribe)

Enable `MerchelloStore.HeadlessCatalogRequireApiKey` to require a `catalog:read` API key in `X-Merchello-Api-Key`. See [Headless Catalog API & Product Search](../products/product-search.md). *(For bespoke ERP/PIM projections, inject `IProductService`, `IStorefrontContextService`, `ICurrencyConversionService`, and `IMediaUrlResolver` in a custom controller.)*

### Umbraco Content Delivery API Pickers

All five catalog property editors implement `IDeliveryApiPropertyValueConverter` (`PropertyCacheLevel.None`) returning circular-reference-free, public-safe DTOs on `/umbraco/delivery/api/v2/content`:

| Property Editor | Delivery API DTO | Key Fields |
| --- | --- | --- |
| Product Picker | `DeliveryApiProductDto[]` | `id`, `productRootId`, `name`, `rootName`, `sku`, `price`, `onSale`, `previousPrice`, `availableForPurchase`, `canPurchase`, `default`, `isDigitalProduct`, `url`, `rootUrl`, `images` |
| Collection Picker | `DeliveryApiCollectionDto[]` | `id`, `name`, `slug`, `description`, `imageMediaKey`, `imageUrl`, `pageTitle`, `metaDescription`, `noIndex`, `defaultSortOrder`, `collectionType` |
| Product Type Picker | `DeliveryApiProductTypeDto[]` | `id`, `name`, `alias` |
| Filter Group / Filter Value Pickers | `DeliveryApiFilterGroupDto[]` / `DeliveryApiFilterDto[]` | `id`, `name`, `sortOrder`, `filters` / `hexColour`, `image`, `imageUrl`, `productFilterGroupId` |

### Generate a Typed TypeScript Client

`merchello-storefront` documents **all 16 public SPA controllers** (Storefront, Catalog, Reviews, Back-in-Stock Waitlist, Account, Saved Payment Methods, Upsells, Checkout, Checkout Payments, Payment Session Check, Gift Cards, Checkout Log, Post-Purchase Upsells, Draft Order Checkout, Downloads, Public Feeds):

```bash
# Umbraco 17: /umbraco/swagger/merchello-storefront/swagger.json
# Umbraco 18 & 19: /umbraco/openapi/merchello-storefront.json (OpenAPI 3.1)
npx @openapitools/openapi-generator-cli generate \
  -i https://localhost:44350/umbraco/swagger/merchello-storefront/swagger.json \
  -g typescript-fetch -o src/api/merchello
```

## 5. End-to-End SPA Flow

Wrap `fetch` once so `credentials: 'include'`, `X-Requested-With: XMLHttpRequest` (required by `StorefrontCsrfValidator`), and optional `X-Merchello-Store` on multi-store sites are always sent:

```ts
const API_BASE = import.meta.env.VITE_MERCHELLO_API_BASE ?? ''; // '' for same-origin proxy
const STORE_KEY = import.meta.env.VITE_MERCHELLO_STORE_KEY ?? ''; // optional: 'uk', 'eu', etc.
export async function apiFetch<T>(path: string, init: RequestInit = {}): Promise<T> {
  const res = await fetch(`${API_BASE}${path}`, {
    credentials: 'include', ...init,
    headers: {
      'Content-Type': 'application/json',
      'X-Requested-With': 'XMLHttpRequest',
      ...(STORE_KEY ? { 'X-Merchello-Store': STORE_KEY } : {}),
      ...init.headers,
    },
  });
  if (res.status === 204) return undefined as T;
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw Object.assign(new Error(data.errorMessage || data.message || `HTTP ${res.status}`), { status: res.status, data });
  return data as T;
}
```

!!! warning "CSRF header required on all 9 storefront/checkout/account/review mutation controllers"
    `StorefrontCsrfValidator` enforces `X-Requested-With: XMLHttpRequest` (or `X-Merchello-Csrf: 1`) plus trusted `Origin`/`Referer` checks across **all 9** mutating storefront controllers (`StorefrontApiController`, `CheckoutApiController`, `CheckoutGiftCardsApiController`, `CheckoutPaymentsApiController`, `CheckoutPaymentSessionApiController`, `CustomerAccountApiController`, `PostPurchaseUpsellController`, `StorefrontReviewsApiController`, and `StorefrontSavedPaymentMethodsController`) — not just `/api/merchello/account/*`. On split-origin SPAs, your CORS policy must allow credentials (`AllowCredentials()`) and allow `X-Requested-With` / `X-Merchello-Csrf` in `Access-Control-Allow-Headers` (covered by `.AllowAnyHeader()`, or list them explicitly).

### Storefront, Basket & Checkout Lifecycle

1. **Bootstrap:** `GET /api/merchello/storefront/context` hydrates country, display currency, `displayPricesIncTax`, member login state, and basket badge totals. For multi-language SPAs, call `GET /api/merchello/storefront/localization?culture=de-DE` to retrieve Merchello's 28-language UI strings and `direction` (`ltr`/`rtl`).
2. **Cart, Custom Uploads, Reviews & Waitlist:** `POST /api/merchello/storefront/basket/add` (pass variant `Product.Id`, not `ProductRoot.Id`; attach `customProperties` for text/date/file personalization after uploading via `POST /api/merchello/storefront/custom-uploads`) and `GET /api/merchello/storefront/basket?includeAvailability=true`. On product pages, integrate `/api/merchello/storefront/reviews/*` (product summaries, paginated reviews, photo uploads, submissions, helpful votes) and `/api/merchello/storefront/back-in-stock/*` (waitlist status/subscribe/unsubscribe).
3. **Checkout state:** `GET /api/merchello/checkout/state` → `POST /initialize` (recalculates on country/region/postal change) → optional `POST /fulfillment-mode` (shipping vs Click & Collect local pickup) → `POST /addresses` (pass `password` to register inline; required for digital products) → `POST /shipping` (`selections: { [groupId]: selectionKey }`, skipped when `requiresShipping === false`) → optional `POST /notes` (order notes, delivery instructions, gift options) → optional `POST /promo-code/apply` (unified discount/gift-card entry), `POST /discount/apply`, `POST /gift-cards/apply`, or `POST /gift-cards/apply-store-credit` (1-click customer store credit).
4. **Payment (branch on `integrationType`):**
   - **Redirect (`0`):** `POST /api/merchello/checkout/pay` with your SPA's `returnUrl`/`cancelUrl` → redirect to `session.redirectUrl` → on `/checkout/return`, forward query string to `GET /api/merchello/checkout/return{search}` (poll ~3s if awaiting webhook; with `isUnknownVisitor: true`, thank the customer without polling or offering to pay again).
   - **HostedFields (`10`):** `POST /pay` → mount provider SDK (or Merchello's `session.adapterUrl`; for split-origin set `window.MerchelloPayment = { apiBaseUrl: API_BASE, ... }`) → just before the SDK confirms the payment, call `POST /payment-session/check` and start again from `POST /pay` if `isCurrent` is `false` → submit token + `idempotencyKey` to `POST /process-payment`.
   - **Refused because an earlier payment is still being confirmed:** `GET /payment-session/hold`. When `canPayAnotherWay` is `true`, warn the shopper that both payments could go through, then `POST /payment-session/hold/release` and start again from `POST /pay`.
   - **No clear answer (`status: "unconfirmed"`, `5xx`, timeout):** say that the shopper may have been charged, and don't retry by yourself. If the shopper pays again for the same order, send the same `idempotencyKey`. Use a new one when the answer has `isPaymentAttemptOver: true`, or when the order changed.
   - **Widget (`20`; PayPal / Shop Pay):** `POST /api/merchello/checkout/{providerAlias}/create-order` → `POST .../capture-order`.
   - **DirectForm (`30`; Purchase Order):** `POST /pay` (fetches `session.formFields`, no invoice created yet) → `POST /process-direct-payment`.
   - **Saved Payment Method:** Single call `POST /process-saved-payment` with `{ savedPaymentMethodId, idempotencyKey }` (no prior `/pay` needed).
   - **Free / `$0` Trial Orders:** Single call `POST /complete-free-order` when the payable balance due today is zero (e.g. 100% discount, gift card/store credit coverage, or `$0` upfront trial).
   - **Express Wallets:** `GET /express-config` → `POST /express/quote` → `POST /express` with `approvedTotal`. Stripe: `POST /express-payment-intent` with `customerData` → confirm → `GET /return`. See [Express Checkout](../checkout/express-checkout.md#headless-custom-storefront-integration).
5. **Post-purchase, confirmation & guest order tracking:** Every payment completion DTO includes `hasPostPurchaseOffers`:
   - If `true`, route to `/checkout/post-purchase/{invoiceId}` and call `/api/merchello/checkout/post-purchase/{invoiceId}[/preview|/add|/skip]`.
   - On confirmation, call `GET /api/merchello/checkout/confirmation/{invoiceId}` (`Cache-Control: no-store`; requires signed `Merchello.ConfirmationToken` cookie or authenticated owning member, else `403`).
   - For persistent guest order tracking outside the session cookie, call `GET /api/merchello/checkout/order-status/{token}` (signed order-status link from emails) or `POST /api/merchello/checkout/order-lookup` (order number + email lookup).
6. **Account portal, downloads, password reset & recovery:**
   - **Customer Account & Downloads:** `/api/merchello/account/*` and `/api/merchello/downloads/*` return **`401` JSON** (never HTML redirects) when unauthenticated. Only a request for `/downloads/{token}` that accepts `text/html`, so a person who opens the link, gets a page.
   - **CSRF origin rules:** On every mutating (`POST`/`PUT`/`DELETE`) call to the 8 CSRF-protected storefront/checkout/account/review controllers, send `X-Requested-With: XMLHttpRequest` (or `X-Merchello-Csrf: 1`), otherwise requests receive `403`. For split-origin SPAs, the origin must equal **Store Settings → General & Policies → Store & Currency → Website URL** or be allowed **with credentials** by your CORS policy (with `Access-Control-Allow-Headers` permitting `X-Requested-With` / `X-Merchello-Csrf`).
   - **Password Reset:** `POST /api/merchello/checkout/forgot-password` with `{ email, resetBaseUrl }` (origin must match `Store:WebsiteUrl`) → `POST /validate-reset-token` → `POST /reset-password`.
   - **Abandoned Carts:** `POST /api/merchello/checkout/recover/{token}` restores the basket and sets `MerchBasketId`. Call it when the shopper presses a button, not when the page loads: mail scanners open the links in your emails and may run its scripts. `GET` on the same address is obsolete: it still restores for `fetch` and server calls (send `X-Requested-With` when your SPA has another address than the backend), and logs one warning per site start.

For full request/response DTOs and status codes, see [Storefront API Reference](../api/storefront-api.md) and [Checkout API Reference](../api/checkout-api.md).

## 6. Headless Go-Live Checklist

- [ ] `"Merchello:EnableCheckout": false` and `"Merchello:EnableProductRendering": false` set in `appsettings.json`
- [ ] **Store Settings → General & Policies → Store & Currency → Website URL** matches your SPA's production HTTPS origin
- [ ] Same-origin proxy **or** explicit CORS (`AllowCredentials()` + `Access-Control-Allow-Headers` permitting `X-Requested-With` / `X-Merchello-Csrf`) + `Merchello:Cookies:SameSite = "None"` + `ConfigureApplicationCookie` over HTTPS
- [ ] Every browser `fetch()` sends `credentials: 'include'` and mutating requests include `X-Requested-With: XMLHttpRequest` (or `X-Merchello-Csrf: 1`)
- [ ] Payment gateway webhooks point to your Umbraco backend (`/umbraco/merchello/webhooks/payments/{providerAlias}`)
- [ ] `returnUrl` / `cancelUrl` point to your SPA routes, branching on `hasPostPurchaseOffers` before `GET /api/merchello/checkout/confirmation/{invoiceId}`
- [ ] `Merchello__DownloadTokenSecret` (≥ 32 chars) configured via environment variable/Key Vault if selling digital products

## Related Guides

- [Headless Catalog API & Product Search](../products/product-search.md) | [Storefront Widgets Overview](../widgets/index.md) | [Customer Account Portal](../storefront/drop-in-widgets.md) | [Multi-Store Storefront & Routing](../global-commerce/multi-store-storefront.md)
- [Storefront API Reference](../api/storefront-api.md) | [Checkout API Reference](../api/checkout-api.md)
- [OpenAPI / Swagger Documentation](../api/openapi-swagger.md) | [Configuration Reference](./configuration-reference.md)
