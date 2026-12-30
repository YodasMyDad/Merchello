---
title: Multi-Store Storefront, Routing & Checkout
description: Developer walkthrough for wiring multi-store Umbraco storefronts—routing topologies, request resolution priority, Razor and SPA store context propagation, isolated cookies, drop-in widgets, per-store checkout overrides, local dev testing, C# jobs, and troubleshooting.
---

# Multi-Store Storefront, Routing & Checkout

<p class="merch-lead">
  Once your stores are created in the Backoffice, this guide shows how to wire Umbraco content roots, URLs, Razor templates, headless SPAs, storefront cookies, drop-in widgets, and per-store checkout views so every storefront works seamlessly end to end.
</p>

!!! info "New to Multi-Store?"
    Start with **[Multi-Store Overview & Backoffice Setup](multi-store.md)** first to understand Multi-Store vs. Markets/Multi-Language, `Stores` vs. `Store Settings`, provider overrides, and staff RBAC.

---

## Request Resolution Priority

On every incoming HTTP request, `MerchelloStoreContextMiddleware` (and `StoreRoutingHelper` during Umbraco `UseRouting` for virtual product/checkout routes) resolves the active `IStoreContext` in strict priority order:

```mermaid
flowchart TD
    Req["Incoming HTTP Request"] --> P1{"1. Explicit Header or Query?\nX-Merchello-Store or ?storeId=\n(storeKey or Guid)"}
    P1 -- Yes --> Found["Resolve Target Store\n(404 if unknown/archived)"]
    P1 -- No --> P2{"2. Specific Path-Prefix Match?\nWhen Umbraco only matched catch-all /\n(e.g. /uk or /eu in merchelloStoreDomains)"}
    P2 -- Yes --> Found
    P2 -- No --> P3{"3. Umbraco Site Root?\nmerchelloStorePicker property on root\nOR merchelloStoreDomains.UmbracoRootKey"}
    P3 -- Yes --> Found
    P3 -- No --> P4{"4. Hostname + Longest Path Prefix?\nExact host first, then host-agnostic blank/*"}
    P4 -- Yes --> Found
    P4 -- No --> Def["5. Default Store\n(IsDefault = true / storeKey: 'default')"]
    Def --> Found
    Found --> Scoped["IStoreContext Active\n• Isolated Store Settings & Providers\n• Scoped Cookies ({cookie}_{storeKey})\n• Scoped Cache Keys (merchello:s:{id}:...)\n• Stashed PathPrefix & UmbracoRootKey"]
```

!!! note "When the database does not answer"
    A shop with several stores answers `503 Service Unavailable` (with `Retry-After`) while it cannot look up the store of a request. It never shows another store instead. A shop with one store, and Umbraco's own pages, stay available.

!!! note "Why Path-Prefix Store Bindings Beat a Catch-All `/` Root"
    If your primary Umbraco site sits at `/` (no path prefix) and you configure a second store with path prefix `/eu` (with or without its own Umbraco root), visiting `/eu/canvas-tote-bag` or `/eu/checkout` automatically matches the `eu` store instead of falling back to the `/` root's default store.

---

## Choosing Your Routing Topology

Merchello supports three storefront topologies—and you can mix them in the same Umbraco installation:

