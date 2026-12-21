---
description: Architecture and navigation overview of the Merchello backoffice for Umbraco 17 LTS, Umbraco 18, and Umbraco 19, covering Simple vs Advanced modes, Setup Wizard, cookie auth, all 8 provider families, 6 Store Settings categories (11 tabs), Global Search, Umbraco.AI, and RBAC.
---

# Backoffice Overview

Merchello registers a dedicated **Merchello** section inside Umbraco 17 LTS (`2.x`), Umbraco 18 (`3.x`), and Umbraco 19 (`4.x`), built with TypeScript, Lit web components, Umbraco UI (`@umbraco-ui`), and Vite. On **Umbraco 19**, Merchello's backoffice API client, SignalR hubs (`MerchelloPresenceHub` & `MerchelloDataSyncHub`), and server authorization policies use Umbraco 19's `httpOnly` cookie-based backoffice authentication (`credentials: "include"`, with OpenIddict bearer support preserved for OpenAPI/Management API clients) and wire `UMB_AUTH_SIGNALER_CONTEXT` to keep active backoffice sessions alive.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/overview</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Overview Dashboard](../assets/screenshots/backoffice-overview.png){ loading=lazy }

<figcaption><strong>Overview Dashboard:</strong> Guided Setup Wizard, Getting Started progress checklist, store mode badge, and monthly revenue &amp; catalog KPIs.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/orders/inv-0116</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Order Workspace with SignalR Presence](../assets/screenshots/backoffice-order-detail.png){ loading=lazy }

<figcaption><strong>Routable Workspaces &amp; SignalR Presence:</strong> Full-featured Umbraco v17/v18/v19 workspaces with live editing avatars, contextual actions, and modal pickers.</figcaption>
</figure>
</div>

## Store Modes, Setup Wizard & Upgrade Assistant

- **Setup Wizard (`SetupApiController`):** On fresh installs, configures store identity, mode, currency, tax defaults, shipping origin/rates, and optional seed data — plus a **"Set up with AI"** shortcut to **Store Settings → Integrations & Sync → AI & MCP**. Skipping leaves a dismissible **Getting Started** checklist on **Overview** (which also surfaces **Pending AI Proposals** awaiting review).
- **Upgrade Assistant (`UpgradeApiController`):** On v1.x → v2.x upgrades, `RunMerchMigration` detects the prior schema, preserves **Advanced Mode**, pauses `UnpaidInvoiceExpirationJob` for legacy unpaid invoices, and opens a 4-step guided remediation wizard (see [Upgrading Guide](../getting-started/upgrading.md)).
- **Store Modes:** **Simple Mode** streamlines single-origin stores (shows **Shipping** under **Logistics**, hides **Warehouses**, **Suppliers**, and **Fulfilment Providers**); **Advanced Mode** unlocks multi-warehouse inventory priority, **Warehouses**, **Suppliers**, and 3PL **Fulfilment** (see [Store Settings & Modes](../store-configuration/store-settings.md)).

## Navigation Structure

The **Merchello** sidebar organizes operations into four RBAC-gated Umbraco menu groups (each gated on the exact union of its child items so restricted roles never see empty headings), plus a pinned **Active Store** switcher sidebar app (auto-shown when 2+ active stores exist, with an **All Stores** option for authorized staff). **Overview** and **Health Checks** register as section dashboards.

| Sidebar Group | Items | Purpose |
| --- | --- | --- |
| **Sales (8)** | `Orders`, `Returns`, `Draft Orders`, `Subscriptions`, `Outstanding`, `Abandoned Checkouts`, `Customers`, `Analytics` | Manage orders/invoices/payments/refunds/shipments/explicit-release fulfilment, customer returns & RMA workflows (refunds, store credit, exchanges, restocking), B2B draft orders & payment links, recurring subscriptions, unpaid balances, abandoned checkout recovery, customers/segments/GDPR privacy, and store KPIs |
| **Catalog & Marketing (12)** | `Products`, `Inventory`, `Collections`, `Product Types`, `Filters`, `Markets & Price Lists`, `Discounts`, `Gift Cards`, `Upsells`, `Reviews`, `Product Feeds`, `Import & Export` | Manage products, variants, bundles, variant media, digital files, add-ons, translations, stock levels/movements & Back-in-Stock Waitlist (`Inventory`), collections, types, filters, regional markets & fixed price lists, composable discounts, gift cards, upsells, [product reviews & moderation](../products/product-reviews.md) (`Reviews`), Google/OpenAI feeds, and [DataSync / CSV import-export](../products/product-import-export.md) |
| **Logistics** | `Shipping` *(Simple Mode)* / `Warehouses`, `Suppliers` *(Advanced Mode)* | Single-location rates, origin, and **Click & Collect** pickup settings under `Shipping` in Simple Mode; multi-warehouse stock controls, Click & Collect pickup locations, immutable inventory movement ledger, service regions, shipping options, and supplier management in Advanced Mode |
| **Configuration & Developer (8)** | `Stores`, `Store Settings`, `Providers`, `Emails`, `Webhooks`, `API Keys`, `Audit Trail`, `Notification Handlers` | Multi-store directory (domains/roots, built-in catalog & warehouse pickers, staff access, provider overrides), per-store configuration across **6 categories / 11 tabs** (**Store & Operations**: *Store & Currency*, *Policies & Legal*; **Orders & Documents**: *Order Statuses*, *Document Templates*; **Checkout & Branding**: *Checkout & Appearance* with Live Preview; **Returns & Reviews**: *Returns & RMA*, *Product Reviews*; **Communications**: *Email Branding & Theme*; **Integrations & Sync**: *Universal Commerce (UCP)*, *AI & MCP*, *Config Sync*) plus **Seed Data**, all **8 provider families** under **Providers** (Global Defaults & Store Overrides; Search is system-wide), MJML email templates & previews, HMAC webhooks & delivery logs, headless storefront **API Keys**, immutable compliance **Audit Trail**, and live notification handler discovery |

