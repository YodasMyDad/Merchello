---
description: Architecture and navigation overview of the Merchello backoffice for Umbraco 17 LTS and Umbraco 18, covering Simple vs Advanced modes, Setup Wizard, providers, Umbraco.AI adapters, and section auth.
---

# Backoffice Overview

Merchello registers a dedicated **Merchello** section inside the Umbraco 17 LTS (`2.x`) and Umbraco 18 (`3.x`) backoffice, built with TypeScript, Lit web components, Umbraco UI (`@umbraco-ui`), and Vite.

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

<figcaption><strong>Routable Workspaces &amp; SignalR Presence:</strong> Full-featured Umbraco v17/v18 workspaces with live editing avatars, contextual actions, and modal pickers.</figcaption>
</figure>
</div>

## Store Modes & Initial Setup Wizard

When an admin opens the Merchello section on a fresh store, Merchello presents the **Setup Wizard** (backed by `SetupApiController`) to configure store identity, store mode, currency, tax defaults, shipping origin/rates, and optional sample seed data. Skipping the wizard keeps a dismissible **Getting Started** checklist on the Overview dashboard.

When upgrading an existing **Merchello v1.x** store to **v2.x**, `RunMerchMigration` automatically detects the prior v1 schema, preserves **Advanced Mode**, pauses `UnpaidInvoiceExpirationJob` for pre-upgrade unpaid invoices, and launches the 4-step **Upgrade Assistant** (backed by `UpgradeApiController`) so administrators can fix user group permissions, import `appsettings.json` store settings, encrypt legacy secrets, verify WorldPay/SFTP/webhook hardening, and inspect custom Razor checkout/email overrides. See the [Upgrading Guide](../getting-started/upgrading.md).

Merchello adapts its backoffice navigation to two store modes (see [Store Settings & Modes](../store-configuration/store-settings.md)):

- **Simple Mode:** Streamlined for single-origin stores; replaces Suppliers and Warehouses with a single **Shipping** tree node for managing shipping destinations and rates directly, and hides 3PL fulfilment complexity.
- **Advanced Mode:** Unlocks multi-warehouse inventory priority, **Suppliers**, **Warehouses**, and 3PL **Fulfilment** providers (ShipBob, Supplier Direct, and custom providers).

## Navigation Structure

Clicking the **Merchello** root node opens **Store Configuration** across 5 tabs: **Store** (store mode, currency, default shipping country, display/stock thresholds, invoice reminders, identity), **Policies** (`TermsUrl`, `PrivacyUrl`, rich-text terms/privacy content), **Checkout** (branding, Order Terms, Abandoned Checkout schedules), **Email** (sender and MJML theme), and **UCP** (capabilities, extensions, allowed agents, flow tester), plus the **Seed Data** installer when enabled and not yet installed. The **Health Checks** dashboard is registered at the section level.

| Tree Item | Children / Views | Purpose |
| --- | --- | --- |
| **Orders** | `Outstanding`, `Abandoned Checkouts` | View/edit invoices and orders, process payments/refunds/cancellations, manage shipments, release Supplier Direct orders, export data, track unpaid balances and abandoned cart recovery |
| **Products** | `Upsells`, `Import & Export` | Manage product roots, variants, add-on options, pricing, stock, digital files, Element Type properties, upsell rules & analytics, and Shopify-format [CSV import/export](../products/product-import-export.md) |
| **Customers** | `Customers`, `Segments` | Customer directory (manual creation, editing, B2B tax exemptions & terms), order history, statements, tags, atomic customer merging, GDPR DSAR export & Right-to-Erasure anonymization, and manual or criteria-based segments |
| **Collections** / **Filters** / **Product Types** | - | Catalog merchandising, faceted search filter groups/values, and product classifications |
| **Product Feed** | - | Google Shopping (XML + Promotions) and OpenAI Commerce (`jsonl`/`json`/`csv`/`tsv`) product feeds and custom value resolvers |
| **Analytics** | - | Revenue summaries, order trends, AOV, and product/country breakdowns |
| **Discounts** | - | Promotional and automatic discounts, BOGO, free shipping, eligibility rules, and usage tracking |
| **Shipping** *(Simple Mode)* | - | Single-warehouse shipping destinations, flat-rate options, weight tiers, postcode rules, and live carrier settings |
| **Suppliers** / **Warehouses** *(Advanced Mode)* | - | Supplier records, multi-warehouse locations, direct stock controls & immutable inventory movement ledger, service regions, shipping options, 3PL fulfilment assignment, and stock priority |
| **Emails** | - | Topic-to-MJML email configurations, token browser, live previews, and test sends |
| **Providers** | `Payments`, `Shipping`, `Tax`, `Fulfilment`, `Exchange Rates`, `Address Lookup` | Configure built-in and custom providers in one workspace |
| **Webhooks** | - | Outbound webhook subscriptions, HMAC signing, URL ping/test, and delivery logs |
| **Notifications** | - | Live explorer of discovered Merchello notifications and registered handler priorities |

