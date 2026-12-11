---
title: Multi-Store Overview & Backoffice Setup
description: Understand Merchello's Multi-Store architecture, when to use Multi-Store vs. Markets or Multi-Language, how Stores vs. Store Settings and All Stores work in the Backoffice, and how to configure domains, catalog scoping, provider overrides, and per-store RBAC.
---

# Multi-Store Overview &amp; Backoffice Setup

<p class="merch-lead">
  Run unlimited regional brands, country storefronts (UK, EU, US), or separate B2C and B2B portals inside a single Umbraco installation—with zero per-domain license fees and zero UI clutter on single-store sites.
</p>

!!! tip "Looking for storefront routing, Razor views, cookies, AJAX headers &amp; checkout overrides?"
    This page covers the **architecture, mental model, and Backoffice configuration**. Once your stores are created, continue to **[Multi-Store Storefront, Routing &amp; Checkout](multi-store-storefront.md)** for the end-to-end developer guide (Umbraco roots, path prefixes, Razor/SPA wiring, per-store checkout templates, local testing, and troubleshooting).

---

## Multi-Store vs. Markets vs. Multi-Language

Before creating a second store, choose the right tool for your business model—or combine them:

| Requirement | Use **Multi-Language** | Use **Markets &amp; Price Lists** | Use **Multi-Store** |
| --- | :---: | :---: | :---: |
| Translate product names, descriptions, URLs, and emails | **Yes** | No | Optional *(combine with Multi-Language)* |
| Sell from **one** base currency/ledger with exact regional display prices (`£19.99` / `€22.99` / `$24.99`) or B2B Member Group prices | No | **Yes** | Optional *(each store can have its own Markets &amp; Price Lists)* |
| Separate **base accounting currencies** (`GBP` vs `EUR` vs `USD`) and separate financial reporting | No | No | **Yes** |
| Separate **legal entities**, tax registrations, or Gross vs. Net catalog pricing rules | No | Tax display override only | **Yes** |
| Separate **invoice numbering** (`UK-0001` vs `EU-0001`), store branding, email templates, and checkout themes | No | No | **Yes** |
| Separate **payment gateway accounts** (e.g. UK Stripe Ltd vs. US Stripe Inc) or fulfilment credentials | No | No | **Yes** *(Global + Store Overrides)* |
| Separate **catalog subsets**, **warehouse restrictions**, or **regional Backoffice staff permissions** | No | No | **Yes** |

!!! example "Common Enterprise Combination"
    A European brand often creates **two stores**—**UK Retail (`uk`, GBP, Gross VAT)** and **EU Flagship (`eu`, EUR, Gross VAT)**—then enables **[Multi-Language](multi-language.md)** (`de-DE`, `fr-FR`, `nl-NL`) and **[Markets &amp; Fixed Price Lists](markets-and-price-lists.md)** (for B2B wholesale tiers) inside the `eu` store.

---

## Shared vs. Store-Scoped Mental Model

Merchello uses a **shared-core, isolated-operations** model so teams never duplicate product catalogs needlessly while keeping every storefront's finances, orders, and integrations cleanly separated:

| Scope | Entities &amp; Configuration | How It Behaves |
| --- | --- | --- |
| **Shared (with optional Store Allow-Lists)** | Products (`ProductRoot` / `Product`), Warehouses, Customers, Tax Groups, Search Index | Maintain one master catalog and inventory pool across all brands, or restrict individual stores to a curated subset of products (`RestrictCatalogToAssignedProducts`) and/or warehouses (`RestrictWarehousesToAssigned`). |
| **Store-Scoped** | **Store Settings** (currency, Gross/Net VAT, branding, checkout theme, policies, invoice prefix, email sender, UCP, MCP), **Domains &amp; Routing**, **Markets &amp; Price Lists**, **Baskets**, **Invoices &amp; Orders**, **Draft Orders**, **Subscriptions**, **Gift Cards**, **Discounts &amp; Promo Codes**, **Upsells**, **Abandoned Checkouts**, **Email Templates**, **Outbound Webhooks**, **Custom Order Statuses**, **Document Templates**, **Analytics** | Complete operational and financial isolation per storefront. Two stores can even run identical promo codes (e.g. `WELCOME10`) with completely different rules and values without collisions. |
| **Global Default + Store Override** | **Payment**, **Shipping**, **Tax**, **Fulfilment**, **Exchange Rate**, and **Address Lookup** Providers | Configure credentials once under **Global** to share across all stores, or override any provider for a specific store with completely isolated encrypted credentials and provider instances. |