### Built-In Providers (8 Provider Families / 8 Tabs)

All 8 provider families are managed under **Merchello → Configuration & Developer → Providers**:

- **Payments (17):** Manual, Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, Gift Card, Zero (with payment links, saved methods, connection tests, and webhook simulation)
- **Shipping (6):** Flat Rate, UPS, FedEx, DHL Express, EasyPost, Shipmondo (live carrier rates + warehouse markups/exclusions)
- **Tax (4):** Manual (tax groups, regional rates, shipping tax overrides), Avalara, Stripe Tax, TaxJar
- **Fulfilment (2):** ShipBob, Supplier Direct *(Advanced Mode; sync/webhook log monitoring and connection tests)*
- **Exchange Rates (1):** Frankfurter (ECB rates)
- **Address Lookup (2):** getAddress.io (UK), Google Places (global via Google Places API (New))
- **Search (2 built-in + official companion):** Database (`DatabaseSearchProvider`), Lucene (`LuceneSearchProvider`), plus official `Umbraco.Community.Merchello.Search` (`UmbracoSearchProvider`) *(system-wide; configured under **Providers → Search**)*
- **Reviews (4):** Merchello Built-In (`merchello`), Trustpilot, REVIEWS.io, Feefo *(configured under **Providers → Reviews**)*

## Security, Global Search, Property Editors, Presence & AI

- **Granular RBAC & Refund Caps:** All backoffice API controllers (`MerchelloApiControllerBase`) and `MerchelloPresenceHub` enforce `MerchelloAuthorizationPolicies.SectionAccessMerchello` plus **20** native Umbraco User Group permission verbs (`Merchello.*`, including `Merchello.Reviews.Read` and `Merchello.Reviews.Write`) and store-currency Refund Caps (`MerchelloRefundCap`). Navigation and actions adapt via `GET /umbraco/api/v1/permissions/current` and `Merchello.Condition.Permission` (see [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)).
- **Backoffice Global Search (`Merchello.GlobalSearch`):** Integrates directly with Umbraco's global search bar (`globalSearch` + `searchProvider` + `searchResultItem` manifests in `Client/src/search/manifest.ts`), searching **Products**, **Orders**, **Customers**, **Discounts**, and **Draft Orders** scoped to the active store and filtered by the current user's live RBAC permissions (`Catalog.Read`, `Orders.Read`, `Customers.Read`, `Discounts.Read`).
- **Umbraco Property Editors:** Seven pickers (**Store** [`Merchello.PropertyEditorUi.StorePicker`], **Product**, **Collection**, **Product Type**, **Filter Group**, **Filter Value**, **Google Shopping Category**). All Backoffice screens (Stores, Markets & Price Lists, Product Bundles) use built-in modal pickers and dropdowns rather than raw GUID inputs. The five catalog pickers implement `IDeliveryApiPropertyValueConverter` emitting public-safe DTOs for headless SPAs (see [Headless & SPA Guide](../getting-started/headless-spa-guide.md)).
- **Real-Time Presence:** SignalR (`MerchelloPresenceHub`) shows active editors per entity.
- **Built-In MCP Server:** OAuth 2.1 + PKCE Streamable HTTP MCP server (`/merchello/mcp`) managed in **Store Settings → Integrations & Sync → AI & MCP** with connection self-test, connected app revocation, scoped API keys, OAuth consent (`?mcpAuthorize=...`), field-level diff review (`?mcpProposal=...`), and zero-secret provider handoff (`?mcpHandoff=...`). See [Built-In MCP Server](../ai/mcp-server.md).
- **Native Umbraco.AI Adapters:** Passive `uaiEntityAdapter` manifests (`Client/src/ai/`) for **8** entity types (**Products**, **Orders**, **Returns**, **Subscriptions**, **Customers**, **Discounts**, **Emails**, and **Upsells**; zero runtime dependency on `@umbraco-ai/*`). Install `Umbraco.Community.Merchello.AI` for **3** Context Resource Types, **28** permission-gated Copilot tools (**25** read + **3** guarded staging) across 7 scopes, and `MerchelloKnowledgeSet`; see [Umbraco.AI Integration](../ai/umbraco-ai.md).

## Extending the Backoffice

- **Umbraco Manifests & Extension Points:** Standard manifests under `src/Merchello/Client/src/*/manifest.ts` for sections, workspaces, modals, dashboards, global search, AI/Automate adapters, property editors, and official [Backoffice UI Extension Manifests](../extending/ui-extension-manifests.md) (`merchelloAnalyticsWidget`, `merchelloOrderLineAction`, `merchelloOrderProperty`, `merchelloBulkAction`).
- **Merchello Actions:** Add custom server-side or Lit sidebar/download actions via [`IMerchelloAction`](../advanced/actions-system.md).
- **UI Conventions:** See [docs/internal/backoffice-ui.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/backoffice-ui.md) for UUI primitives, `umb-property` wiring, contrast, and manifest casing (`pathname` vs `pathName`).

## Related Topics

- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md) | [Store Settings & Modes](../store-configuration/store-settings.md) | [Multi-Store](../global-commerce/multi-store.md)
- [Built-In MCP Server](../ai/mcp-server.md) | [Umbraco.AI Integration](../ai/umbraco-ai.md) | [Health Checks](../health-checks/health-checks.md)
- [Actions System](../advanced/actions-system.md) | [Admin API Overview](../api/admin-api.md)
