---
description: End-to-end guide to running Merchello in headless / SPA mode with Next.js, Nuxt, React, Vue, or Vite, covering same-origin vs split-origin cookies, CORS, Umbraco Delivery API, custom catalog endpoints, checkout payments, order confirmation, and digital downloads.
---

# Headless & SPA Guide

Merchello can run completely headless behind a separate frontend (Next.js, Nuxt, React, Vue, Astro, or mobile webview) while Umbraco remains your CMS and Merchello powers catalog management, pricing, tax, shipping, discounts, payments, fulfilment, and orders.

When you disable Merchello's integrated Razor views (`EnableCheckout: false`, `EnableProductRendering: false`), **all public JSON APIs under `/api/merchello/*` remain active** and are documented in the [`merchello-storefront` OpenAPI specification](../api/openapi-swagger.md).

---

## 1. Choose Your Deployment Architecture

Because Merchello tracks guest baskets (`MerchBasketId`), checkout sessions (`.AspNetCore.Session`), display preferences (`Merchello.ShippingCountry`, `Merchello.Currency`), member logins, and order confirmation tokens (`Merchello.ConfirmationToken`) via HTTP cookies, your network topology is the single most important architectural decision:

=== "Option A: Same-Origin Proxy / BFF (Recommended)"

    Serve your SPA and proxy `/api/merchello/*`, `/umbraco/delivery/*`, and `/media/*` through the **same origin** (e.g., `https://shop.example.com`) using Next.js `rewrites()`, Vite `server.proxy`, Nginx, YARP, or Cloudflare Workers.

    - **Zero CORS configuration** required.
    - **No third-party cookie blocking** in Safari ITP, Firefox, or Brave; standard `SameSite=Lax` / `SameSite=Strict` cookies work everywhere.
    - **Works over plain `http://localhost`** during local development without TLS certificate juggling.

    **Example: Next.js (`next.config.ts`):**

    ```ts
    import type { NextConfig } from 'next';

    const umbracoOrigin = process.env.UMBRACO_ORIGIN ?? 'https://localhost:44350';

    const nextConfig: NextConfig = {
      async rewrites() {
        return [
          { source: '/api/merchello/:path*', destination: `${umbracoOrigin}/api/merchello/:path*` },
          { source: '/umbraco/delivery/:path*', destination: `${umbracoOrigin}/umbraco/delivery/:path*` },
          { source: '/media/:path*', destination: `${umbracoOrigin}/media/:path*` },
        ];
      },
    };

    export default nextConfig;
    ```

    **Example: Vite (`vite.config.ts`):**

    ```ts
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

    Host your SPA on `https://shop.example.com` and call Umbraco directly on `https://api.example.com`.

    You **must** configure all four pieces below:

    1. **Explicit CORS with credentials** in `Program.cs` (`.WithOrigins(...)` + `.AllowCredentials()`).
    2. **Cross-site Merchello & Session cookies** via `"Merchello:Cookies": { "SameSite": "None" }` in `appsettings.json`.
    3. **Cross-site Umbraco member auth cookie** via `ConfigureApplicationCookie` in `Program.cs` (required for sign-in, saved cards, post-purchase upsells, and digital downloads).
    4. **HTTPS on both origins:** browsers reject `SameSite=None` cookies without `Secure`, and block cross-scheme (`http://localhost:3000` → `https://localhost:44350`) cookies.

    !!! warning "Local development with split origins"
        If your frontend runs on `http://localhost:3000` and Umbraco runs on `https://localhost:44350`, browsers will drop `SameSite=None; Secure` cookies on `http://` pages. Either run your local SPA over HTTPS or use Option A's dev proxy (`server.proxy` / `rewrites`) locally.

---

## 2. Configure `appsettings.json` & Backoffice Store Settings

Disable Merchello's Razor route hijacking in `appsettings.json`, configure `Cookies:SameSite` if running split-origin, and set your storefront's **Website URL** (e.g., `https://shop.example.com`) in **Umbraco Backoffice → Merchello → Settings → Store**:

```json
{
  "Merchello": {
    "EnableCheckout": false,
    "EnableProductRendering": false,
    "InstallSeedData": false,
    "DownloadTokenSecret": "",
    "Cookies": {
      "SameSite": "None",
      "Domain": null,
      "Path": "/"
    },
    "AbandonedCheckout": {
      "RecoveryUrlBase": "/recover-cart"
    }
  }
}
```

### What Each Setting Controls

| Setting | Effect in Headless / SPA Mode |
| --- | --- |
| `EnableCheckout: false` | Disables `CheckoutContentFinder` (`/checkout/*`) **and** `CheckoutPasswordResetController` (`/checkout/reset-password` returns `404`). All `/api/merchello/checkout/*` JSON endpoints remain active. |
| `EnableProductRendering: false` | Disables `ProductContentFinder` virtual root product URLs. |
| **Backoffice → Settings → Store → Website URL** | Base origin for email links, `POST /forgot-password` `resetBaseUrl` validation, and the trusted `postMessage` origin on WorldPay 3DS return iframes. *(Managed in Backoffice `MerchelloStore`.)* |
| `Cookies:SameSite` | Leave `null` for same-origin proxies (preserves `Lax` for basket/preferences and `Strict` for `Merchello.ConfirmationToken`). Set `"None"` for split-origin SPAs; Merchello automatically enforces `Secure = true` on all storefront/checkout cookies **and** aligns ASP.NET Core `SessionOptions.Cookie` so `CheckoutSession` persists across origins. |
| `Cookies:Domain` | Optional shared parent domain (e.g. `".example.com"`) when SPA and API share a registrable root domain (`shop.example.com` + `api.example.com`). |
| `AbandonedCheckout:RecoveryUrlBase` | Path appended to `Store:WebsiteUrl` in recovery emails (e.g., `https://shop.example.com/recover-cart/{token}`). Your SPA route reads `{token}` and calls `GET /api/merchello/checkout/recover/{token}`. |

---

## 3. Configure `Program.cs`

Enable Umbraco's Content Delivery API (if querying CMS pages with Merchello pickers) and, for split-origin SPAs, configure CORS and member auth cookies:

```csharp
WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

var spaOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? ["https://shop.example.com"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("HeadlessSpa", policy =>
    {
        policy.WithOrigins(spaOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

// Required ONLY for split-origin SPAs using member sign-in, saved cards, or downloads:
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.SameSite = SameSiteMode.None;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddDeliveryApi() // Exposes /umbraco/delivery/api/v2/content
    .AddComposers()
    .AddMerchello()
    .Build();

WebApplication app = builder.Build();
await app.BootUmbracoAsync();

app.UseCors("HeadlessSpa");

app.UseUmbraco()
    .WithMiddleware(u =>
    {
        u.UseBackOffice();
        u.UseWebsite();
    })
    .WithEndpoints(u =>
    {
        u.UseBackOfficeEndpoints();
        u.UseWebsiteEndpoints();
    });

await app.RunAsync();
```

!!! tip "Keep `AllowCredentials()` paired with explicit origins"
    ASP.NET Core rejects `.AllowAnyOrigin().AllowCredentials()`. Always list your exact SPA origin(s) in `WithOrigins(...)` and pass `credentials: 'include'` on every browser `fetch()` call.

---

## 4. Fetching Products & Catalog Data

### Umbraco Content Delivery API Pickers

All five Merchello property editors implement `IDeliveryApiPropertyValueConverter` so CMS pages returned by `/umbraco/delivery/api/v2/content` serialize cleanly with **zero circular references**, resolved media URLs, live catalog pricing/availability (`PropertyCacheLevel.None`), and **no internal merchant fields** (`CostOfGoods`, `SupplierSku`, and warehouse internals are never exposed):

