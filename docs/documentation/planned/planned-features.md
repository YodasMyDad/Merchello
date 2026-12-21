---
description: Shipped Umbraco 17/18/19 platform parity features and remaining post-parity 4.x+ roadmap items for Merchello.
---

# Roadmap & Planned Features

Merchello ships across `2.x` (Umbraco 17 LTS, `.NET 10`), `3.x` (Umbraco 18, `.NET 10`), and **`4.x` (Umbraco 19, `.NET 11`)** with **100% feature and EF Core migration parity** and zero breaking changes within each line. All core enterprise commerce modules—including Gift Cards, Multi-Gateway Subscriptions & Subscribe & Save, Customer Account Portal, Returns & Exchanges (RMA), Product Reviews, Compliance Audit Trail, Built-In MCP Server, `Umbraco.AI`, `Umbraco.Automate`, and `Umbraco.Community.Merchello.Search`—are shipped and documented.

## Shipped in `2.x` / `3.x` / `4.x`

| Capability | Status | Documentation |
| --- | --- | --- |
| **Umbraco 19 & `.NET 11` (`4.x`, Runtime Async, Cookie Auth, `uSync/v19`)** | **Shipped (`4.x`)** | [Upgrading to Umbraco 19](../getting-started/upgrading.md#upgrading-to-umbraco-19-v4x) |
| **Simple Mode & Click & Collect (Local Pickup)** | **Shipped** | [Store Settings](../store-configuration/store-settings.md) · [Checkout Flow](../checkout/checkout-flow.md) · [Warehouses](../store-configuration/warehouses.md) |
| **Multi-Store Foundation & Store Picker** | **Shipped** | [Multi-Store Guide](../global-commerce/multi-store.md) |
| **Tax-Inclusive (Gross) Pricing & B2B VAT Stripping** | **Shipped** | [Tax Overview](../tax/tax-overview.md) |
| **Markets & Fixed Per-Currency Price Lists** | **Shipped** | [Markets & Price Lists](../global-commerce/markets-and-price-lists.md) |
| **Multi-Language / Localization (28 Languages, RTL, `hreflang`, Emails, UI)** | **Shipped** | [Multi-Language Guide](../global-commerce/multi-language.md) |
| **Product Reviews & 4 Providers (Merchello, Trustpilot, Feefo, Reviews.io)** | **Shipped** | [Product Reviews](../products/product-reviews.md) · [Custom Review Providers](../extending/creating-review-providers.md) |
| **Built-In MCP Server (OAuth 2.1 + PKCE, 91 Tools, Guarded Proposals)** | **Shipped** | [Built-In MCP Server](../ai/mcp-server.md) |
| **`Umbraco.AI` Integration (8 Entity Adapters, 28 RBAC Tools, 7 Scopes)** | **Shipped** | [Umbraco.AI Integration](../ai/umbraco-ai.md) |
| **`Umbraco.Automate` Integration (45 Store-Aware Triggers, 32 Actions)** | **Shipped** | [Umbraco.Automate Integration](../automation/index.md) |
| **Universal Commerce Protocol (UCP v2026-08-25)** | **Shipped** | [Universal Commerce Protocol](../ucp/ucp-overview.md) |
| **Universal Multi-Entity DataSync (CSV / Shopify API Import & Export)** | **Shipped** | [DataSync (Import, Export & Shopify)](../products/product-import-export.md) |
| **Multi-Gateway Subscriptions (Stripe, PayPal, Braintree), Subscribe & Save & $0 Trials** | **Shipped** | [Subscriptions](../products/subscriptions.md) |
| **Product Bundles (Dynamic Component Floor-Stock)** | **Shipped** | [Product Bundles](../products/bundles.md) |
| **Gift Cards, Split-Tender & 1-Click Store Credit** | **Shipped** | [Gift Cards](../products/gift-cards.md) |
| **30 Storefront Components (13 Web Components + 17 Razor ViewComponents + 8 TagHelpers) & Customer Account Portal** | **Shipped** | [Widgets Overview](../widgets/index.md) · [Account Portal](../storefront/drop-in-widgets.md) |
| **Draft Orders & B2B Quotes** | **Shipped** | [Draft Orders & Quotes](../orders/draft-orders-and-quotes.md) |
| **Custom Order Statuses & PDF/CSV/XML Templates** | **Shipped** | [Custom Statuses & Documents](../orders/custom-statuses-and-documents.md) |
| **Returns, Exchanges & Item-Level Refunds (RMA)** | **Shipped** | [Returns & Exchanges (RMA)](../orders/returns-and-rma.md) |
| **Financial, Tax, Cohort & Inventory Analytics (CSV / XLSX)** | **Shipped** | [Reporting & Analytics](../reporting/reporting-overview.md) |
| **Catalog Ops, Cross-Location Inventory, Backorders & Back-in-Stock Waitlist** | **Shipped** | [Inventory & Stock](../products/inventory-and-stock.md) |
| **Rich & Automated (Smart) Collections** | **Shipped** | [Product Types & Collections](../products/collections-and-categories.md) |
| **Order Ops Cockpit, Configurable Checkout Fields, Guest Order Status, Discount Links & Google Places** | **Shipped** | [Orders Overview](../orders/orders-overview.md) · [Checkout Flow](../checkout/checkout-flow.md) |
| **Unified Customer Profile & 24-Field Automated Segments** | **Shipped** | [Customers & Segments](../customers/customer-management.md) |
| **Product SEO: Virtual XML Sitemap, URL History & Explicit Redirects** | **Shipped** | [Product SEO, Redirects & Sitemap](../products/product-seo.md) |
| **Order Attribution (UTMs, Click IDs, Referrer) & Social Feeds (Meta, TikTok, Pinterest)** | **Shipped** | [Orders Overview](../orders/orders-overview.md) · [Reporting & Analytics](../reporting/reporting-overview.md) · [Product Feeds](../product-feeds/product-feeds-overview.md) |
| **Scoped M2M Admin API Keys (`mk_live_*`), 73 Rich Webhook Topics & Circuit Breaker** | **Shipped** | [Admin API](../api/admin-api.md) · [Outbound Webhooks](../webhooks/webhooks-overview.md) |
| **Domain-Wide Compliance Audit Trail & CSV/JSON/PDF Exports** | **Shipped** | [Compliance Audit Trail](../store-configuration/audit-trail.md) |
| **Composable Discounts (`ALL`/`ANY`/`FUNNEL`, Pools, Tiers & Scheduled Price Sales)** | **Shipped** | [Discount Engine](../discounts/discounts-overview.md) |
| **Headless Catalog API, Pluggable Search (`Lucene`/`Database`/`Umbraco.Community.Merchello.Search`) & Backoffice Global Search** | **Shipped** | [Headless Catalog & Search](../products/product-search.md) |
| **Agency DevOps (`uSync`, `Deploy`, JSON Config Sync, `Testing`)** | **Shipped** | [Config Sync & DevOps](../extending/config-sync-and-devops.md) · [Testing](../extending/automated-testing.md) |
| **17 Payment Gateways (incl. Buckaroo, Nets Easy, Opayo, Kustom, Klarna)** | **Shipped** | [Payment Providers](../payments/payment-providers.md) |

---

## Remaining Post-Parity Roadmap (`4.x+`)

The following optional capabilities and enterprise differentiators target follow-up `4.x+` releases. While `Umbraco.Community.Merchello.Search` is already shipped today for Examine-backed product search, deeper Umbraco 19 core platform integrations — including Umbraco 19's built-in core Search abstractions, Core Segments integration, and reusable Library block rendering — remain follow-up `4.x+` items. Full architectural specs live in [`docs/future/`](https://github.com/YodasMyDad/Merchello/tree/main/docs/future).

### Global Config-Driven Rate Limiting v2
Extends the existing `IRateLimiter` (63 guarded checks / 73 `TryAcquire` calls across 36 classes) and `"downloads"` / `"ucp"` / `"mcp-oauth"` / `"mcp"` ASP.NET Core policies into centralized HTTP middleware with configurable per-route buckets, RFC 6585 headers, telemetry, and Redis backend.

### On-Demand Enterprise Backlog
Optional demand-driven enterprise capabilities tracked in [`v19-enterprise-roadmap.md`](https://github.com/YodasMyDad/Merchello/blob/main/docs/future/v19-enterprise-roadmap.md): cycle counts, supplier purchase orders, carrier label printing, fraud rule engine, server-side CAPI, enterprise B2B hierarchies/VIES, and landed-cost DDP duties.

## Related Guides

- [Entity Relationships](../advanced/entity-relationships.md)
- [Factories Reference](../advanced/factories.md)
- [Extension Manager](../extending/extension-manager.md)
