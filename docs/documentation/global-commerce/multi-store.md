---
title: Multi-Store Overview & Backoffice Setup
description: Understand Merchello's Multi-Store architecture, when to use Multi-Store vs. Markets or Multi-Language, how Stores vs. Store Settings and All Stores work in the Backoffice, and how to configure domains, catalog scoping, provider overrides, and per-store RBAC.
---

# Multi-Store Overview & Backoffice Setup

<p class="merch-lead">
  Run unlimited regional brands, country storefronts (UK, EU, US), or separate B2C and B2B portals inside a single Umbraco installation—with zero per-domain license fees and zero UI clutter on single-store sites.
</p>

!!! tip "Looking for storefront routing, Razor views, cookies, AJAX headers & checkout overrides?"
    This page covers the **architecture, mental model, and Backoffice configuration**. Once your stores are created, continue to **[Multi-Store Storefront, Routing & Checkout](multi-store-storefront.md)** for the end-to-end developer guide (Umbraco roots, path prefixes, Razor/SPA wiring, per-store checkout templates, local testing, and troubleshooting).

---

## Multi-Store vs. Markets vs. Multi-Language

Before creating a second store, choose the right tool for your business model—or combine them:

| Requirement | Use **Multi-Language** | Use **Markets & Price Lists** | Use **Multi-Store** |
| --- | :---: | :---: | :---: |
| Translate product names, descriptions, URLs, and emails | **Yes** | No | Optional *(combine with Multi-Language)* |
| Sell from **one** base currency/ledger with exact regional display prices (`£19.99` / `€22.99` / `$24.99`) or B2B Member Group prices | No | **Yes** | Optional *(each store can have its own Markets & Price Lists)* |
| Separate **base accounting currencies** (`GBP` vs `EUR` vs `USD`) and separate financial reporting | No | No | **Yes** |
| Separate **legal entities**, tax registrations, or Gross vs. Net catalog pricing rules | No | Tax display override only | **Yes** |
| Separate **invoice numbering** (`UK-0001` vs `EU-0001`), store branding, email templates, and checkout themes | No | No | **Yes** |
| Separate **payment gateway accounts** (e.g. UK Stripe Ltd vs. US Stripe Inc) or fulfilment credentials | No | No | **Yes** *(Global + Store Overrides)* |
| Separate **catalog subsets**, **warehouse restrictions**, or **regional Backoffice staff permissions** | No | No | **Yes** |

!!! example "Common Enterprise Combination"
    A European brand often creates **two stores**—**UK Retail (`uk`, GBP, Gross VAT)** and **EU Flagship (`eu`, EUR, Gross VAT)**—then enables **[Multi-Language](multi-language.md)** (`de-DE`, `fr-FR`, `nl-NL`) and **[Markets & Fixed Price Lists](markets-and-price-lists.md)** (for B2B wholesale tiers) inside the `eu` store.

---

## Shared vs. Store-Scoped Mental Model

Merchello uses a **shared-core, isolated-operations** model so teams never duplicate product catalogs needlessly while keeping every storefront's finances, orders, and integrations cleanly separated:

| Scope | Entities & Configuration | How It Behaves |
| --- | --- | --- |
| **Shared (with optional Store Allow-Lists)** | Products (`ProductRoot` / `Product`), Warehouses, Customers, Tax Groups, **Search Providers** (system-wide under **Providers → Search**) | Maintain one master catalog, search backend, and inventory pool across all brands, or restrict individual stores to a curated subset of products (`RestrictCatalogToAssignedProducts`) and/or warehouses (`RestrictWarehousesToAssigned`). |
| **Store-Scoped** | **Store Settings** (currency, Gross/Net VAT, branding, checkout theme, policies, invoice prefix, email sender, returns, reviews, UCP, MCP), **Domains & Routing**, **Markets & Price Lists**, **Baskets**, **Invoices & Orders**, **Draft Orders**, **Subscriptions & Selling Plan Groups**, **Gift Cards**, **Discounts & Promo Codes**, **Upsells**, **Abandoned Checkouts**, **Product Reviews & Invitations**, **Back-in-Stock Waitlist**, **URL Redirects & URL Change History**, **Email Templates**, **Outbound Webhooks**, **Custom Order Statuses**, **Document Templates**, **Analytics** | Complete operational and financial isolation per storefront. Two stores can even run identical promo codes (e.g. `WELCOME10`) with completely different rules and values without collisions. |
| **Global Default + Store Override** | **Payment**, **Shipping**, **Tax**, **Fulfilment**, **Exchange Rate**, **Address Lookup**, and **Reviews** Providers *(7 overrideable categories; plus **Search** as Global = **8 total**)* | Configure credentials once under **Global** to share across all stores, or override any of the 7 overrideable provider categories for a specific store with completely isolated encrypted credentials and provider instances. |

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
    Switcher["Sidebar: Active Store Switcher\n(Default Store | UK Flagship | EU B2B | All Stores)"] --> Context["Sends X-Merchello-Store header\non Backoffice API & SignalR calls"]
    Context --> StoresDir["Configuration → Stores\nDirectory: Create, Domains,\nCatalog/Warehouses, Overrides"]
    Context --> Settings["Configuration → Store Settings\nALWAYS edits the active store\n(Headline & Save button show store name)"]
    Context --> Providers["Configuration → Providers\nGlobal Defaults vs. Store Overrides\n(+ Global Search Provider)"]
    Context --> Ops["Sales, Catalog & Analytics\nScoped to active store\n(or Store badge column in All Stores)"]
