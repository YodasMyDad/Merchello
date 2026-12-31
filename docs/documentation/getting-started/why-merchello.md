---
title: Why Merchello?
description: Executive and agency overview explaining why teams choose Merchello for enterprise Umbraco 17 LTS, Umbraco 18, and Umbraco 19 ecommerce—with visual proof of Multi-Store, 18 gateways, Drop-In Widgets, Gross VAT, and AI/DevOps readiness.
---

# Why Merchello?

<p class="merch-lead">
  Choosing an ecommerce platform for Umbraco used to force an uncomfortable trade-off: pay recurring per-domain commercial licensing fees, bolt on a separate SaaS platform that breaks editorial workflows, or build custom order plumbing from scratch. <strong>Merchello eliminates that trade-off.</strong>
</p>

Merchello is **100% MIT open-source enterprise ecommerce** built natively for **Umbraco 17 LTS (`2.x`, `.NET 10`)**, **Umbraco 18 (`3.x`, `.NET 10`)**, and **Umbraco 19 (`4.x`, `.NET 11`)**—delivering commercial-grade multi-store, multi-language (28 languages + RTL), fixed-price markets, gross/net tax, multi-gateway subscriptions & `$0` trials, component bundles, Product Reviews, Returns & RMA, Click & Collect, 30 storefront widgets, 18 payment gateways, Compliance Audit Trail, M2M Admin API Keys, Umbraco Search, AI, automation, and DevOps capabilities directly inside your Umbraco solution with **zero per-domain license costs**.

## How Merchello Fits Together

```mermaid
flowchart LR
    CMS["Umbraco CMS\nContent, Media, Members, RBAC"] <--> Core["Merchello Core Engine\nShared EF Core DB (SQLite / SQL Server)"]
    Core --> SF["Storefront Layer\n30 Drop-In Widgets, Razor Views,\nHeadless Catalog API & Built-In /checkout"]
    Core --> OPS["Global Operations\nMulti-Store, Markets, 28 Languages + RTL,\n17 Gateways, 6 Carriers, 4 Tax Engines, 4 Review Providers, 3PL"]
    Core --> AI["AI & Automation\nUmbraco.AI (28 tools / 8 adapters),\nUmbraco.Automate (45 triggers / 32 actions),\nBuilt-In MCP (91 tools), UCP"]
    Core --> DEV["Agency DevOps\nuSync, Umbraco Deploy,\nJSON Config Sync, Umbraco Search, Testing NuGet"]
```

## Five Reasons Agencies & Merchants Choose Merchello

### 1. Zero Commercial License Fees — Unlimited Stores, Domains & Markets

Launch one flagship store or twenty localized regional brands on the same Umbraco installation without paying per-store or per-domain annual license renewals. Every multi-store, multi-language, subscription, gift card, and B2B feature ships under the **MIT license**.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-stores</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Multi-Store Directory with Active Store Switcher](../assets/screenshots/backoffice-stores-list.png){ loading=lazy }

<figcaption><strong>Unlimited Stores, Zero Per-Domain Fees:</strong> Run regional retail brands and B2B portals side by side with isolated currencies, routing, staff RBAC, and provider overrides.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-provider-payments/edit/payments</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![18 Built-In Payment Gateways](../assets/screenshots/backoffice-providers-payments-all.png){ loading=lazy }

<figcaption><strong>18 Built-In Payment Gateways:</strong> Stripe, PayPal, Braintree, WorldPay, Mollie, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, Revolut, Shop Pay, Amazon Pay, Quickpay, TrueLayer, Manual/PO, Gift Card, and $0 Free Orders.</figcaption>
</figure>
</div>

### 2. Zero CMS Content-Node Bloat (Dedicated Relational Catalog)

Storing 50,000 SKUs and variant combinations as Umbraco Document nodes slows down backoffice trees, content caches, and deployments. Merchello stores products, variants, add-ons, warehouse stock ledgers, orders, and invoices in dedicated, indexed EF Core tables inside your shared Umbraco database—while rendering clean root-level or localized URLs (`/classic-cotton-tee`, `/de/produkte/baumwoll-tshirt`) and letting editors enrich products with Umbraco **Element Types** and **Media**.

### 3. True Global & European Commerce Out of the Box

- **Multi-Store & Store Switcher:** Manage multiple brands/regions from a pinned Backoffice Active Store Switcher (plus `All Stores` aggregate queue) with per-store currencies, domains, provider overrides, webhooks, and User Group RBAC.
- **Tax-Inclusive (Gross) Pricing + B2B VAT Stripping:** Enter retail VAT-inclusive prices (`£19.99`) with penny-accurate VAT back-out, automatic VAT stripping for authenticated `TaxExempt` B2B accounts, and optional EU OSS/IOSS cross-border dynamic VAT.
- **Fixed Per-Currency Price Lists & Markets:** Pin exact market prices (`£19.99` / `$24.99` / `€22.99`) with zero reverse-FX rounding drift, psychological `.99`/`.95` rounding rules, and Member Group & Segment B2B pricing tiers.
- **28-Language Localization & Native RTL:** Full Backoffice, Checkout, and Storefront Widget parity across all 28 Umbraco languages—including automatic `dir="rtl"` mirroring for Arabic and Hebrew.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Mini-Cart Drawer](../assets/screenshots/storefront-mini-cart-drawer.png){ loading=lazy }

<figcaption><strong>30 Drop-In Storefront Widgets:</strong> Ship live search, slide-over mini-cart, reviews, back-in-stock waitlists, country switchers, product grids, and customer portals in minutes—zero CDN required.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/checkout (RTL)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Native Arabic RTL Checkout](../assets/screenshots/checkout-rtl-arabic.png){ loading=lazy }