| Topology | Example URLs | Best For | Umbraco Setup Required |
| --- | --- | --- | --- |
| **Option A: Dedicated Hostnames + Umbraco Site Roots** | `https://us.brand.com/`<br>`https://uk.brand.com/`<br>`https://eu.brand.com/` | Separate brands or regional sites with distinct domains and editorial content trees | One Umbraco root node per store + **Culture and Hostnames** + bind Hostname & Site Root in **Merchello → Configuration → Stores** |
| **Option B: Shared Hostname + Path Prefixes + Umbraco Site Roots** | `https://brand.com/`<br>`https://brand.com/uk/`<br>`https://brand.com/eu/` | Regional storefronts on one domain—with identical local/staging/prod URLs | One Umbraco root node per store + **Culture and Hostnames** (`/uk`, `/eu`) + blank/`*` Hostname & `/uk` Path Prefix in **Merchello → Configuration → Stores** |
| **Option C: Path Prefix Without Extra Umbraco Roots (or Headless SPA)** | `/eu/{product-slug}`<br>`/eu/checkout`<br>or SPA sending `X-Merchello-Store: eu` | Headless frontends (Next.js/Nuxt/Vue), B2B checkout portals, or fast multi-currency checkouts sharing one CMS tree | **Zero extra Umbraco roots**—set blank/`*` Hostname + `/eu` Path Prefix in **Merchello → Configuration → Stores** (or pass `X-Merchello-Store` from your SPA) |

=== "Option A: Dedicated Hostnames + Roots"

    1. In Umbraco **Content**, create a root node per storefront (for example **US Store**, **UK Flagship**, **EU Store**).
    2. Right-click each root node → **Culture and Hostnames** and assign its domain (`us.brand.com`, `uk.brand.com`, `eu.brand.com`).
    3. Link each root to its Merchello store in **either** place:
       - **In Merchello (recommended):** Open **Merchello → Configuration → Stores → Manage → Domains & Routing**, enter the **Hostname** (`uk.brand.com`), leave **Path Prefix** empty, and select **UK Flagship** in the **Umbraco Site Root** dropdown.
       - **On the Document Type (optional):** Add a property with alias `merchelloStorePicker` using the built-in **Merchello Store Picker** (`Merchello.PropertyEditorUi.StorePicker`) property editor to your site root Document Type and pick the store on each root node.
    4. Product pages (`https://uk.brand.com/canvas-tote-bag`) and checkout (`https://uk.brand.com/checkout`) automatically resolve to `uk`.

=== "Option B: Shared Host + Path Prefixes + Roots"

    1. In Umbraco **Content**, create your primary root node (`Home`) plus regional root nodes (e.g. `UK Store`, `EU Store`).
    2. Right-click `UK Store` → **Culture and Hostnames** and assign `/uk` (and `/eu` on `EU Store`).
    3. In **Merchello → Configuration → Stores → UK Flagship → Manage → Domains & Routing**:
       - Leave **Hostname** blank *(or `*`)* so the binding works on `localhost`, staging, and production.
       - Set **Path Prefix** to `/uk`.
       - Select **UK Store** under **Umbraco Site Root**.
    4. Virtual Merchello routes resolve automatically under the store prefix:
       - Product detail: `/uk/{product-slug}` and `/uk/{product-slug}/{variant-slug}`
       - Checkout: `/uk/checkout`, `/uk/checkout/confirmation/{invoiceId}`, `/uk/checkout/post-purchase/{invoiceId}`
       - Payment completion & recovery redirects preserve `/uk` automatically so confirmation cookies stay aligned.

=== "Option C: Path Prefix Only / Headless SPA"

    1. In **Merchello → Configuration → Stores → EU B2B → Manage → Domains & Routing**, leave **Hostname** blank, set **Path Prefix** to `/eu`, and leave **Umbraco Site Root** as *None*.
    2. Virtual routes (`/eu/{product-slug}` and `/eu/checkout`) resolve the `eu` store immediately without creating a duplicate Umbraco tree. If a shopper visits `/eu/checkout` with an empty basket and no Umbraco root exists at `/eu/`, Merchello redirects safely to `/`.
    3. For a fully headless SPA (`EnableCheckout: false`, `EnableProductRendering: false`), map each frontend locale/domain to its `storeKey` and include `X-Merchello-Store: {storeKey}` on every `/api/merchello/*` request.

---

## Wiring Your Storefront (Razor, AJAX, Cookies & Widgets)

This is the single most important developer detail in multi-store setups: **your HTML pages live under `/uk/...` or `uk.brand.com`, while Merchello's REST endpoints always live under `/api/merchello/*`**.