```

### `Stores` vs. `Store Settings` (Under Configuration)

Under **Merchello → Configuration**, **Stores** sits at the top, followed directly by **Store Settings**:

- **Stores** is your **multi-store directory and routing hub**: create or archive stores, bind domains/path prefixes/Umbraco site roots, restrict catalog products or warehouses using built-in pickers, manage per-store Umbraco User Group access, and inspect or revert provider overrides. Each store row also gives direct **Settings** and **Customize Checkout** shortcuts.
- **Store Settings** always edits the **single store currently selected** in the sidebar **Active Store** switcher:
  - The workspace header and primary save button explicitly name the store you are editing (for example, `Store Settings — UK Flagship` and `Save UK Flagship Settings`), alongside an inline quick-switcher.
  - Saving validates that the payload's `StoreKey` still matches your active store (`409 Conflict` if changed in another tab), preventing accidental cross-store overwrites.
  - *(System-wide Search Providers live under **Merchello → Configuration → Providers → Search** rather than Store Settings, keeping every Store Settings view strictly store-scoped.)*

### Using `All Stores` Mode

Authorized staff with access to 2+ stores (or Umbraco Administrators) see **All Stores** in the sidebar switcher:

- **Read & aggregate views** such as **Overview** and **Orders** show combined cross-store data with a **Store** badge column so operators can triage incoming orders across every storefront from one queue.
- **Store-specific configuration screens** (such as **Store Settings**) refuse to guess a target store when **All Stores** is selected—instead, they show an interactive store picker so you choose the exact store to edit before making changes.

### Safe Store Switching & Live Presence

- **Unsaved changes guard:** Switching stores dispatches a cancelable `merchello:before-store-change` browser event so workspaces with unsaved edits prompt you before discarding changes.
- **Real-time reload & SignalR:** Confirmed switches emit `merchello:store-changed`, reload active workspaces (including **Overview** KPIs), and reconnect Backoffice SignalR hubs (`MerchelloPresenceHub`, `MerchelloDataSyncHub`) scoped with `?storeId=`.

---

## Step-by-Step Backoffice Setup

Follow these steps to add a second (or third) storefront—for example, keeping **Default Store (`default`, USD)** and adding **UK Flagship (`uk`, GBP)** and **EU B2B (`eu`, EUR)**.

### 1. Create the Store

1. Open **Merchello → Configuration → Stores** and click **Create Store**.
2. Fill in the core identity fields:
   - **Display Name:** e.g. `UK Flagship` (the **Store Key** auto-slugifies, e.g. `uk-flagship`, or customize to a short URL-safe key like `uk`).
   - **Store Currency:** Base accounting currency for baskets, invoices, and reporting (e.g. `GBP`). *(Remember: currency locks permanently once the store's first invoice is created.)*
   - **Default Shipping Country:** Initial destination country before a shopper picks one (e.g. `GB`).
   - **Store Mode:** `Simple` (single managed warehouse) or `Advanced` (multi-warehouse, suppliers, 3PL).
   - **Clone Settings From (optional):** Copy settings and templates from an existing store: store settings and policies, branding, discount rule, back-in-stock and UCP settings, email templates with their own texts, custom statuses, and document templates with their PDF settings. Orders, secrets, per-store staff restrictions (`AllowedUserGroupKeys`), and the UCP public address are not copied, so the new store starts open to all Merchello staff until an administrator restricts it.
   - **Initial Routing (optional):** Set a **Hostname**, **Path Prefix** (e.g. `/uk`), **Culture** (e.g. `en-GB`), and/or **Umbraco Site Root** right on creation.

### 2. Configure General Metadata & Staff Access

Click **Manage** on a store to open its four configuration tabs. On **General & Access**:

- Update **Display Name**, **Store Mode**, **Active** status, and **Sort Order** (controls order in the sidebar switcher).
- Administrators can promote a store to **Default Store**. It then serves every address that belongs to no other store.
  - **Orders, carts and customer records stay with their store.** Records from before the shop had several stores belong to the first store (key `default`) and stay there. If that store has a record twice, for example two order statuses with the same alias, the promotion is refused with their names: rename or delete one of the two. Orders and return reasons cannot be renamed or deleted, so they do not stop it: the older of two orders with the same number gets a suffix (`INV-0001-1`) and a staff note with its old number, and two return reasons with the same name become one.
  - **Provider settings change.** The default store always uses the **global** provider settings (payments, shipping, tax, fulfilment), not settings of its own. A store that has settings of its own cannot be promoted, because its payments would go to other accounts. The message names them. Enter its accounts in the global settings, give the other stores their own settings, and revert the store to **Global** on its **Provider Overrides** tab. Then promote it.
  - There is one default store. If an older version left two, **Merchello → Health Checks** reports it, and the store has a button **Make this the only default store**.
- Administrators can **archive** a store that is not the default store. Customers can then no longer reach it, and it can be reactivated later.
  - **What it already sold goes on:** payments, refunds and subscription renewals from the gateway, fulfilment updates, order emails and webhooks, the release of held orders, and the cancellation of unpaid orders so that their stock is free again. The dialog shows how many open orders and active subscriptions there are.
  - **What stops:** product feeds, discount and upsell schedules, abandoned cart and back-in-stock emails, review invitations, gift card reminders and invoice reminders.
  - Cancel the subscriptions first if the store should not renew them any more.
- Under **Per-Store Staff Access**, check which **Umbraco User Groups** (`AllowedUserGroupKeys`) may access this store:
  - **All unchecked (default):** Every staff member with `Merchello.Section` access can work in this store.
  - **One or more groups checked:** Only members of those User Groups (plus Umbraco Administrators) see this store in the switcher or can query its Backoffice APIs. Non-admin users attempting to pass another store's `X-Merchello-Store` header receive **`403 Forbidden`**.

### 3. Bind Domains, Path Prefixes & Umbraco Site Roots

Open **Manage → Domains & Routing** to map incoming storefront traffic to this store:

| Field | Purpose | Example |
| --- | --- | --- |
| **Hostname** | Exact host (with or without port), or leave **blank / `*`** for host-agnostic matching across `localhost`, staging, and production | `uk.brand.com` or *(blank)* |
| **Path Prefix** | Leading URL segment prefix matched on segment boundaries | `/uk`, `/eu`, `/b2b` |
| **Umbraco Site Root** | Dropdown of published/draft Umbraco root Content nodes (`GET /umbraco/api/v1/stores/options`) | `UK Store (/uk)` |
| **Culture** | Optional default culture hint for this domain binding | `en-GB`, `de-DE` |
| **Primary** | Marks the preferred binding when generating store URLs | Enabled |

!!! tip "Zero-Config Parity Across Local, Staging & Production"
    If you use path prefixes (`/uk`, `/eu`), leave **Hostname** blank (or `*`). That single binding works identically on `https://localhost:44350/uk`, `https://staging.brand.com/uk`, and `https://brand.com/uk` without editing database rows per environment.

