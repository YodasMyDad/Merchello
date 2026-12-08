---
title: Why Merchello?
description: Executive and agency overview explaining why teams choose Merchello for enterprise Umbraco 17 LTS and Umbraco 18 ecommerce.
---

# Why Merchello?

Choosing an ecommerce platform for Umbraco used to force an uncomfortable trade-off: pay recurring per-domain commercial licensing fees for a CMS-coupled storefront, bolt on a separate SaaS platform that breaks editorial workflows, or build custom order plumbing from scratch.

**Merchello eliminates that trade-off.** It is **100% MIT open-source enterprise ecommerce** built natively for **Umbraco 17 LTS (`2.x`)** and **Umbraco 18 (`3.x`)** on `.NET 10`—delivering commercial-grade multi-store, multi-language, tax, subscription, fulfilment, AI, and DevOps capabilities directly inside your Umbraco solution with zero per-domain license costs.

## How Merchello Fits Together

```mermaid
flowchart LR
    CMS["Umbraco CMS\nContent, Media, Members, RBAC"] <--> Core["Merchello Core Engine\nShared EF Core DB (SQLite / SQL Server)"]
    Core --> SF["Storefront Layer\nRazor Views, Headless Catalog API,\nDrop-In Checkout / Portal / Mini-Cart"]
    Core --> OPS["Operations & Logistics\nMulti-Store, Markets, 17 Gateways,\n6 Carriers, 4 Tax Engines, 3PL"]
    Core --> AI["AI & Automation\nUmbraco.AI (25 tools),\nUmbraco.Automate (36 triggers / 30 actions),\nBuilt-in MCP (63 tools), UCP"]
    Core --> DEV["Agency DevOps\nuSync, Umbraco Deploy,\nJSON Config Sync, Testing NuGet"]
```

## Five Reasons Agencies &amp; Merchants Choose Merchello

### 1. Zero Commercial License Fees — Unlimited Stores, Domains &amp; Markets
Launch one flagship store or twenty localized regional brands on the same Umbraco installation without paying per-store or per-domain annual license renewals. Every multi-store, multi-language, subscription, gift card, and B2B feature ships under the **MIT license**.

### 2. Zero CMS Content-Node Bloat (Dedicated Relational Catalog)
Storing 50,000 SKUs and variant combinations as Umbraco Document nodes slows down backoffice trees, content caches, and deployments. Merchello stores products, variants, add-ons, warehouse stock ledgers, orders, and invoices in dedicated, indexed EF Core tables inside your shared Umbraco database—while rendering clean root-level or localized URLs (`/classic-cotton-tee`, `/de/produkte/baumwoll-tshirt`) and letting editors enrich products with Umbraco **Element Types** and **Media**.

### 3. True Global &amp; European Commerce Out of the Box
- **Multi-Store &amp; Store Picker:** Manage multiple brands/regions from a pinned Backoffice Store Switcher with per-store currencies, domains, provider overrides, webhooks, and User Group RBAC.
- **Tax-Inclusive (Gross) Pricing + B2B VAT Stripping:** Enter retail VAT-inclusive prices (`£19.99`) with penny-accurate VAT back-out, automatic VAT stripping for `TaxExempt` B2B accounts, and optional EU OSS/IOSS cross-border dynamic VAT.
- **Fixed Per-Currency Price Lists &amp; Markets:** Pin exact market prices (`£19.99` / `$24.99` / `€22.99`) with zero reverse-FX rounding drift, plus Member Group &amp; Segment B2B pricing tiers.
- **17 Payment Gateways:** Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, **Buckaroo**, **Nets Easy (Nexi)**, **Opayo**, **Kustom**, **Standalone Klarna**, Manual/PO, Gift Card, and `$0` Free Orders.

### 4. Built-In Operational Depth That Goes Beyond Basic Carts
- **Multi-Gateway Subscriptions:** Provider-managed recurring billing across **Stripe, PayPal, and Braintree** (not locked to a single gateway), including mixed recurring + one-off carts.
- **True Component-Inventory Bundles:** Automatically computes bundle stock from the lowest component warehouse availability and atomically reserves/allocates every component SKU on checkout and packing slips.
- **Enterprise Logistics:** Priority multi-warehouse routing, split shipments, live rates from UPS/FedEx/DHL/EasyPost/Shipmondo, ShipBob 3PL, Supplier Direct SFTP/FTP/Email fulfilment, and an immutable inventory movement ledger.
- **GDPR &amp; RBAC Compliance:** 18 granular Umbraco User Group permissions, native store-currency Refund Caps with anti-split enforcement, Art. 15/20 DSAR JSON exports, and Art. 17 PII erasure across 24 tables.

### 5. First-Class AI, Automation &amp; Agency DevOps
- **Native `Umbraco.AI` &amp; `Umbraco.Automate` Companions:** 25 permission-gated Copilot tools, 6 entity adapters, 36 store-aware workflow triggers, 30 actions, and 5 Backoffice pickers.
- **Built-In OAuth 2.1 MCP Server &amp; UCP:** Connect Claude/ChatGPT/Cursor safely via diff-previewed Backoffice proposals where secrets never touch an LLM.
- **Agency DevOps Ready:** Deterministic zero-PII/zero-secret config sync via `Umbraco.Community.Merchello.uSync`, `Umbraco.Community.Merchello.Deploy`, and `Settings > Config Sync`, plus `Umbraco.Community.Merchello.Testing` fluent builders.

## Platform Comparison at a Glance

| Capability | Merchello (`2.x`/`3.x`) | Commercial Umbraco Commerce | External SaaS (e.g., Shopify) |
| --- | --- | --- | --- |
| **License &amp; Cost** | **MIT Open Source (Free, unlimited stores)** | Paid per-domain commercial license | Monthly SaaS + transaction/app fees |
| **Multi-Store &amp; Markets** | Built-in + Fixed Price Lists + Store Picker | Built-in (paid per domain/store) | Shopify Plus required for expansion stores |
| **Gross (Tax-Inclusive) &amp; B2B VAT** | Built-in + Avalara, Stripe Tax, TaxJar | Built-in + add-ons | Built-in (limited B2B without Plus) |
| **Subscriptions** | **Multi-gateway (Stripe, PayPal, Braintree)** | Stripe-focused | Third-party paid apps |
| **Product Bundles** | **True component warehouse inventory** | Bundle line grouping | Basic / app-dependent |
| **Checkout &amp; Widgets** | **Self-hosted Zero-CDN Checkout, Portal &amp; Mini-Cart** | Checkout add-on | Hosted externally (limited DOM control) |
| **Native Umbraco.AI + Automate + MCP** | **All 3 built-in / first-party** | Separate / partial | None (external APIs) |
| **DevOps (`uSync`, `Deploy`, `Testing`)** | **First-party companion packages** | First-party add-ons | Manual / CLI |

## Next Steps

- **Evaluating a switch?** Read [Switching from Umbraco Commerce](migrating-from-umbraco-commerce.md).
- **Ready to test drive?** Follow [Installing Merchello](installation.md) and launch the Starter Site in under 5 minutes.
- **Building headless?** Jump straight to [Headless &amp; SPA Guide](headless-spa-guide.md) and [Drop-In Widgets](../storefront/drop-in-widgets.md).
