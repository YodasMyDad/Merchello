---
title: Multi-Store Guide
description: Run multiple regional brands, B2B/B2C storefronts, currencies, domains, and provider credentials from a single Umbraco installation with zero extra licensing fees.
---

# Multi-Store Guide

Scaling from one brand to regional storefronts (UK, EU, US) or separate B2C and B2B portals shouldn't mean maintaining separate Umbraco databases—or paying per-domain license fees.

Merchello's **Multi-Store architecture** lets you manage unlimited stores inside one Umbraco installation while staying completely invisible on single-store sites (the Backoffice Store Switcher only appears once you have 2 or more active stores).

## Request Resolution &amp; Isolation Flow

```mermaid
flowchart TD
    Req["Incoming HTTP Request / API Call / Background Job"] --> H1{"1. Explicit Header/Query?\nX-Merchello-Store or ?storeId="}
    H1 -- Yes --> Scoped["IStoreContext\nActive StoreId &amp; StoreKey"]
    H1 -- No --> H2{"2. Umbraco Root / Store Picker\nMerchello.PropertyEditorUi.StorePicker"}
    H2 -- Yes --> Scoped
    H2 -- No --> H3{"3. Domain + Path Prefix\nuk.brand.com or brand.com/de"}
    H3 -- Yes --> Scoped
    H3 -- No --> Def["4. Default Store (storeKey: 'default')"]
    Def --> Scoped
    Scoped --> Iso["Store-Isolated Services:\nSettings, Markets, Providers, Webhooks,\nCache Keys (merchello:s:{id}:...), RBAC"]
```

## Shared vs. Store-Scoped Mental Model

| Scope | What Belongs Here | Why |
| --- | --- | --- |
| **Shared (with optional Store restrictions)** | Products (`ProductRoot`/`Product`), Warehouses, Customers, Tax Groups | Share one master catalog and inventory pool across brands, or restrict specific stores to assigned products/warehouses (`RestrictCatalogToAssignedProducts`, `RestrictWarehousesToAssigned`). |
| **Store-Scoped** | Store Settings (currency, gross/net tax, branding, invoice prefix), Domains, Markets &amp; Price Lists, Baskets, Invoices, Orders, Draft Orders, Gift Cards, Subscriptions, Discounts, Upsells, Email Templates, Webhooks, Custom Order Statuses, Document Templates | Each brand/region keeps clean financial separation, its own numbering (`UK-0001` vs `US-0001`), its own emails, and isolated analytics. |
| **Global + Store Override** | Payment, Shipping, Tax, Fulfilment, and Exchange Rate Providers | Configure credentials once globally and share them across stores, or override any provider per store (for example, distinct Stripe accounts for UK Ltd vs. US Inc). |

## Merchant Setup (Backoffice First)

Under **Configuration &amp; Developer**, **Stores** sits at the top as your storefront directory, followed by **Store Settings** (which always configures the currently selected store), **Providers**, **Emails**, and **Webhooks**.

1. Open **Merchello &gt; Stores** and click **Create Store**.
2. Enter a **Display Name** (the **Store Key** auto-slugifies, e.g., `UK Flagship` &rarr; `uk-flagship`, or customize to `uk`, `eu`, `b2b`), select **Store Currency**, **Default Shipping Country**, and **Store Mode**—optionally cloning non-secret settings and templates from an existing store and setting an initial **Hostname**, **Path Prefix**, or **Umbraco Site Root**.
3. Click **Manage** on any store to configure its **General &amp; Access**, **Domains &amp; Routing**, **Catalog &amp; Warehouses**, and **Provider Overrides** tabs:
   - **Tip for local, staging, and production parity:** Leave **Hostname** blank (or `*`) and set **Path Prefix** to `/uk` or `/eu` to create a host-agnostic path-prefix binding that matches any host automatically without per-environment DB edits.
   - Use **Settings** or **Customize Checkout** directly from the store row/header to jump straight into that store's **Store Settings**.