On shared-host path-prefix stores (`/uk`, `/eu`), an AJAX call to `POST /api/merchello/storefront/basket/add` does **not** have `/uk` in its URL path—so your frontend **must** pass the active store key in the `X-Merchello-Store` header (or `?storeId=`).

### 1. Emit Store Context Metadata in Your Master Layout

Drop Merchello's built-in **`<merchello-storefront-head />`** TagHelper inside `<head>` of your master layout (see `Views/Website.cshtml` and `StorefrontSiteHelper` in [Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site)):

```razor
<merchello-storefront-head home-url="@homeUrl"
                           basket-url="@basketUrl"
                           checkout-url="@checkoutUrl"
                           path-prefix="@pathPrefix" />
```

`<merchello-storefront-head />` automatically outputs `<meta name="merchello-store">`, `window.merchelloStore`, `window.merchelloCurrency`, `widgets.css`, and `widgets.js`. If you are not using Merchello's Razor TagHelpers, emit `<meta name="merchello-store">` and `window.merchelloStore` directly via `IStoreContext`:

```razor
@using System.Text.Json
@using Merchello.Core
@inject Merchello.Core.Settings.Services.Interfaces.IStoreContext StoreContext
@{
    var storeKey = StoreContext.CurrentStoreKey;
    var pathPrefix = Context.Items[Constants.MultiStore.StorePathPrefixHttpContextItemKey] as string ?? "";
    var homeUrl = string.IsNullOrEmpty(pathPrefix) ? "/" : pathPrefix;
    var basketUrl = string.IsNullOrEmpty(pathPrefix) ? "/basket" : $"{pathPrefix}/basket";
    var checkoutUrl = string.IsNullOrEmpty(pathPrefix) ? "/checkout" : $"{pathPrefix}/checkout";
}

<meta name="merchello-store" content="@storeKey" />
<script>
  window.merchelloStore = @Html.Raw(JsonSerializer.Serialize(new
  {
      storeId = StoreContext.CurrentStoreId,
      storeKey,
      pathPrefix,
      homeUrl,
      basketUrl,
      checkoutUrl
  }));
</script>
```

Merchello's built-in checkout SPA, Starter Site `merchello-api.js`, and all **13 Drop-In Web Components** automatically detect `<meta name="merchello-store">` and `window.merchelloStore`.

### 2. Build Store-Aware Product, Basket & Checkout Links

When rendering links in Razor (category cards, product grids, header navigation, basket CTA):

- Prefix virtual product URLs with the active store's `pathPrefix`:
  ```razor
  @{
      var prefix = Context.Items[Merchello.Core.Constants.MultiStore.StorePathPrefixHttpContextItemKey] as string ?? "";
      var productUrl = $"{prefix}/{product.ProductRoot!.RootUrl}";
      var checkoutUrl = $"{prefix}/checkout";
  }
  <a href="@productUrl">@product.ProductRoot.RootName</a>
  <a href="@checkoutUrl">Proceed to Checkout</a>
  ```
- For dedicated-hostname stores (`uk.brand.com`), `pathPrefix` is empty (`""`), so the exact same code cleanly produces `/canvas-tote-bag` and `/checkout`.
- On virtual product pages (`MerchelloProductViewModel`), `Model.GetVariantUrl(variant)` automatically preserves the active store prefix.

### 3. Propagate `X-Merchello-Store` on Every Storefront & Checkout API Call

Wrap `fetch()` once so every `/api/merchello/*` request automatically carries cookies (`credentials: "include"`) and `X-Merchello-Store`:

```javascript
function getActiveStoreKey() {
  return (
    window.merchelloStore?.storeKey ||
    document.querySelector('meta[name="merchello-store"]')?.getAttribute("content")?.trim() ||
    null
  );
}

export async function merchelloFetch(url, options = {}) {
  const storeKey = getActiveStoreKey();
  const headers = {
    "Content-Type": "application/json",
    ...(storeKey ? { "X-Merchello-Store": storeKey } : {}),
    ...options.headers,
  };

  const res = await fetch(url, { credentials: "include", ...options, headers });
  if (res.status === 204) return null;
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.errorMessage || data.message || `HTTP ${res.status}`);
  return data;
}
```