| Property Editor | Delivery API DTO | Key Fields |
| --- | --- | --- |
| Product Picker | `DeliveryApiProductDto[]` | `id`, `productRootId`, `name`, `rootName`, `sku`, `price`, `onSale`, `previousPrice`, `availableForPurchase`, `canPurchase`, `default`, `isDigitalProduct`, `url`, `rootUrl`, `images` |
| Collection Picker | `DeliveryApiCollectionDto[]` | `id`, `name` |
| Product Type Picker | `DeliveryApiProductTypeDto[]` | `id`, `name`, `alias` |
| Filter Group Picker | `DeliveryApiFilterGroupDto[]` | `id`, `name`, `sortOrder`, `filters` |
| Filter Value Picker | `DeliveryApiFilterDto[]` | `id`, `name`, `sortOrder`, `hexColour`, `image`, `imageUrl`, `productFilterGroupId` |

### Built-In Public Headless Catalog API (`/api/merchello/storefront/catalog/*`)

Merchello ships a cached, multi-store and multi-language **Headless Catalog & Search API** (`StorefrontCatalogApiController`) serving only currently published products (`Status == Active` within optional `PublishAtUtc`/`UnpublishAtUtc` windows), respecting `X-Merchello-Store`, `Accept-Language`, and active Market / Fixed Price Lists—with zero internal merchant fields (`CostOfGoods`, `ProtectedExtendedData`) exposed:

- `GET /api/merchello/storefront/catalog/products` & `GET /api/merchello/storefront/catalog/products/{slugOrId}`
- `GET /api/merchello/storefront/catalog/collections` & `GET /api/merchello/storefront/catalog/collections/{slug}/products`
- `GET /api/merchello/storefront/catalog/product-types` & `GET /api/merchello/storefront/catalog/filters`
- `GET /api/merchello/storefront/catalog/search?q=...` & `GET /api/merchello/storefront/catalog/search/suggest?q=...`

To restrict access to trusted frontend servers, enable `MerchelloStore.HeadlessCatalogRequireApiKey` on the store and send a `catalog:read` scoped API key in `X-Merchello-Api-Key`. See [Headless Catalog API & Product Search](../products/product-search.md) for full details.

### Building a Custom Catalog Controller (Optional)

When you need custom Umbraco Public Access gating, custom projections, or bespoke ERP/PIM merging beyond the built-in `/api/merchello/storefront/catalog/*` endpoints, add a thin controller in your web project backed by `IProductService`, `IStorefrontContextService`, and `IMediaUrlResolver`:

```csharp
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace MyStore.Controllers;

[ApiController]
[Route("api/store/catalog")]
public class CatalogApiController(
    IProductService productService,
    IStorefrontContextService storefrontContext,
    ICurrencyConversionService currencyConversion,
    IMediaUrlResolver mediaUrlResolver) : ControllerBase
{
    [HttpGet("products")]
    public async Task<IActionResult> ListProducts(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 24,
        [FromQuery] string? search = null,
        [FromQuery] Guid? collectionId = null,
        CancellationToken ct = default)
    {
        var display = await storefrontContext.GetDisplayContextAsync(ct);
        var paged = await productService.QueryProducts(new ProductQueryParameters
        {
            CurrentPage = Math.Max(1, page),
            AmountPerPage = Math.Clamp(pageSize, 1, 100),
            Search = search,
            CollectionIds = collectionId.HasValue ? [collectionId.Value] : null,
            AvailabilityFilter = ProductAvailabilityFilter.Available
        }, ct);

        return Ok(new
        {
            paged.PageIndex,
            paged.TotalPages,
            paged.TotalItems,
            display.CurrencyCode,
            display.CurrencySymbol,
            display.DisplayPricesIncTax,
            items = paged.Items.Select(p =>
            {
                var displayPrice = currencyConversion.Convert(p.Price, display.ExchangeRate, display.CurrencyCode);
                var rawImage = p.Images.FirstOrDefault() ?? p.ProductRoot?.RootImages.FirstOrDefault();
                return new
                {
                    p.Id,
                    p.ProductRootId,
                    p.Name,
                    RootName = p.ProductRoot?.RootName,
                    p.Sku,
                    p.Url,
                    RootUrl = p.ProductRoot?.RootUrl,
                    Price = displayPrice,
                    FormattedPrice = currencyConversion.Format(displayPrice, display.CurrencySymbol, display.DecimalPlaces),
                    p.OnSale,
                    p.AvailableForPurchase,
                    ImageUrl = mediaUrlResolver.ResolveMediaUrl(rawImage)
                };
            })
        });
    }

    [HttpGet("products/{slug}")]
    public async Task<IActionResult> GetProductBySlug(string slug, CancellationToken ct = default)
    {
        var root = await productService.GetByRootUrlAsync(slug, ct);
        if (root is null) return NotFound();

        var display = await storefrontContext.GetDisplayContextAsync(ct);
        return Ok(new
        {
            root.Id,
            root.RootName,
            root.RootUrl,
            root.Description,
            root.IsDigitalProduct,
            Images = root.RootImages.Select(mediaUrlResolver.ResolveMediaUrl).Where(u => u is not null),
            Variants = root.Products.Select(v =>
            {
                var displayPrice = currencyConversion.Convert(v.Price, display.ExchangeRate, display.CurrencyCode);
                return new
                {
                    v.Id,
                    v.Name,
                    v.Sku,
                    v.Url,
                    v.Default,
                    v.AvailableForPurchase,
                    Price = displayPrice,
                    FormattedPrice = currencyConversion.Format(displayPrice, display.CurrencySymbol, display.DecimalPlaces)
                };
            })
        });
    }
}
```

---

## 5. Generate a Typed TypeScript Client

Merchello's `merchello-storefront` OpenAPI document includes **all 9 public storefront, checkout, payment, upsell, saved-method, download, and feed controllers**:

```bash
# Umbraco 17 (Swashbuckle): /umbraco/swagger/merchello-storefront/swagger.json
npx @openapitools/openapi-generator-cli generate \
  -i https://localhost:44350/umbraco/swagger/merchello-storefront/swagger.json \
  -g typescript-fetch \
  -o src/api/merchello
```

See [OpenAPI / Swagger Documentation](../api/openapi-swagger.md) for Umbraco 18 (`3.x`) OpenAPI paths.

---

## 6. Complete End-to-End SPA Flow

Create a single `apiFetch` helper in your SPA so `credentials: 'include'` is never forgotten:

```ts
const API_BASE = import.meta.env.VITE_MERCHELLO_API_BASE ?? ''; // '' when same-origin proxy

export async function apiFetch<T>(path: string, init: RequestInit = {}): Promise<T> {
  const res = await fetch(`${API_BASE}${path}`, {
    credentials: 'include',
    ...init,
    headers: {
      'Content-Type': 'application/json',
      ...init.headers,
    },
  });

  if (res.status === 204) return undefined as T;
  const data = await res.json().catch(() => ({}));
  if (!res.ok) {
    throw Object.assign(new Error(data.errorMessage || data.message || data.error || `HTTP ${res.status}`), {
      status: res.status,
      data,
    });
  }
  return data as T;
}
```

### Step 1: Bootstrap Storefront Context

Call `GET /api/merchello/storefront/context` once on app boot to hydrate country, display currency, tax-inclusive mode, member login state, and basket badge totals (in both store and display currency):

```ts
const ctx = await apiFetch<StorefrontContextDto>('/api/merchello/storefront/context');
// ctx.country, ctx.currency, ctx.displayPricesIncTax, ctx.isLoggedIn, ctx.memberEmail
// ctx.basket.itemCount, ctx.basket.formattedDisplayTotal, ctx.basket.displayCurrencyCode
```

### Step 2: Add Items & Render Cart