4. Under **Manage &gt; Catalog &amp; Warehouses**, leave toggles off to share the master catalog/warehouses, or enable **Restrict catalog to assigned products** / **Restrict warehouses to assigned** and pick specific items via the Product Picker.
5. Once 2+ active stores exist, the **Active Store** switcher appears pinned at the top of the Merchello sidebar so staff can switch context cleanly—or select **All Stores** when authorized (displaying a **Store** badge column in **Orders** and **Overview**). If **All Stores** is active when visiting **Store Settings**, Merchello displays a store selector rather than silently editing the default store. Workspaces with unsaved changes can intercept switches via the cancelable `merchello:before-store-change` window event, and Backoffice SignalR hubs (`MerchelloPresenceHub`, `MerchelloDataSyncHub`) automatically reconnect scoped with `?storeId=` when the active store changes.
6. Configure **Per-Store Staff Access** under **General &amp; Access** by checking allowed **Umbraco User Groups** (`AllowedUserGroupKeys`). Leaving all unchecked allows all Merchello-authorized staff to access that store.
7. Discount codes (for example `WELCOME10`) are scoped per store, so each regional storefront can run its own discount value and rules under the same promo code without collisions.

## Customizing Checkout Per Store

Every store owns its own checkout experience at both the merchant (no-code) and developer (Razor/CSS) levels:

- **Per-Store Branding &amp; Policies (No Code):** Switch into a store (or click **Customize Checkout** in **Merchello &gt; Stores**) to open **Store Settings &gt; Checkout** and **Policies** for that specific store. Store name, logo, header image/color, logo position, brand colors, heading/body fonts, billing phone requirement, custom analytics script URL, confirmation redirect URL, Order Terms checkbox, and Terms/Privacy policies are all stored per store—with a **Live Checkout Preview** built right into the tab.
- **Per-Store Razor View &amp; Layout Overrides (Developer):** Drop store-specific overrides under `~/Views/Checkout/{storeKey}/` (for example `~/Views/Checkout/uk/SinglePage.cshtml`, `~/Views/Checkout/uk/_Layout.cshtml`, or `~/Views/Checkout/eu/Confirmation.cshtml`). Merchello automatically probes `Checkout/{storeKey}/{ViewName}` first and falls back transparently to shared `~/Views/Checkout/{ViewName}.cshtml` and built-in RCL views.
- **Per-Store CSS Scoping:** The built-in checkout layout stamps `data-store-key="{storeKey}"` on `<body>`, so shared stylesheets can also target individual brands with `body[data-store-key="uk"] { ... }`. See [Customizing Checkout Views](../checkout/checkout-razor.md).

!!! warning "Store-Scoped Inbound Webhooks"
    When using a **Store Override** payment or fulfilment provider (e.g., a separate Stripe account for your EU store), copy the store-scoped webhook URL shown in **Manage &gt; Provider Overrides**:
    `/umbraco/merchello/webhooks/payments/{providerAlias}/{storeKey}`
    so Merchello validates signatures against that exact store's isolated webhook secret.

## Storefront &amp; Umbraco Multi-Root Setup (Developer Guide)

You can wire multiple storefronts using either dedicated Umbraco site roots, host-agnostic path prefixes, or a mix of both:

### Option A: Multiple Umbraco Site Roots (Recommended for Regional Content)

1. In Umbraco **Content**, create a second site root node (for example **UK Store**) alongside your primary root.
2. Right-click the root node &rarr; **Culture and Hostnames**, and assign either a dedicated hostname (`uk.example.com`) or a path prefix (`/uk`).
3. Link the root to its Merchello store in either place:
   - In **Merchello &gt; Stores &gt; Manage &gt; Domains**, select the root in **Umbraco Site Root** (and optionally set **Path Prefix** `/uk` or **Hostname**), **or**
   - Add a **Merchello Store Picker** (`Merchello.PropertyEditorUi.StorePicker`) property to your site root Document Type and select the store on the node.