### Built-In Providers Available in **Providers**

- **Payments (10):** Manual, Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay (including payment links, saved methods, connection tests, and webhook simulation)
- **Shipping (6):** Flat Rate, UPS, FedEx, DHL Express, EasyPost, Shipmondo (live carrier rates + warehouse markups/exclusions)
- **Tax (4):** Manual (tax groups, regional rates, shipping tax overrides), Avalara, Stripe Tax, TaxJar
- **Fulfilment (2):** ShipBob, Supplier Direct *(Advanced Mode; with sync/webhook log monitoring and connection tests)*
- **Exchange Rates (1):** Frankfurter (ECB rates)
- **Address Lookup (1):** getAddress.io

## Security, Property Editors, Presence & Umbraco.AI

- **Granular RBAC & Refund Caps:** All Merchello backoffice API controllers (`MerchelloApiControllerBase`) and the real-time editing hub (`MerchelloPresenceHub`) enforce `MerchelloAuthorizationPolicies.SectionAccessMerchello` plus 18 native Umbraco User Group permission verbs (`Merchello.*`) and store-currency Refund Caps (`MerchelloRefundCap`). Navigation tree items, workspace actions, and modals automatically adapt to the current user's effective permissions via `GET /umbraco/api/v1/permissions/current` and the `Merchello.Condition.Permission` Umbraco extension condition. See [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md).
- **Umbraco Property Editors:** Six picker editors (`Product Picker`, `Collection Picker`, `Product Type Picker`, `Filter Group Picker`, `Filter Value Picker`, `Google Shopping Category Picker`) let editors reference Merchello entities directly on Umbraco document types. The five catalog pickers implement `IDeliveryApiPropertyValueConverter` so Umbraco's Content Delivery API returns clean, public-safe DTOs for headless SPAs (see [Headless & SPA Guide](../getting-started/headless-spa-guide.md)).
- **Real-time Editing Presence:** SignalR presence tracking (`MerchelloPresenceHub`) displays who is actively viewing or editing an entity in the backoffice.
- **Native Umbraco.AI Entity Adapters:** Core Merchello ships passive `uaiEntityAdapter` manifests in `src/Merchello/Client/src/ai/` for **Products**, **Orders**, **Customers**, **Discounts**, **Emails**, and **Upsells** with zero runtime dependency on `@umbraco-ai/*`. Install the optional `Umbraco.Community.Merchello.AI` package to enable Copilot tools, Prompt authoring, and `MerchelloKnowledgeSet`; see [Umbraco.AI Integration](../ai/umbraco-ai.md).

## Extending the Backoffice

- **Umbraco Manifests:** Merchello registers sections, trees, routable workspaces, workspace views, modals, dashboards, AI adapters, and property editors through standard Umbraco manifests (`src/Merchello/Client/src/*/manifest.ts`). Custom extensions follow standard Umbraco 17/18 patterns.
- **Merchello Actions:** Add custom contextual actions (server-side handlers or custom Lit sidebars/downloads) via [`IMerchelloAction`](../advanced/actions-system.md).
- **UI Conventions:** See the internal [Backoffice UI/UX Guide](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/backoffice-ui.md) for Umbraco/UUI primitive rules, `umb-property` dataset wiring, status badge contrast, and manifest casing (`pathname` vs `pathName`).

## Related Topics

- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [GDPR, Privacy & Merging](../customers/gdpr-and-privacy.md)
- [Store Settings & Modes](../store-configuration/store-settings.md)
- [Umbraco.AI Integration](../ai/umbraco-ai.md)
- [Product Import / Export (CSV)](../products/product-import-export.md)
- [Health Checks](../health-checks/health-checks.md)
- [Actions System](../advanced/actions-system.md)
- [Admin API Overview](../api/admin-api.md)