```ts
// Add a variant (use variant Product.Id, NOT ProductRoot.Id)
const added = await apiFetch('/api/merchello/storefront/basket/add', {
  method: 'POST',
  body: JSON.stringify({ productId: variantId, quantity: 1, addons: [] }),
});
// Update header badge using added.itemCount & added.formattedDisplayTotal

// Load full cart with stock & shipping availability
const basket = await apiFetch('/api/merchello/storefront/basket?includeAvailability=true');
```

### Step 3: Hydrate Checkout, Addresses, Shipping & Discounts

```ts
// 1. Canonical snapshot on checkout entry
const state = await apiFetch('/api/merchello/checkout/state');

// 2. Initialize / recalculate when destination country/region/postal changes
const init = await apiFetch('/api/merchello/checkout/initialize', {
  method: 'POST',
  body: JSON.stringify({
    countryCode: 'GB',
    regionCode: null,
    postalCode: 'SW1A 1AA',
    autoSelectShipping: true,
  }),
});

// 3. Save billing/shipping addresses (pass `password` to register a member inline; required for digital products)
await apiFetch('/api/merchello/checkout/addresses', {
  method: 'POST',
  body: JSON.stringify({
    email: 'buyer@example.com',
    billingAddress,
    shippingAddress,
    shippingSameAsBilling: true,
    acceptsMarketing: false,
  }),
});

// 4. Save shipping selections (skipped for digital-only baskets where state.requiresShipping === false)
await apiFetch('/api/merchello/checkout/shipping', {
  method: 'POST',
  body: JSON.stringify({
    selections: { [groupId]: selectedOption.selectionKey }, // "so:{guid}" or "dyn:{provider}:{serviceCode}"
    deliveryDates: selectedDeliveryDate ? { [groupId]: selectedDeliveryDate } : null,
  }),
});

// 5. Optional promo code
await apiFetch('/api/merchello/checkout/discount/apply', {
  method: 'POST',
  body: JSON.stringify({ code: 'SAVE10' }),
});
```

### Step 4: Complete Payment (All Integration Types)

Branch on the chosen method's `integrationType` (from `state.paymentMethods` or `GET /api/merchello/checkout/payment-options`):

=== "Redirect (`0`)"

    Pass your **SPA's own** return and cancel routes to `POST /api/merchello/checkout/pay`:

    ```ts
    const session = await apiFetch('/api/merchello/checkout/pay', {
      method: 'POST',
      body: JSON.stringify({
        providerAlias: method.providerAlias,
        methodAlias: method.methodAlias,
        returnUrl: `${window.location.origin}/checkout/return`,
        cancelUrl: `${window.location.origin}/checkout/cancel`,
        savePaymentMethod: false,
      }),
    });
    window.location.href = session.redirectUrl;
    ```

    On your SPA's `/checkout/return` page, forward the query string to Merchello (polling every ~3s if waiting on a webhook):

    ```ts
    const result = await apiFetch(`/api/merchello/checkout/return${window.location.search}`);
    if (result.success) {
      navigate(
        result.hasPostPurchaseOffers
          ? `/checkout/post-purchase/${result.invoiceId}`
          : `/order-confirmation/${result.invoiceId}`,
      );
    }
    ```

=== "HostedFields (`10`)"

    Call `POST /api/merchello/checkout/pay`, mount the provider's SDK (or load Merchello's compiled adapter from `session.adapterUrl`; for split-origin SPAs, set `window.MerchelloPayment = { apiBaseUrl: API_BASE, ... }`), tokenize the card, and submit to `POST /api/merchello/checkout/process-payment`:

    ```ts
    const session = await apiFetch('/api/merchello/checkout/pay', {
      method: 'POST',
      body: JSON.stringify({
        providerAlias: 'stripe',
        methodAlias: 'cards-elements',
        returnUrl: `${window.location.origin}/checkout/return`,
        cancelUrl: `${window.location.origin}/checkout/cancel`,
        savePaymentMethod,
      }),
    });
    // After confirming with Stripe/Braintree/WorldPay SDK:
    const result = await apiFetch('/api/merchello/checkout/process-payment', {
      method: 'POST',
      body: JSON.stringify({
        invoiceId: session.invoiceId,
        providerAlias: session.providerAlias,
        methodAlias: session.methodAlias,
        paymentMethodToken: tokenOrPaymentIntentId,
        savePaymentMethod,
        setAsDefaultMethod,
        idempotencyKey: crypto.randomUUID(),
      }),
    });
    ```