---

## How the Backoffice Works in Multi-Store Mode

Single-store installations stay completely uncluttered: the sidebar **Active Store** switcher stays hidden until you have **two or more active stores**. Once you create a second store, four UI affordances keep multi-store work unmistakable:

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-stores</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Multi-Store Directory and Active Store Switcher](../assets/screenshots/backoffice-stores-list.png){ loading=lazy }

<figcaption><strong>Stores Directory &amp; Active Store Switcher:</strong> Create regional or B2B stores with isolated currencies, path/domain routing, store modes, and quick Manage/Settings shortcuts.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-orders (All Stores)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![All Stores Aggregate Orders View](../assets/screenshots/backoffice-store-switcher-all-stores.png){ loading=lazy }

<figcaption><strong>All-Stores Aggregate Mode:</strong> Switch the sidebar scope to <strong>All Stores</strong> to triage orders across every regional brand in one queue with Store badges and multi-currency FX totals.</figcaption>
</figure>
</div>

```mermaid
flowchart LR
    Switcher["Sidebar: Active Store Switcher\n(Default Store | UK Flagship | EU B2B | All Stores)"] --> Context["Sends X-Merchello-Store header\non Backoffice API &amp; SignalR calls"]
    Context --> StoresDir["Configuration &gt; Stores\nDirectory: Create, Domains,\nCatalog/Warehouses, Overrides"]
    Context --> Settings["Configuration &gt; Store Settings\nALWAYS edits the active store\n(Headline &amp; Save button show store name)"]
    Context --> Providers["Configuration &gt; Providers\nGlobal Defaults vs. Store Overrides"]
    Context --> Ops["Sales, Catalog &amp; Analytics\nScoped to active store\n(or Store badge column in All Stores)"]
```

### `Stores` vs. `Store Settings` (Under Configuration &amp; Developer)

Under **Merchello &gt; Configuration &amp; Developer**, **Stores** sits at the top, followed directly by **Store Settings**:

- **Stores** is your **multi-store directory and routing hub**: create or archive stores, bind domains/path prefixes/Umbraco site roots, restrict catalog products or warehouses using built-in pickers, manage per-store Umbraco User Group access, and inspect or revert provider overrides. Each store row also gives direct **Settings** and **Customize Checkout** shortcuts.
- **Store Settings** always edits the **single store currently selected** in the sidebar **Active Store** switcher:
  - The workspace header and primary save button explicitly name the store you are editing (for example, `Store Settings — UK Flagship` and `Save UK Flagship Settings`), alongside an inline quick-switcher.
  - Saving validates that the payload's `StoreKey` still matches your active store (`409 Conflict` if changed in another tab), preventing accidental cross-store overwrites.
  - **Exception:** The **Search Providers** tab is **system-wide** (shared across all stores) and displays an explicit scope notice.

### Using `All Stores` Mode

Authorized staff with access to 2+ stores (or Umbraco Administrators) see **All Stores** in the sidebar switcher:

- **Read &amp; aggregate views** such as **Overview** and **Orders** show combined cross-store data with a **Store** badge column so operators can triage incoming orders across every storefront from one queue.
- **Store-specific configuration screens** (such as **Store Settings**) refuse to guess a target store when **All Stores** is selected—instead, they show an interactive store picker so you choose the exact store to edit before making changes.

### Safe Store Switching &amp; Live Presence

- **Unsaved changes guard:** Switching stores dispatches a cancelable `merchello:before-store-change` browser event so workspaces with unsaved edits prompt you before discarding changes.
- **Real-time reload &amp; SignalR:** Confirmed switches emit `merchello:store-changed`, reload active workspaces (including **Overview** KPIs), and reconnect Backoffice SignalR hubs (`MerchelloPresenceHub`, `MerchelloDataSyncHub`) scoped with `?storeId=`.

---

## Step-by-Step Backoffice Setup

Follow these steps to add a second (or third) storefront—for example, keeping **Default Store (`default`, USD)** and adding **UK Flagship (`uk`, GBP)** and **EU B2B (`eu`, EUR)**.

### 1. Create the Store