Inspect `GET /api/merchello/storefront/context` (with `X-Merchello-Store` or `?storeId=`) anytime to verify the resolved store in JSON:

```json
{
  "store": {
    "id": "9f1a...",
    "storeKey": "uk",
    "displayName": "UK Flagship",
    "storeCurrencyCode": "GBP",
    "storeCurrencySymbol": "£",
    "pathPrefix": "/uk"
  },
  "country": { "code": "GB", "name": "United Kingdom" },
  "currency": { "currencyCode": "GBP", "currencySymbol": "£", "decimalPlaces": 2 },
  "displayPricesIncTax": true,
  "basket": { "itemCount": 2, "formattedDisplayTotal": "£49.98" }
}
```

### 4. Store-Isolated Cookies (Automatic)

Because shoppers may open your US store (`/`) and UK store (`/uk`) in two tabs of the same browser, `StorefrontCookieHelper.ResolveCookieName` automatically gives every store its own cookies by appending `_{storeKey}` (lowercase). Only the first store, with the key `default`, keeps the plain names. The names depend on the store key alone, so carts survive when another store becomes the default store:

| Purpose | First Store (key `default`) | Every Other Store (e.g. `uk`) |
| --- | --- | --- |
| Guest Basket ID (`HttpOnly`) | `MerchBasketId` | `MerchBasketId_uk` |
| Baskets Set Aside by a Recovery Link (`HttpOnly`) | `Merchello.SetAsideBaskets` | `Merchello.SetAsideBaskets_uk` |
| Guest's own basket while paying a draft order or an AI agent's checkout (`HttpOnly`) | `MerchOwnBasketId` | `MerchOwnBasketId_uk` |
| Open checkout of an AI agent (`HttpOnly`) | `MerchAgentCheckout` | `MerchAgentCheckout_uk` |
| Display Currency Override | `Merchello.Currency` | `Merchello.Currency_uk` |
| Shipping Country | `Merchello.ShippingCountry` | `Merchello.ShippingCountry_uk` |
| Shipping State / Region | `Merchello.ShippingRegion` | `Merchello.ShippingRegion_uk` |
| Signed Confirmation Token (`HttpOnly`) | `Merchello.ConfirmationToken` | `Merchello.ConfirmationToken_uk` |

### 5. Drop-In Web Components (All 13 `<merchello-*>` Widgets)

All **13 self-hosted web components** (`widgets.js`) auto-detect `<meta name="merchello-store">`, `window.merchelloStore.storeKey`, or `?storeId=`, and automatically attach `X-Merchello-Store` to every API request. On headless SPAs, pass an explicit `store-key` (and `store-prefix` for path-prefixed product URLs):

```html
<script type="module" src="/App_Plugins/Merchello/js/storefront/widgets.js"></script>
<merchello-product-search store-key="uk" store-prefix="/uk" credentials="include"></merchello-product-search>
<merchello-mini-cart store-key="uk" checkout-url="/uk/checkout" credentials="include"></merchello-mini-cart>
<merchello-account-portal store-key="uk" checkout-url="/uk/checkout" login-url="/uk/login" credentials="include"></merchello-account-portal>
```

See [Widgets Overview](../widgets/index.md) and [Web Components Reference](../widgets/web-components.md).

---

## Customizing Checkout Per Store

Every store gets its own independent checkout experience across all three customization layers:

### Layer 1: No-Code Per-Store Branding & Policies (Recommended First)

Open **Merchello → Configuration → Stores** and click **Customize Checkout** on any store (or switch stores and open **Store Settings → Checkout → Appearance / Flow & Recovery** and **General & Policies → Policies & Legal**):