*(Need help deciding between dedicated hostnames, shared-host path prefixes, Umbraco roots, and the Store Picker property editor? See [Choosing a Routing Topology](multi-store-storefront.md#choosing-your-routing-topology).)*

### 4. Scope Catalog Products & Warehouses (Optional)

Open **Manage → Catalog & Warehouses**:

- **Warehouses:** Leave **Restrict warehouses to assigned list** unchecked to allow all warehouses, or enable it and check the specific warehouses that fulfil orders for this store.
- **Catalog:** Leave **Restrict catalog to assigned products** unchecked to share the full master catalog, or enable it and click **Select Products** to pick products using Merchello's built-in **Product Picker** modal (showing product name, SKU, and product type).
  - Products not assigned to a restricted store are automatically excluded from that store's catalog queries, search results, and virtual product routes (visiting `/uk/{unassigned-slug}` returns **`404 Not Found`**).
  - You can also manage which restricted stores include a product via `GET` / `PATCH /umbraco/api/v1/products/{productRootId}/stores`.
- **Saving:** Only the products, warehouses, domains and details you changed are saved, so products a colleague adds to the store while your page is open stay in it. If you both edit the same detail or domain, the second save is refused and shows the current value.

### 5. Configure Per-Store Settings & Checkout Branding

Click **Settings** or **Customize Checkout** on the store row (or switch into the store via the top-left **Active Store** switcher and open **Store Settings**):

1. **General & Policies → Store & Currency:** Set store identity (`Name`, `Email`, `Phone`, `Address`, `Logo`), canonical `WebsiteUrl`, `InvoiceNumberPrefix` (e.g. `UK-`, `EU-`), `DisplayPricesIncTax`, `PricesIncludeTax` (Gross vs. Net catalog pricing), `ShippingPricesIncludeTax`, and Back-in-Stock Waitlist settings.
2. **Checkout → Appearance / Flow & Recovery** and **General & Policies → Policies & Legal:** Customize header image/color (header text contrast adjusts automatically), logo position/width, brand colors, fonts, `BillingPhoneRequired`, custom analytics script URL, confirmation redirect URL, Order Terms checkbox, and Terms/Privacy policies—checking your changes live in the built-in **Live Checkout Preview**.
3. **Communications → Email Branding & Theme:** Set store-specific `DefaultFromAddress`, `DefaultFromName`, and MJML branding.

### 6. Configure Global vs. Store-Override Providers & Webhooks

Open **Merchello → Configuration → Providers** (**Payments**, **Shipping**, **Tax**, **Fulfilment**, **Exchange Rates**, **Address Lookup**, **Reviews**, and **Search**):

- **Global Defaults:** Configure a provider once globally (for example, your shared Frankfurter FX or ShipBob account) and every store inherits it automatically. (**Providers → Search** is always system-wide/Global and shared across all stores.)
- **Store Overrides:** For Payments, Shipping, Tax, Fulfilment, Exchange Rates, Address Lookup, and Reviews, switch to a specific store (e.g. `UK Flagship`) and save store-specific provider credentials (for example, a UK Stripe merchant account with its own publishable key, secret key, and webhook signing secret). Merchello partitions provider caches by `storeId` and instantiates isolated provider instances so credentials never leak between stores.
- **Editing a shared provider inside one store:** You can change its name, order, on/off switch, payment methods or inventory sync mode for that store and keep the global credentials. **Use the global settings** stays on in the provider's window, and the window shows which settings come from Global without showing their values.
- **Own settings are a complete set:** When you turn **Use the global settings** off, the store uses only the settings you enter there, including test mode for payments. Merchello never fills a gap with a global value, and it refuses to save an incomplete set. Turn it on again to remove the store's own settings.
- **Global changes apply at once:** Stores that use the global settings follow a new key, a new test mode or a removal immediately. If you switch a payment, shipping or fulfilment provider off globally, it is also off in those stores until you switch it on in the store itself. Providers that need no credentials (such as Manual Payment, Gift Cards, Flat Rate and Supplier Direct) always follow the store's own switch.
- **"This store does not use the global settings":** An older version saved this store's row without settings. The store keeps running on the provider's defaults, as before, although the global settings differ. You see this for built-in providers that need no credentials (for example Manual Tax) and for every provider from another package, because Merchello cannot tell whether such a provider really needs a field it calls required. Turn on **Use the global settings** and save to follow the global ones, or fill in every required field and save to keep the store's own settings. The notice then goes away. The [Store Configuration health check](../health-checks/health-checks.md) lists these stores too, and Merchello logs one warning about them when the site starts.
- **"The saved settings cannot be read":** The settings are damaged, or were encrypted with a key this server does not have. Merchello never replaces them with the global ones. A provider that needs credentials does not run in that store until you enter its settings again or choose the global settings.
- **Changing a 3PL account:** While a store has open orders at its current 3PL account, Merchello refuses to switch it between the global account and its own, or to delete its own. Ship, complete or cancel those orders first. You can still replace an expired token in the store's own settings.
- **Fulfilment on a shared warehouse:** The fulfilment provider that you choose on a warehouse or supplier counts for every store, whichever store is selected while you save. Each order then goes through the account of its own store: the store's own one, or else the global one. A store that has neither cannot send, and its paid orders show staff why. When you remove a store's own settings, warehouses and suppliers keep the provider. If no other store has it, Merchello asks you to choose another provider on them first.
    - **A busy store:** Switch the provider off in that store first, so that no new orders are sent. While it is off, Merchello also gets no status updates from it, so ship, complete or cancel the open orders in Merchello yourself. After the change, switch the provider on again. Orders that were paid in the meantime are not sent by themselves: put each one on hold and release it, and Merchello sends it to the new account.
    - **Orders the 3PL refused:** An order that failed because the 3PL refused it (for example because the account is closed) does not block the change. Retry it afterwards and it goes to the new account. An order whose sending timed out may have arrived, so it does block. An order that failed before you upgraded to this version only counts as refused after a single attempt with a refused sign-in.
    - **Deleted invoices:** Their orders do not block the change, unless the 3PL reported a parcel that has neither left nor been cancelled there. The message then names the order at the 3PL. Cancel or finish it in the 3PL's own system, and keep the provider switched on until the next status update.
- **Saved cards belong to the account that saved them:** Stores that use the global settings share the cards customers saved there. A store with its own payment account does not see them.
- **Inspect or Revert:** Under **Stores → Manage → Provider Overrides**, see every provider marked `Global` vs. `Store Override` and click **Revert to Global** to drop a store override. Open orders at the store's own 3PL account block this, as described above.

!!! warning "Webhook URLs per Store"
    For each additional store with its own payment account, and for each one that sends orders to a 3PL, register the **store-scoped webhook URL** shown in **Stores → Manage → Provider Overrides** with your gateway:

    - **Payment webhooks:** `POST /umbraco/merchello/webhooks/payments/{providerAlias}/{storeKey}` *(e.g. `/umbraco/merchello/webhooks/payments/stripe/uk`)*
    - **Fulfilment webhooks:** `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}/{storeKey}`

    Sending a store-override gateway's events to the global `/webhooks/payments/{providerAlias}` endpoint will fail signature validation because Merchello would check against the global secret instead of the store's isolated secret.

    A store that uses the global payment settings needs no payment webhook of its own. The global URL takes the events of every store that uses the global settings. If you already added the store's own URL as a second webhook in the same account, you can keep it: a payment that arrives at both is recorded once. If your gateway gives every webhook URL its own signing secret (Stripe does), enter both secrets in the global settings, separated by a comma.

---

## Admin API, AI, Automate & DevOps in Multi-Store

### Admin API (`/umbraco/api/v1/*`)

- Pass `X-Merchello-Store: {storeKey}` (or store `Guid`, or `?storeId=`) on Admin API requests to target a specific store.
- Pass `X-Merchello-Store: all` on read-only aggregate endpoints (like `GET /orders` or reporting) when your API user has access to 2+ stores.
- Targeting an unknown or archived store returns **`404 Not Found`**; targeting a store outside your User Group's `AllowedUserGroupKeys` returns **`403 Forbidden`**.
- By-ID endpoints for orders, invoices, shipments, payments, and actions enforce store-scope checks (`MatchesStoreScope`) so a request scoped to `uk` cannot read or mutate an `eu` invoice.

### `Umbraco.AI` & `Umbraco.Automate`

- **`Umbraco.Community.Merchello.AI`:** Every Copilot tool accepts optional `storeKey` / `storeId` filtering and enforces per-store User Group access via `IMerchelloAIToolAuthorizer`.
- **`Umbraco.Community.Merchello.Automate`:** All **45** triggers expose `StoreId` and `StoreKey` outputs with an optional `StoreId` trigger filter (leave blank to match all stores), `MerchelloAutomateAuthorizationMiddleware` enforces per-store access across all **32** actions, and store-targeted actions include the built-in **Store Picker**.

### Config Sync (`uSync` & `Deploy`)

- **Core Config Sync (`Developer → Config Sync`):** Exports and imports deterministic, zero-PII, zero-secret JSON configuration per store with dry-run diffs.
- **`Umbraco.Community.Merchello.uSync`:** Persists one file per store under `uSync/v17/Merchello/{storeKey}.config` (`2.x`), `uSync/v18/Merchello/{storeKey}.config` (`3.x`), or `uSync/v19/Merchello/{storeKey}.config` (`4.x`) alongside `{storeKey}.json`, making multi-store promotions from `Dev → Staging → Prod` clean and Git-diffable. Create the stores with the same store keys on the target site first: an import only creates the first store of an empty site, which becomes the default store (see [Config Sync](../extending/config-sync-and-devops.md)).

---

## Next Steps

- **[Multi-Store Storefront, Routing & Checkout](multi-store-storefront.md)** — End-to-end developer guide for Umbraco site roots, path prefixes, Razor/SPA wiring, isolated cookies, per-store checkout Razor overrides, local testing, C# scoping, and troubleshooting.
- [Markets & Fixed Price Lists](markets-and-price-lists.md)
- [Multi-Language & Localization](multi-language.md)
- [Store Settings & Modes](../store-configuration/store-settings.md)
- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Config Sync, uSync & Deploy](../extending/config-sync-and-devops.md)
