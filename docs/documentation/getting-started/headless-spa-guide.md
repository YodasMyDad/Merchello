---
description: End-to-end guide to running Merchello headless with Next.js, Nuxt, React, Vue, or Vite, covering same-origin vs split-origin cookies, CORS, Umbraco Delivery API, built-in catalog/search APIs, checkout payments, and order confirmation.
---

# Headless & SPA Guide

Merchello runs fully headless behind Next.js, Nuxt, React, Vue, Astro, or mobile webviews while Umbraco manages CMS content and Merchello powers catalog, pricing, tax, shipping, discounts, payments, fulfilment, and orders.

When integrated Razor views are disabled (`EnableCheckout: false`, `EnableProductRendering: false`), **all public JSON APIs under `/api/merchello/*` stay active** and publish under the [`merchello-storefront` OpenAPI specification](../api/openapi-swagger.md) (**13** public storefront controllers).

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

    1. **Explicit CORS with credentials** in `Program.cs` (`.WithOrigins(...)` + `.AllowCredentials()`).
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

See [Web Components Reference](../widgets/web-components.md) for all 9 elements and attributes.

## 3. Configure `appsettings.json`, Store Settings & `Program.cs`

Disable Razor route hijacking in `appsettings.json` and set **Website URL** (e.g. `https://shop.example.com`) under **Merchello → Store Settings → Store**:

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
| **Store Settings → Store → Website URL** | Canonical origin for email links, `POST /forgot-password` `resetBaseUrl` validation, and trusted WorldPay 3DS `postMessage` origin. |
| `Cookies:SameSite` / `Domain` / `Path` | Omit `SameSite` behind a same-origin proxy (keeps `Lax` + `Strict` for `ConfirmationToken`). Setting `"None"` enforces `Secure = true` across all storefront/checkout cookies and aligns `SessionOptions.Cookie`. Set `Domain` (e.g. `".example.com"`) to share cookies across subdomains. |
| `AbandonedCheckout:RecoveryUrlBase` | Appended to `WebsiteUrl` in recovery emails (e.g. `/recover-cart/{token}`); your SPA calls `GET /api/merchello/checkout/recover/{token}`. |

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
- `GET /api/merchello/storefront/catalog/collections` & `/collections/{slug}/products`
- `GET /api/merchello/storefront/catalog/product-types` & `/filters`
- `GET /api/merchello/storefront/catalog/search?q=...` & `/search/suggest?q=...`

Enable `MerchelloStore.HeadlessCatalogRequireApiKey` to require a `catalog:read` API key in `X-Merchello-Api-Key`. See [Headless Catalog API & Product Search](../products/product-search.md). *(For bespoke ERP/PIM projections, inject `IProductService`, `IStorefrontContextService`, `ICurrencyConversionService`, and `IMediaUrlResolver` in a custom controller.)*

### Umbraco Content Delivery API Pickers

All five catalog property editors implement `IDeliveryApiPropertyValueConverter` (`PropertyCacheLevel.None`) returning circular-reference-free, public-safe DTOs on `/umbraco/delivery/api/v2/content`:

| Property Editor | Delivery API DTO | Key Fields |
| --- | --- | --- |
| Product Picker | `DeliveryApiProductDto[]` | `id`, `productRootId`, `name`, `rootName`, `sku`, `price`, `onSale`, `previousPrice`, `availableForPurchase`, `canPurchase`, `default`, `isDigitalProduct`, `url`, `rootUrl`, `images` |
| Collection / Product Type Pickers | `DeliveryApiCollectionDto[]` / `DeliveryApiProductTypeDto[]` | `id`, `name` (+ `alias` on product types) |
| Filter Group / Filter Value Pickers | `DeliveryApiFilterGroupDto[]` / `DeliveryApiFilterDto[]` | `id`, `name`, `sortOrder`, `filters` / `hexColour`, `image`, `imageUrl`, `productFilterGroupId` |

### Generate a Typed TypeScript Client

`merchello-storefront` documents **all 13 public SPA controllers** (Storefront, Catalog, Account, Saved Payment Methods, Upsells, Checkout, Checkout Payments, Gift Cards, Checkout Log, Post-Purchase Upsells, Draft Order Checkout, Downloads, Public Feeds):

```bash
# Umbraco 17: /umbraco/swagger/merchello-storefront/swagger.json
# Umbraco 18 & 19: /umbraco/openapi/merchello-storefront.json (OpenAPI 3.1)
npx @openapitools/openapi-generator-cli generate \
  -i https://localhost:44350/umbraco/swagger/merchello-storefront/swagger.json \
  -g typescript-fetch -o src/api/merchello
```

## 5. End-to-End SPA Flow

Wrap `fetch` once so `credentials: 'include'` (and `X-Merchello-Store` on multi-store sites) is always sent:

```ts
const API_BASE = import.meta.env.VITE_MERCHELLO_API_BASE ?? ''; // '' for same-origin proxy
const STORE_KEY = import.meta.env.VITE_MERCHELLO_STORE_KEY ?? ''; // optional: 'uk', 'eu', etc.
export async function apiFetch<T>(path: string, init: RequestInit = {}): Promise<T> {
  const res = await fetch(`${API_BASE}${path}`, {
    credentials: 'include', ...init,
    headers: {
      'Content-Type': 'application/json',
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

### Storefront, Basket & Checkout Lifecycle

1. **Bootstrap:** `GET /api/merchello/storefront/context` hydrates country, display currency, `displayPricesIncTax`, member login state, and basket badge totals. For multi-language SPAs, call `GET /api/merchello/storefront/localization?culture=de-DE` to retrieve Merchello's 28-language UI strings and `direction` (`ltr`/`rtl`).
2. **Cart &amp; Custom Uploads:** `POST /api/merchello/storefront/basket/add` (pass variant `Product.Id`, not `ProductRoot.Id`; attach `customProperties` for text/date/file personalization after uploading via `POST /api/merchello/storefront/custom-uploads`) and `GET /api/merchello/storefront/basket?includeAvailability=true`.
3. **Checkout state:** `GET /api/merchello/checkout/state` → `POST /initialize` (recalculates on country/region/postal change) → `POST /addresses` (pass `password` to register inline; required for digital products) → `POST /shipping` (`selections: { [groupId]: selectionKey }`, skipped when `requiresShipping === false`) → optional `POST /discount/apply` or `/gift-cards/apply`.
4. **Payment (branch on `integrationType`):**
   - **Redirect (`0`):** `POST /api/merchello/checkout/pay` with your SPA's `returnUrl`/`cancelUrl` → redirect to `session.redirectUrl` → on `/checkout/return`, forward query string to `GET /api/merchello/checkout/return{search}` (poll ~3s if awaiting webhook).
   - **HostedFields (`10`):** `POST /pay` → mount provider SDK (or Merchello's `session.adapterUrl`; for split-origin set `window.MerchelloPayment = { apiBaseUrl: API_BASE, ... }`) → submit token + `idempotencyKey` to `POST /process-payment`.
   - **Widget (`20`; PayPal / Shop Pay):** `POST /api/merchello/checkout/{providerAlias}/create-order` → `POST .../capture-order`.
   - **DirectForm (`30`; Purchase Order):** `POST /pay` (fetches `session.formFields`, no invoice created yet) → `POST /process-direct-payment`.
   - **Saved Payment Method:** Single call `POST /process-saved-payment` with `{ savedPaymentMethodId, idempotencyKey }` (no prior `/pay` needed).
   - **Express Wallets:** `GET /express-config` → `POST /express/quote` → optional `POST /express-payment-intent` → `POST /express`.
5. **Post-purchase & confirmation:** Every payment completion DTO includes `hasPostPurchaseOffers`:
   - If `true`, route to `/checkout/post-purchase/{invoiceId}` and call `/api/merchello/checkout/post-purchase/{invoiceId}[/preview|/add|/skip]`.
   - On confirmation, call `GET /api/merchello/checkout/confirmation/{invoiceId}` (`Cache-Control: no-store`; requires signed `Merchello.ConfirmationToken` cookie or authenticated owning member, else `403`).
6. **Account portal, downloads, password reset & recovery:**
   - **Customer Account & Downloads:** `/api/merchello/account/*` and `/api/merchello/downloads/*` return **`401` JSON** (never HTML redirects) when unauthenticated.
   - **Account CSRF header:** custom clients must send `X-Requested-With: XMLHttpRequest` or `X-Merchello-Csrf: 1` on every mutating (`POST`/`PUT`/`DELETE`) `/api/merchello/account/*` call, or they get `403`. For split-origin, the SPA origin must equal **Store Settings → Store → Website URL** or be allowed **with credentials** by your CORS policy (which must also allow that header).
   - **Password Reset:** `POST /api/merchello/checkout/forgot-password` with `{ email, resetBaseUrl }` (origin must match `Store:WebsiteUrl`) → `POST /validate-reset-token` → `POST /reset-password`.
   - **Abandoned Carts:** `GET /api/merchello/checkout/recover/{token}` restores `MerchBasketId`.

For full request/response DTOs and status codes, see [Storefront API Reference](../api/storefront-api.md) and [Checkout API Reference](../api/checkout-api.md).

## 6. Headless Go-Live Checklist

- [ ] `"Merchello:EnableCheckout": false` and `"Merchello:EnableProductRendering": false` set in `appsettings.json`
- [ ] **Store Settings → Store → Website URL** matches your SPA's production HTTPS origin
- [ ] Same-origin proxy **or** explicit CORS (`AllowCredentials()`) + `Merchello:Cookies:SameSite = "None"` + `ConfigureApplicationCookie` over HTTPS
- [ ] Every browser `fetch()` sends `credentials: 'include'`
- [ ] Payment gateway webhooks point to your Umbraco backend (`/umbraco/merchello/webhooks/payments/{providerAlias}`)
- [ ] `returnUrl` / `cancelUrl` point to your SPA routes, branching on `hasPostPurchaseOffers` before `GET /api/merchello/checkout/confirmation/{invoiceId}`
- [ ] `Merchello__DownloadTokenSecret` (≥ 32 chars) configured via environment variable/Key Vault if selling digital products

## Related Guides

- [Headless Catalog API &amp; Product Search](../products/product-search.md) | [Storefront Widgets Overview](../widgets/index.md) | [Customer Account Portal](../storefront/drop-in-widgets.md) | [Multi-Store Storefront &amp; Routing](../global-commerce/multi-store-storefront.md)
- [Storefront API Reference](../api/storefront-api.md) | [Checkout API Reference](../api/checkout-api.md)
- [OpenAPI / Swagger Documentation](../api/openapi-swagger.md) | [Configuration Reference](./configuration-reference.md)