- Brand colors (`Primary`, `Accent`, `Background`, `Text`, `Error`), header background color/image (header text automatically picks high-contrast dark or light ink), logo image/width/alignment, heading & body fonts.
- `BillingPhoneRequired`, custom analytics script URL (e.g. separate GA4 container per brand), confirmation redirect URL (e.g. `/uk/thank-you`), Order Terms checkbox, and Terms/Privacy modal content.
- Validate changes instantly using the built-in **Live Checkout Preview**.

### Layer 2: Per-Store CSS Overrides (`data-store-key`)

Merchello's built-in `Checkout/_Layout.cshtml` stamps `data-store-key="{storeKey}"` on `<body>`:

```css
/* Shared stylesheet targeting only the UK or EU B2B checkout */
body[data-store-key="eu"] .checkout-header {
  border-bottom-width: 3px;
}
```

### Layer 3: Convention-Based Per-Store Razor View & Layout Overrides

Drop store-specific Razor overrides under `~/Views/Checkout/{storeKey}/` in your host web project. `MerchelloCheckoutController` automatically checks the store-scoped folder first and falls back cleanly for any file you omit:

1. `~/Views/Checkout/{storeKey}/{ViewName}.cshtml` *(e.g. `~/Views/Checkout/uk/SinglePage.cshtml`, `~/Views/Checkout/uk/_Layout.cshtml`, `~/Views/Checkout/eu/Confirmation.cshtml`)*
2. `~/Views/Checkout/{ViewName}.cshtml` *(shared override across all stores)*
3. `~/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml` *(legacy override)*
4. Embedded RCL view (`~/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml`)

This lets you override just `SinglePage.cshtml` (to add UK-specific `data-checkout-slot` trust badges) or `Confirmation.cshtml` (for EU B2B VAT invoice messaging) while sharing `_Layout.cshtml` across all stores. See [Customizing Checkout Views](../checkout/checkout-razor.md) for named slots and required CSS custom properties.

---

## Testing Multi-Store Locally on `localhost`

You do not need custom DNS or multiple ports to test 2 or 3 stores locally:

1. Boot your Umbraco site on a single local URL (e.g. `https://localhost:44350`).
2. Create **UK Flagship** (`uk`, `GBP`, Gross VAT) with blank Hostname and Path Prefix `/uk`, and **EU B2B** (`eu`, `EUR`, Net VAT) with blank Hostname and Path Prefix `/eu`.
3. Open three tabs in the same browser:
   - `https://localhost:44350/` (Default Store, `USD`)
   - `https://localhost:44350/uk` (or `/uk/{product-slug}` and `/uk/checkout`, `GBP`)
   - `https://localhost:44350/eu` (or `/eu/{product-slug}` and `/eu/checkout`, `EUR`)
4. Verify in DevTools → Application → Cookies that `MerchBasketId`, `MerchBasketId_uk`, and `MerchBasketId_eu` stay completely independent, complete a Purchase Order checkout on `/uk/checkout`, and confirm the order appears only under **UK Flagship** (and with the **UK Flagship** badge under **All Stores**).

*(Want to test dedicated hostnames locally too? Add `127.0.0.1 uk.merchello.local eu.merchello.local` to your OS `hosts` file and bind those hostnames under **Stores → Manage → Domains & Routing**.)*

---

## C# Developer Patterns (Background Jobs, Services & Caching)

### Iterating Active Stores in Background Jobs or Scheduled Tasks

Always push an explicit `IStoreContext.BeginScope(...)` per store inside a fresh DI scope, and execute store iterations **sequentially** (never wrap EF-backed store loops in `Task.WhenAll`, which corrupts `AsyncLocal` `EFCoreScope` state):

