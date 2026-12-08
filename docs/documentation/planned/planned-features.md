---
description: Shipped Pre-v19 parity features and remaining post-parity 4.x roadmap items for Merchello.
---

# Roadmap &amp; Planned Features

Merchello completed its **Pre-v19 Enterprise Parity &amp; Superiority** roadmap across `2.x` (Umbraco 17 LTS) and `3.x` (Umbraco 18) with **zero breaking changes**. Features that were previously scaffolded-only—**Gift Cards**, **Multi-Gateway Subscriptions**, **Customer Account Portal &amp; Saved Addresses**, and **Pluggable Product Search**—are now fully shipped and documented!

## Recently Shipped in `2.x` / `3.x`

| Capability | Status | Documentation |
| --- | --- | --- |
| **Multi-Store Foundation &amp; Store Picker** | **Shipped** | [Multi-Store Guide](../global-commerce/multi-store.md) |
| **Tax-Inclusive (Gross) Pricing &amp; B2B VAT Stripping** | **Shipped** | [Tax Overview](../tax/tax-overview.md) |
| **Markets &amp; Fixed Per-Currency Price Lists** | **Shipped** | [Markets &amp; Price Lists](../global-commerce/markets-and-price-lists.md) |
| **Multi-Language / Localization (`hreflang`, Emails, UI)** | **Shipped** | [Multi-Language Guide](../global-commerce/multi-language.md) |
| **Multi-Gateway Subscriptions (Stripe, PayPal, Braintree)** | **Shipped** | [Subscriptions](../products/subscriptions.md) |
| **Product Bundles (Dynamic Component Floor-Stock)** | **Shipped** | [Product Bundles](../products/bundles.md) |
| **Gift Cards &amp; Split-Tender Store Credit** | **Shipped** | [Gift Cards](../products/gift-cards.md) |
| **Customer Account Portal &amp; Mini-Cart Widgets** | **Shipped** | [Drop-In Widgets](../storefront/drop-in-widgets.md) |
| **Draft Orders &amp; B2B Quotes** | **Shipped** | [Draft Orders &amp; Quotes](../orders/draft-orders-and-quotes.md) |
| **Custom Order Statuses &amp; PDF/CSV/XML Templates** | **Shipped** | [Custom Statuses &amp; Documents](../orders/custom-statuses-and-documents.md) |
| **Composable Discounts (`ALL`/`ANY`/`FUNNEL`, Pools, Tiers)** | **Shipped** | [Discount Engine](../discounts/discounts-overview.md) |
| **Headless Catalog API &amp; Pluggable Search (`Lucene`/`Database`)** | **Shipped** | [Headless Catalog &amp; Search](../products/product-search.md) |
| **Agency DevOps (`uSync`, `Deploy`, JSON Config Sync, `Testing`)** | **Shipped** | [Config Sync &amp; DevOps](../extending/config-sync-and-devops.md) &middot; [Testing](../extending/automated-testing.md) |
| **17 Payment Gateways (incl. Buckaroo, Nets Easy, Opayo, Kustom, Klarna)** | **Shipped** | [Payment Providers](../payments/payment-providers.md) |

---

## Remaining Post-Parity Roadmap (`4.x` / Umbraco v19)

The following scaffolded EF Core capabilities and enterprise differentiators target future `4.x` releases. Full architectural specs live in [`docs/future/`](https://github.com/YodasMyDad/Merchello/tree/main/docs/future).

### Returns / RMA
Line-item self-service and staff RMA workflow (`Return`, `ReturnLineItem`, `ReturnReason` tables already scaffolded) with condition grading, warehouse restocking, restocking fees, and refund/exchange/store-credit resolution.

### Full Domain Audit Trail UI
`AuditTrailEntry` is already actively populated for MCP proposals and GDPR/Customer Merge actions; `4.x` expands this to a domain-wide notification-driven audit stream with a searchable Backoffice timeline viewer.

### Global Config-Driven Rate Limiting v2
Extends the existing `IRateLimiter` / `"downloads"` policy into centralized HTTP middleware with configurable per-route buckets and standard rate-limit headers.

### Beyond-Parity Enterprise Differentiators
Landed-cost DDP duties, automated smart collections, supplier purchase orders, BOPIS (Buy Online Pick Up In Store), carrier label printing, B2B company hierarchies / VIES validation, and risk/fraud rule scoring.

## Related Guides

- [Entity Relationships](../advanced/entity-relationships.md)
- [Factories Reference](../advanced/factories.md)
- [Extension Manager](../extending/extension-manager.md)