1. Open **Merchello &gt; Configuration &amp; Developer &gt; Stores** and click **Create Store**.
2. Fill in the core identity fields:
   - **Display Name:** e.g. `UK Flagship` (the **Store Key** auto-slugifies, e.g. `uk-flagship`, or customize to a short URL-safe key like `uk`).
   - **Store Currency:** Base accounting currency for baskets, invoices, and reporting (e.g. `GBP`). *(Remember: currency locks permanently once the store's first invoice is created.)*
   - **Default Shipping Country:** Initial destination country before a shopper picks one (e.g. `GB`).
   - **Store Mode:** `Simple` (single managed warehouse) or `Advanced` (multi-warehouse, suppliers, 3PL).
   - **Clone Settings From (optional):** Copy non-transactional, non-secret settings and templates (email templates, custom statuses, document templates, policies, branding) from an existing store to jump-start setup.
   - **Initial Routing (optional):** Set a **Hostname**, **Path Prefix** (e.g. `/uk`), **Culture** (e.g. `en-GB`), and/or **Umbraco Site Root** right on creation.

### 2. Configure General Metadata &amp; Staff Access

Click **Manage** on a store to open its four configuration tabs. On **General &amp; Access**:

- Update **Display Name**, **Store Mode**, **Active** status, and **Sort Order** (controls order in the sidebar switcher).
- Administrators can promote a store to **Default Store** if needed.
- Under **Per-Store Staff Access**, check which **Umbraco User Groups** (`AllowedUserGroupKeys`) may access this store:
  - **All unchecked (default):** Every staff member with `Merchello.Section` access can work in this store.
  - **One or more groups checked:** Only members of those User Groups (plus Umbraco Administrators) see this store in the switcher or can query its Backoffice APIs. Non-admin users attempting to pass another store's `X-Merchello-Store` header receive **`403 Forbidden`**.

### 3. Bind Domains, Path Prefixes &amp; Umbraco Site Roots

Open **Manage &gt; Domains &amp; Routing** to map incoming storefront traffic to this store:

| Field | Purpose | Example |
| --- | --- | --- |
| **Hostname** | Exact host (with or without port), or leave **blank / `*`** for host-agnostic matching across `localhost`, staging, and production | `uk.brand.com` or *(blank)* |
| **Path Prefix** | Leading URL segment prefix matched on segment boundaries | `/uk`, `/eu`, `/b2b` |
| **Umbraco Site Root** | Dropdown of published/draft Umbraco root Content nodes (`GET /umbraco/api/v1/stores/options`) | `UK Store (/uk)` |
| **Culture** | Optional default culture hint for this domain binding | `en-GB`, `de-DE` |
| **Primary** | Marks the preferred binding when generating store URLs | Enabled |

!!! tip "Zero-Config Parity Across Local, Staging &amp; Production"
    If you use path prefixes (`/uk`, `/eu`), leave **Hostname** blank (or `*`). That single binding works identically on `https://localhost:44350/uk`, `https://staging.brand.com/uk`, and `https://brand.com/uk` without editing database rows per environment.

*(Need help deciding between dedicated hostnames, shared-host path prefixes, Umbraco roots, and the Store Picker property editor? See [Choosing a Routing Topology](multi-store-storefront.md#choosing-your-routing-topology).)*

### 4. Scope Catalog Products &amp; Warehouses (Optional)

Open **Manage &gt; Catalog &amp; Warehouses**:

- **Warehouses:** Leave **Restrict warehouses to assigned list** unchecked to allow all warehouses, or enable it and check the specific warehouses that fulfil orders for this store.
- **Catalog:** Leave **Restrict catalog to assigned products** unchecked to share the full master catalog, or enable it and click **Select Products** to pick products using Merchello's built-in **Product Picker** modal (showing product name, SKU, and product type).
  - Products not assigned to a restricted store are automatically excluded from that store's catalog queries, search results, and virtual product routes (visiting `/uk/{unassigned-slug}` returns **`404 Not Found`**).
  - You can also manage which restricted stores include a product via `GET` / `PUT /umbraco/api/v1/products/{productRootId}/stores`.

### 5. Configure Per-Store Settings &amp; Checkout Branding

Click **Settings** or **Customize Checkout** on the store row (or switch into the store via the top-left **Active Store** switcher and open **Store Settings**):

1. **Store tab:** Set store identity (`Name`, `Email`, `Phone`, `Address`, `Logo`), canonical `WebsiteUrl`, `InvoiceNumberPrefix` (e.g. `UK-`, `EU-`), `DisplayPricesIncTax`, `PricesIncludeTax` (Gross vs. Net catalog pricing), and `ShippingPricesIncludeTax`.
2. **Checkout &amp; Policies tabs:** Customize header image/color (header text contrast adjusts automatically), logo position/width, brand colors, fonts, `BillingPhoneRequired`, custom analytics script URL, confirmation redirect URL, Order Terms checkbox, and Terms/Privacy policies—checking your changes live in the built-in **Live Checkout Preview**.
3. **Email tab:** Set store-specific `DefaultFromAddress`, `DefaultFromName`, and MJML branding.

### 6. Configure Global vs. Store-Override Providers &amp; Webhooks

Open **Merchello &gt; Providers** (Payments, Shipping, Tax, Fulfilment, Exchange Rates, Address Lookup):

- **Global Defaults:** Configure a provider once globally (for example, your shared Frankfurter FX or ShipBob account) and every store inherits it automatically.
- **Store Overrides:** Switch to a specific store (e.g. `UK Flagship`) and save store-specific provider credentials (for example, a UK Stripe merchant account with its own publishable key, secret key, and webhook signing secret). Merchello partitions provider caches by `storeId` and instantiates isolated provider instances so credentials never leak between stores.
- **Inspect or Revert:** Under **Stores &gt; Manage &gt; Provider Overrides**, see every provider marked `Global` vs. `Store Override` and click **Revert to Global** anytime to drop a store override.

!!! warning "Store-Scoped Inbound Webhook URLs Are Mandatory for Store Overrides"
    Whenever a store uses a **Store Override** for a payment or 3PL fulfilment provider, register the **store-scoped webhook URL** shown in **Stores &gt; Manage &gt; Provider Overrides** with your gateway:

    - **Payment webhooks:** `POST /umbraco/merchello/webhooks/payments/{providerAlias}/{storeKey}` *(e.g. `/umbraco/merchello/webhooks/payments/stripe/uk`)*
    - **Fulfilment webhooks:** `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}/{storeKey}`

    Sending a store-override gateway's events to the global `/webhooks/payments/{providerAlias}` endpoint will fail signature validation because Merchello would check against the global secret instead of the store's isolated secret.

---

## Admin API, AI, Automate &amp; DevOps in Multi-Store

### Admin API (`/umbraco/api/v1/*`)

- Pass `X-Merchello-Store: {storeKey}` (or store `Guid`, or `?storeId=`) on Admin API requests to target a specific store.
- Pass `X-Merchello-Store: all` on read-only aggregate endpoints (like `GET /orders` or reporting) when your API user has access to 2+ stores.
- Targeting an unknown or archived store returns **`404 Not Found`**; targeting a store outside your User Group's `AllowedUserGroupKeys` returns **`403 Forbidden`**.
- By-ID endpoints for orders, invoices, shipments, payments, and actions enforce store-scope checks (`MatchesStoreScope`) so a request scoped to `uk` cannot read or mutate an `eu` invoice.

### `Umbraco.AI` &amp; `Umbraco.Automate`

- **`Umbraco.Community.Merchello.AI`:** Every Copilot tool accepts optional `storeKey` / `storeId` filtering and enforces per-store User Group access via `IMerchelloAIToolAuthorizer`.
- **`Umbraco.Community.Merchello.Automate`:** All **36** triggers expose `StoreId` and `StoreKey` outputs with an optional `StoreId` trigger filter (leave blank to match all stores), `MerchelloAutomateAuthorizationMiddleware` enforces per-store access across all **30** actions, and store-targeted actions include the built-in **Store Picker**.

### Config Sync (`uSync` &amp; `Deploy`)

- **Core Config Sync (**Store Settings &gt; Config Sync**):** Exports and imports deterministic, zero-PII, zero-secret JSON configuration per store with dry-run diffs.
- **`Umbraco.Community.Merchello.uSync`:** Persists one file per store under `uSync/v17/Merchello/{storeKey}.config` (`2.x`), `uSync/v18/Merchello/{storeKey}.config` (`3.x`), or `uSync/v19/Merchello/{storeKey}.config` (`4.x`) alongside `{storeKey}.json`, making multi-store promotions from `Dev → Staging → Prod` clean and Git-diffable.

---

## Next Steps

- **[Multi-Store Storefront, Routing &amp; Checkout](multi-store-storefront.md)** — End-to-end developer guide for Umbraco site roots, path prefixes, Razor/SPA wiring, isolated cookies, per-store checkout Razor overrides, local testing, C# scoping, and troubleshooting.
- [Markets &amp; Fixed Price Lists](markets-and-price-lists.md)
- [Multi-Language &amp; Localization](multi-language.md)
- [Store Settings &amp; Modes](../store-configuration/store-settings.md)
- [Permissions &amp; Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Config Sync, uSync &amp; Deploy](../extending/config-sync-and-devops.md)