```csharp
public class CustomStoreDigestJob(
    IServiceScopeFactory scopeFactory,
    ILogger<CustomStoreDigestJob> logger)
{
    public async Task RunAsync(CancellationToken ct)
    {
        using var rootScope = scopeFactory.CreateScope();
        var multiStore = rootScope.ServiceProvider.GetRequiredService<IMerchelloMultiStoreService>();
        var stores = await multiStore.GetAllStoresAsync(includeInactive: false, ct);

        foreach (var store in stores)
        {
            using var storeScope = scopeFactory.CreateScope();
            var storeContext = storeScope.ServiceProvider.GetRequiredService<IStoreContext>();
            var settingsService = storeScope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>();

            using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
            {
                var runtime = await settingsService.GetRuntimeSettingsAsync(ct);
                logger.LogInformation(
                    "Processed store {StoreKey} ({Currency})",
                    store.StoreKey,
                    runtime.Merchello.StoreCurrencyCode);
            }
        }
    }
}
```

### Multi-Store Cache Keys

When caching custom store-specific data through `ICacheService`, namespace keys using `StoreCacheKeyHelper.BuildKey` (producing `merchello:s:{storeId:N}:{domain}:{key}`) so stores never serve stale data to one another and `MerchelloCacheRefresher` invalidates keys cleanly across load-balanced servers.

---

## Troubleshooting & Common Pitfalls

??? question "My `/uk` product page works, but clicking Add to Basket adds to the Default Store's basket instead"
    Your page URL has `/uk`, but `POST /api/merchello/storefront/basket/add` does not. Emit `<meta name="merchello-store" content="@StoreContext.CurrentStoreKey" />` in your layout and include `X-Merchello-Store: {storeKey}` (or `?storeId={storeKey}`) on every `/api/merchello/*` `fetch()` call.

??? question "A product returns `404` on `/uk/canvas-tote-bag` even though `/canvas-tote-bag` loads"
    Open **Merchello → Configuration → Stores → UK Flagship → Manage → Catalog & Warehouses**. If **Restrict catalog to assigned products** is enabled, only products picked in that allow-list are routable and searchable on `uk`.

??? question "My UK Stripe (or ShipBob) webhook returns `400 Bad Request` on signature verification"
    Store-override providers use isolated encrypted secrets. Update the webhook endpoint in that gateway's dashboard to include the store key suffix:
    `/umbraco/merchello/webhooks/payments/{providerAlias}/{storeKey}` (or `/fulfilment/{providerKey}/{storeKey}`).

??? question "I got `409 Conflict` when clicking Save in Store Settings"
    `SettingsApiController` checks that the saved form's `StoreKey` matches the current `X-Merchello-Store` header. If you switched stores in another browser tab while editing settings, reload the tab so you don't overwrite the wrong store's configuration.

??? question "Store Settings asks me to select a store instead of showing the form"
    You currently have **All Stores** selected in the sidebar **Active Store** switcher. Pick the specific store you want to configure (either in the prompt or in the sidebar switcher).

??? question "My second Umbraco site root doesn't have a `/uk/basket` page—will navigation 404?"
    In `Merchello.Site`, `StorefrontSiteHelper.ResolveBasketUrl` automatically falls back to `/basket?storeId=uk` when a secondary site root has no `Basket` child node. In custom sites, either add a Basket node under each Umbraco root or pass `?storeId={storeKey}` when linking to a shared Basket page (and remember that `/uk/checkout` is virtual and requires zero CMS nodes).

??? question "Can two stores use the same discount code like `WELCOME10`?"
    Yes. Discount code uniqueness is enforced per store, so `default` (`$10 off`), `uk` (`£10 off`), and `eu` (`10% off`) can all run `WELCOME10` independently.

---

## Related Guides

- [Multi-Store Overview & Backoffice Setup](multi-store.md)
- [Customizing Checkout Views](../checkout/checkout-razor.md)
- [Product Page Routing](../products/product-routing.md)
- [Storefront Context](../storefront/storefront-context.md)
- [Drop-In Widgets & Account Portal](../storefront/drop-in-widgets.md)
- [Headless & SPA Guide](../getting-started/headless-spa-guide.md)
- [Webhook API](../api/webhook-api.md)