4. Virtual Merchello routes resolve automatically under the store prefix:
   - Product pages: `/uk/{product-slug}` (products outside a store's restricted catalog automatically return `404` on `/uk/...`).
   - Built-in checkout: `/uk/checkout`, `/uk/checkout/confirmation/{invoiceId}`, `/uk/checkout/post-purchase/{invoiceId}`.
   - Payment completion redirects automatically preserve the `/uk` prefix so confirmation tokens match the store's isolated cookie.

### Option B: Host-Agnostic Path Prefix (No Extra Umbraco Root Required)

For headless frontends, B2B portals, or quick multi-currency checkouts that share one Umbraco content tree:

1. In **Merchello &gt; Stores &gt; Manage &gt; Domains**, leave **Hostname** blank, set **Path Prefix** to `/eu`, and leave **Umbraco Site Root** as *None*.
2. Virtual product pages (`/eu/{product-slug}`) and checkout (`/eu/checkout`) resolve the `eu` store automatically on `localhost`, staging, and production without needing a separate Umbraco root node. If a shopper hits `/eu/checkout` with an empty basket and no Umbraco root exists at `/eu/`, Merchello safely redirects back to `/`.

### Client-Side Store Context, Cookies &amp; Drop-In Widgets

- **Isolated Storefront Cookies:** Non-default stores automatically suffix storefront cookies with `_{storeKey}` (e.g., `merchello_basket_id_uk`, `merchello_currency_uk`, `merchello_shipping_country_uk`, `merchello_confirmation_token_uk`). Single-store sites and the default store keep exact legacy cookie names (`merchello_basket_id`, etc.). Shoppers can open `/` (USD) and `/uk` (GBP) in the same browser with completely independent baskets and currencies.
- **Propagating `X-Merchello-Store` on AJAX Calls:** Because `/api/merchello/storefront/*` and `/api/merchello/checkout/*` endpoints live under `/api/...` (not `/uk/...`), include the `X-Merchello-Store: {storeKey}` header (or `?storeId={storeKey}` query parameter) on client-side API requests:
  - Emit `<meta name="merchello-store" content="@storeKey" />` (and optionally `window.merchelloStore = { storeKey, homeUrl, basketUrl, checkoutUrl }`) in your site layout—Merchello's built-in checkout SPA and `merchello-api.js` read these automatically.
  - Inspect `GET /api/merchello/storefront/context` (with `X-Merchello-Store` or `?storeId=`) to read the resolved `store` object (`id`, `storeKey`, `displayName`, `storeCurrencyCode`, `storeCurrencySymbol`, `pathPrefix`) alongside `country`, `currency`, and `basket`.
- **Drop-In Web Components (`<merchello-mini-cart>`, `<merchello-account-portal>`):** Both widgets auto-detect `<meta name="merchello-store">`, `window.merchelloStore.storeKey`, or `?storeId=`, or you can pass an explicit attribute:

```html
<merchello-mini-cart store-key="uk" checkout-url="/uk/checkout"></merchello-mini-cart>
<merchello-account-portal store-key="uk"></merchello-account-portal>
```

## Developer Customization (C#)

### Scoping Background Work or Custom Services to a Store

```csharp
public class CustomStoreReportJob(
    IMerchelloMultiStoreService multiStoreService,
    IStoreContext storeContext,
    IMerchelloStoreSettingsService storeSettingsService)
{
    public async Task RunForAllStoresAsync(CancellationToken ct)
    {
        var stores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        foreach (var store in stores)
        {
            using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
            {
                var settings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                // Runs completely isolated to `store` (settings, providers, cache keys)
            }
        }
    }
}
```

### Multi-Store AI &amp; Automation

- **`Umbraco.AI`:** Every Merchello Copilot tool accepts optional `storeKey` / `storeId` filtering and enforces per-store User Group access via `IMerchelloAIToolAuthorizer`.
- **`Umbraco.Automate`:** All 36 triggers expose `StoreId` &amp; `StoreKey` outputs with an optional `StoreId` trigger filter (leave blank to match all stores), `MerchelloAutomateAuthorizationMiddleware` enforces per-store User Group access across all 30 actions, and store-targeted actions (such as `Pause Subscription` and `Cancel Subscription`) accept an optional `StoreId` setting using the built-in **Store Picker**.

## Related Guides

- [Markets &amp; Fixed Price Lists](markets-and-price-lists.md)
- [Multi-Language &amp; Localization](multi-language.md)
- [Config Sync, uSync &amp; Deploy](../extending/config-sync-and-devops.md)
- [Permissions &amp; Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