<figcaption><strong>28 Languages &amp; Automatic RTL:</strong> Localized catalog URLs (<code>hreflang</code>), emails, Backoffice workspaces, widgets, and right-to-left checkout out of the box.</figcaption>
</figure>
</div>

### 4. Built-In Operational Depth That Goes Beyond Basic Carts

- **Multi-Gateway Subscriptions, Selling Plans & `$0` Free Trials:** Provider-managed recurring billing across **Stripe, PayPal, and Braintree** (not locked to a single gateway), with Subscribe & Save Selling Plans, `$0` upfront free trials, mixed recurring + one-off carts, and self-service portal controls.
- **Product Reviews, Smart Collections & Back-in-Stock Waitlist:** Collect verified-buyer [Product Reviews](../products/product-reviews.md) natively (or connect Reviews.io, Trustpilot, and Feefo) with JSON-LD rich snippets and photo uploads, automate merchandising with rule-based Smart Collections and Scheduled Sales, and capture demand with Back-in-Stock Waitlist alerts.
- **True Component-Inventory Bundles & Returns/RMA:** Automatically compute bundle stock from the lowest component warehouse availability with atomic deduction at checkout, and run full self-service and Backoffice [Returns & RMA](../orders/returns-and-rma.md) workflows with exchanges, restocking, and store-credit refunds.
- **B2B Draft Orders, Quotes, Feeds & DataSync:** Build wholesale quotes with PO numbers, Quote PDFs, timed stock holds, and hosted payment links; publish product feeds to Google Shopping, OpenAI, Meta, TikTok, and Pinterest; and migrate products, inventory, customers, orders, and reviews from Shopify or CSV via the guided **Store Migration Studio**.
- **Enterprise Logistics, Governance & Security:** Priority multi-warehouse routing, **Click & Collect** local pickup, flat-rate weight/price/quantity tiers, live rates from UPS/FedEx/DHL/EasyPost/Shipmondo, ShipBob 3PL, Supplier Direct SFTP/FTP/Email fulfilment, **M2M Admin API Keys**, domain-wide **Compliance Audit Trail** (~7-year default retention), **22 granular Umbraco User Group permissions**, native store-currency Refund Caps, Art. 15/20 DSAR JSON exports, and Art. 17 PII erasure across 24 tables.

### 5. First-Class AI, Automation, Search & Agency DevOps

- **Native `Umbraco.AI` & `Umbraco.Automate` Companions:** 28 permission-gated Copilot tools, 8 entity adapters, 45 store-aware workflow triggers, 32 actions, and 22 Backoffice pickers.
- **Native `Umbraco.Community.Merchello.Search`:** Plug directly into `Umbraco.Cms.Search.Core` for Examine, Elasticsearch, Typesense, Algolia, or `Umbraco.AI.Search` alongside built-in Database and Lucene BM25 search.
- **Built-In OAuth 2.1 MCP Server (`2025-11-25`, 91 tools) & UCP:** Connect Claude, ChatGPT, VS Code, or Cursor safely via diff-previewed Backoffice proposals where secrets never touch an LLM.
- **Agency DevOps Ready:** Deterministic zero-PII/zero-secret config sync via `Umbraco.Community.Merchello.uSync`, `Umbraco.Community.Merchello.Deploy`, and **Developer → Config Sync**, plus `Umbraco.Community.Merchello.Testing` fluent builders.

## Platform Comparison at a Glance

| Capability | Merchello (`2.x`/`3.x`/`4.x`) | Commercial Umbraco Commerce | External SaaS (e.g., Shopify) |
| --- | --- | --- | --- |
| **License & Cost** | **MIT Open Source (Free, unlimited stores)** | Paid per-domain commercial license | Monthly SaaS + transaction/app fees |
| **Multi-Store & Markets** | Built-in + Fixed Price Lists + Store Switcher | Built-in (paid per domain/store) | Shopify Plus required for expansion stores |
| **Gross (Tax-Inclusive) & B2B VAT** | Built-in + Avalara, Stripe Tax, TaxJar | Built-in + add-ons | Built-in (limited B2B without Plus) |
| **Languages & RTL** | **28 Umbraco languages + native RTL** | Partial / dictionary-driven | Theme & app dependent |
| **Subscriptions & Trials** | **Multi-gateway (Stripe, PayPal, Braintree) + Selling Plans & `$0` Trials** | Stripe-focused | Third-party paid apps |
| **Reviews, Returns/RMA & Click & Collect** | **All built-in (4 review providers, RMA, local pickup)** | Third-party / custom | Paid apps / Plus tiers |
| **Product Bundles** | **True component warehouse inventory** | Bundle line grouping | Basic / app-dependent |
| **Storefront Widgets & Checkout** | **30 Zero-CDN Widgets (13 Web Components + 17 Razor) + Self-Hosted Checkout** | Checkout add-on | Hosted externally (limited DOM control) |
| **Governance, Audit Trail & API Keys** | **22-verb RBAC + Refund Caps + Audit Trail + M2M API Keys** | Partial / custom | Enterprise / Plus tiers |
| **Native Umbraco.AI + Automate + MCP** | **All 3 first-party (91 MCP tools)** | Separate / partial | None (external APIs) |
| **DevOps & Search (`uSync`, `Deploy`, `Search`, `Testing`)** | **First-party companion packages** | First-party add-ons | Manual / CLI |

## Next Steps

- **Evaluating a switch?** Read [Switching from Umbraco Commerce](migrating-from-umbraco-commerce.md).
- **Ready to test drive?** Follow [Installing Merchello](installation.md) and launch the Starter Site in under 5 minutes.
- **Choosing your frontend architecture?** Compare your storefront build paths in [Choose Your Storefront Approach](ways-to-build.md).
