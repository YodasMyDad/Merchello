---
description: Shipped Umbraco 17/18/19 platform parity features and remaining post-parity 4.x+ roadmap items for Merchello.
---

# Roadmap &amp; Planned Features

Merchello completed its **Pre-v19 Enterprise Parity &amp; Superiority** roadmap across `2.x` (Umbraco 17 LTS), `3.x` (Umbraco 18), and **`4.x` (`4.7.0`, Umbraco 19 / `.NET 11`)** with **100% feature and EF Core migration parity** and zero breaking changes within each line. Features that were previously scaffolded-only—**Gift Cards**, **Multi-Gateway Subscriptions**, **Customer Account Portal &amp; Saved Addresses**, and **Pluggable Product Search**—are all shipped and documented!

## Shipped in `2.x` / `3.x` / `4.x`

| Capability | Status | Documentation |
| --- | --- | --- |
| **Umbraco 19 &amp; `.NET 11` (`4.x`, Runtime Async, Cookie Auth, `uSync/v19`)** | **Shipped (`4.7.0`)** | [Upgrading to Umbraco 19](../getting-started/upgrading.md#upgrading-to-umbraco-19-v4x) |
| **Multi-Store Foundation &amp; Store Picker** | **Shipped** | [Multi-Store Guide](../global-commerce/multi-store.md) |
| **Tax-Inclusive (Gross) Pricing &amp; B2B VAT Stripping** | **Shipped** | [Tax Overview](../tax/tax-overview.md) |
| **Markets &amp; Fixed Per-Currency Price Lists** | **Shipped** | [Markets &amp; Price Lists](../global-commerce/markets-and-price-lists.md) |
| **Multi-Language / Localization (`hreflang`, Emails, UI)** | **Shipped** | [Multi-Language Guide](../global-commerce/multi-language.md) |
| **Multi-Gateway Subscriptions (Stripe, PayPal, Braintree)** | **Shipped** | [Subscriptions](../products/subscriptions.md) |
| **Product Bundles (Dynamic Component Floor-Stock)** | **Shipped** | [Product Bundles](../products/bundles.md) |
| **Gift Cards &amp; Split-Tender Store Credit** | **Shipped** | [Gift Cards](../products/gift-cards.md) |
| **21 Drop-In Storefront Widgets &amp; Customer Account Portal** | **Shipped** | [Widgets Overview](../widgets/index.md) &middot; [Account Portal](../storefront/drop-in-widgets.md) |
| **Draft Orders &amp; B2B Quotes** | **Shipped** | [Draft Orders &amp; Quotes](../orders/draft-orders-and-quotes.md) |
| **Custom Order Statuses &amp; PDF/CSV/XML Templates** | **Shipped** | [Custom Statuses &amp; Documents](../orders/custom-statuses-and-documents.md) |
| **Returns, Exchanges &amp; Item-Level Refunds (RMA)** | **Shipped** | [Returns &amp; Exchanges (RMA)](../orders/returns-and-rma.md) |
| **Financial, Tax, Cohort &amp; Inventory Analytics (CSV / XLSX)** | **Shipped** | [Reporting &amp; Analytics](../reporting/reporting-overview.md) |
| **Catalog Ops, Cross-Location Inventory &amp; Backorders** | **Shipped** | [Inventory &amp; Stock](../products/inventory-and-stock.md) |
| **Rich &amp; Automated (Smart) Collections** | **Shipped** | [Product Types &amp; Collections](../products/collections-and-categories.md) |
| **Order Ops Cockpit &amp; Configurable Checkout Fields** | **Shipped** | [Orders Overview](../orders/orders-overview.md) &middot; [Checkout Flow](../checkout/checkout-flow.md) |
| **Unified Customer Profile &amp; 24-Field Automated Segments** | **Shipped** | [Customers &amp; Segments](../customers/customer-management.md) |
| **Product SEO: Virtual XML Sitemap, URL History &amp; Explicit Redirects** | **Shipped** | [Product SEO, Redirects &amp; Sitemap](../products/product-seo.md) |
| **Click &amp; Collect (Local Pickup), Guest Order Status, Discount Links &amp; Google Places** | **Shipped** | [Checkout Flow](../checkout/checkout-flow.md) &middot; [Warehouses](../store-configuration/warehouses.md) |
| **Order Attribution (UTMs, Click IDs, Referrer) &amp; Social Feeds (Meta, TikTok, Pinterest)** | **Shipped** | [Orders Overview](../orders/orders-overview.md) &middot; [Reporting &amp; Analytics](../reporting/reporting-overview.md) &middot; [Product Feeds](../product-feeds/product-feeds-overview.md) |
| **Composable Discounts (`ALL`/`ANY`/`FUNNEL`, Pools, Tiers)** | **Shipped** | [Discount Engine](../discounts/discounts-overview.md) |
| **Headless Catalog API, Pluggable Search (`Lucene`/`Database`/`Umbraco Search`) &amp; Backoffice Global Search** | **Shipped** | [Headless Catalog &amp; Search](../products/product-search.md) |
| **Agency DevOps (`uSync`, `Deploy`, JSON Config Sync, `Testing`)** | **Shipped** | [Config Sync &amp; DevOps](../extending/config-sync-and-devops.md) &middot; [Testing](../extending/automated-testing.md) |
| **17 Payment Gateways (incl. Buckaroo, Nets Easy, Opayo, Kustom, Klarna)** | **Shipped** | [Payment Providers](../payments/payment-providers.md) |

---

## Remaining Post-Parity Roadmap (`4.x+`)

The following scaffolded EF Core capabilities and enterprise differentiators target follow-up `4.x+` releases after `4.7.0` platform parity (including native Umbraco Search provider, Umbraco 19 Core Segments integration, and reusable Library block rendering). Full architectural specs live in [`docs/future/`](https://github.com/YodasMyDad/Merchello/tree/main/docs/future).

### Full Domain Audit Trail UI
`AuditTrailEntry` is already actively populated for MCP proposals and GDPR/Customer Merge actions; `4.x+` expands this to a domain-wide notification-driven audit stream with a searchable Backoffice timeline viewer.

### Global Config-Driven Rate Limiting v2
Extends the existing `IRateLimiter` (27+ call sites) and `"downloads"` / `"ucp"` / `"mcp-oauth"` policies into centralized HTTP middleware with configurable per-route buckets, RFC 6585 headers, telemetry, and Redis backend.

### Beyond-Parity Enterprise Differentiators
15 post-parity capabilities in [`v19-enterprise-roadmap.md`](https://github.com/YodasMyDad/Merchello/blob/main/docs/future/v19-enterprise-roadmap.md): deep financial reports, catalog/order bulk ops, backorders, smart collections, cycle counts, supplier purchase orders, BOPIS/local delivery, carrier label printing, store credit wallet, fraud rule engine, M2M Admin API keys, back-in-stock waitlists, server-side CAPI, enterprise B2B hierarchies/VIES, and landed-cost DDP duties.

## Related Guides

- [Entity Relationships](../advanced/entity-relationships.md)
- [Factories Reference](../advanced/factories.md)
- [Extension Manager](../extending/extension-manager.md)