=== "Widget (`20`; PayPal / Shop Pay)"

    Create and capture widget orders directly. Pass your SPA's `returnUrl`/`cancelUrl` if needed. `create-order` returns both `orderId` and `invoiceId`, and `capture-order` resolves `invoiceId` automatically from the active session if omitted:

    ```ts
    // Inside PayPal Buttons createOrder:
    const created = await apiFetch(`/api/merchello/checkout/${providerAlias}/create-order`, {
      method: 'POST',
      body: JSON.stringify({
        methodAlias: method.methodAlias,
        returnUrl: `${window.location.origin}/checkout/return`,
        cancelUrl: `${window.location.origin}/checkout/cancel`,
        savePaymentMethod,
      }),
    });

    // Inside onApprove:
    const captured = await apiFetch(`/api/merchello/checkout/${providerAlias}/capture-order`, {
      method: 'POST',
      body: JSON.stringify({
        orderId: data.orderID,
        invoiceId: created.invoiceId,
        savePaymentMethod,
        setAsDefaultMethod,
      }),
    });
    ```

=== "DirectForm (`30`; Purchase Order)"

    ```ts
    // 1. Fetch server-defined fields (invoice is NOT created yet)
    const session = await apiFetch('/api/merchello/checkout/pay', {
      method: 'POST',
      body: JSON.stringify({
        providerAlias: 'manual',
        methodAlias: 'purchaseorder',
        returnUrl: `${window.location.origin}/checkout/return`,
        cancelUrl: `${window.location.origin}/checkout/cancel`,
      }),
    });

    // 2. Render session.formFields, then submit:
    const result = await apiFetch('/api/merchello/checkout/process-direct-payment', {
      method: 'POST',
      body: JSON.stringify({
        providerAlias: 'manual',
        methodAlias: 'purchaseorder',
        formData: { purchaseOrderNumber: 'PO-12345' },
      }),
    });
    ```

=== "Saved Payment Method"

    Authenticated members can charge a vaulted card in **one call**. You do **not** need to call `POST /pay` first. Omit `invoiceId` and Merchello validates the basket, session addresses, shipping, and stock, creates (or reuses) the unpaid invoice, and charges the saved method:

    ```ts
    const result = await apiFetch('/api/merchello/checkout/process-saved-payment', {
      method: 'POST',
      body: JSON.stringify({
        savedPaymentMethodId: selectedSavedMethod.id,
        idempotencyKey: crypto.randomUUID(),
      }),
    });
    ```

=== "Express Wallets"

    ```ts
    // 1. Load express wallet methods and amounts
    const expressConfig = await apiFetch('/api/merchello/checkout/express-config');
    // 2. Quote live shipping when wallet address changes: POST /api/merchello/checkout/express/quote
    // 3. Optional intent (Stripe/PayPal): POST /api/merchello/checkout/express-payment-intent (supports returnUrl/cancelUrl)
    // 4. Capture authorized wallet token:
    const result = await apiFetch('/api/merchello/checkout/express', {
      method: 'POST',
      body: JSON.stringify({ providerAlias, methodAlias, paymentToken, customerData, providerData }),
    });
    ```

### Step 5: Route to Post-Purchase Upsells or Order Confirmation

Every payment completion response (`ProcessPaymentResultDto`, `PaymentReturnResultDto`, `ExpressCheckoutResponseDto`, `CaptureWidgetOrderResultDto`) includes a boolean **`hasPostPurchaseOffers`** flag so your SPA can route cleanly without parsing built-in `/checkout/*` paths:

```ts
if (result.hasPostPurchaseOffers) {
  navigate(`/checkout/post-purchase/${result.invoiceId}`);
} else {
  navigate(`/order-confirmation/${result.invoiceId}`);
}
```

- On your **Post-Purchase** route, call `GET /api/merchello/checkout/post-purchase/{invoiceId}`, `POST .../preview`, `POST .../add` (member auth + confirmation cookie), or `POST .../skip` before navigating to confirmation.
- On your **Order Confirmation** route, call **`GET /api/merchello/checkout/confirmation/{invoiceId}`**:

```ts
const receipt = await apiFetch<OrderConfirmationDto>(
  `/api/merchello/checkout/confirmation/${invoiceId}`,
);
// receipt.invoiceNumber, receipt.formattedTotal, receipt.currencyDecimalPlaces
// receipt.lineItems, receipt.shippingGroups, receipt.downloads, receipt.confirmationUpsells
```

!!! info "Confirmation endpoint security"
    `GET /api/merchello/checkout/confirmation/{invoiceId}` responds with `Cache-Control: no-store` and requires either the Data Protection-signed `Merchello.ConfirmationToken` cookie issued at payment completion **or** an authenticated Umbraco member who owns the invoice (`403 Forbidden` otherwise).

### Step 6: Digital Downloads, Password Reset & Abandoned Carts

- **Digital Downloads:** `GET /api/merchello/downloads/customer`, `GET /api/merchello/downloads/invoice/{invoiceId}`, and `GET /api/merchello/downloads/{token}` return **`401 Unauthorized` JSON** (never an HTML login redirect) when unauthenticated.
- **Password Reset:** Call `POST /api/merchello/checkout/forgot-password` with `{ email, resetBaseUrl: "https://shop.example.com/reset-password" }` (must match `Store:WebsiteUrl` origin). On your SPA's `/reset-password` route, read `email` and `token` from the query string, call `POST /validate-reset-token`, and submit the new password to `POST /reset-password`.
- **Abandoned Checkout Recovery:** Point `Merchello:AbandonedCheckout:RecoveryUrlBase` to your SPA route (e.g. `"/recover-cart"`), then call `GET /api/merchello/checkout/recover/{token}` to restore `MerchBasketId` and redirect the shopper into your checkout page.

---

## 7. Headless Go-Live Checklist

- [ ] `"Merchello:EnableCheckout": false` and `"Merchello:EnableProductRendering": false` set in `appsettings.json`
- [ ] Backoffice **Merchello → Settings → Store → Website URL** matches your SPA's production HTTPS origin
- [ ] Same-origin proxy configured **or** explicit CORS (`AllowCredentials()`) + `Merchello:Cookies:SameSite = "None"` + `ConfigureApplicationCookie` configured over HTTPS
- [ ] Every browser `fetch()` / HTTP client sends `credentials: 'include'`
- [ ] Payment gateway webhooks point directly to your Umbraco backend (`/umbraco/merchello/webhooks/payments/{providerAlias}`)
- [ ] Payment `returnUrl` / `cancelUrl` point to your SPA routes, and your SPA routes branch on `hasPostPurchaseOffers` before loading `GET /api/merchello/checkout/confirmation/{invoiceId}`
- [ ] `Merchello__DownloadTokenSecret` (min 32 chars) configured via environment variable/Key Vault if selling digital products

---

## Related Guides

- [Configuration Reference](./configuration-reference.md): all `Merchello` settings including `Cookies`
- [Storefront API Reference](../api/storefront-api.md): context, baskets, currency, upsells, and saved payment methods
- [Checkout API Reference](../api/checkout-api.md): full endpoint contracts including `GET /confirmation/{invoiceId}`
- [OpenAPI / Swagger Documentation](../api/openapi-swagger.md): generating typed TypeScript clients
- [Downloads API Reference](../api/downloads-api.md): authenticated digital file downloads
