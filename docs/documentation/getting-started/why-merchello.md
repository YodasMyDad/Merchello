---
title: Why Merchello?
description: Executive and agency overview explaining why teams choose Merchello for enterprise Umbraco 17 LTS, Umbraco 18, and Umbraco 19 ecommerce—with visual proof of Multi-Store, 17 gateways, Drop-In Widgets, Gross VAT, and AI/DevOps readiness.
---

# Why Merchello?

<p class="merch-lead">
  Choosing an ecommerce platform for Umbraco used to force an uncomfortable trade-off: pay recurring per-domain commercial licensing fees, bolt on a separate SaaS platform that breaks editorial workflows, or build custom order plumbing from scratch. <strong>Merchello eliminates that trade-off.</strong>
</p>

Merchello is **100% MIT open-source enterprise ecommerce** built natively for **Umbraco 17 LTS (`2.x`, `.NET 10`)**, **Umbraco 18 (`3.x`, `.NET 10`)**, and **Umbraco 19 (`4.x`, `.NET 11`)**—delivering commercial-grade multi-store, multi-language (28 languages + RTL), fixed-price markets, gross/net tax, multi-gateway subscriptions, component bundles, 21 storefront widgets, 17 payment gateways, AI, automation, and DevOps capabilities directly inside your Umbraco solution with **zero per-domain license costs**.

## How Merchello Fits Together

```mermaid
flowchart LR
    CMS["Umbraco CMS<br/>Content, Media, Members, RBAC"] <--> Core["Merchello Core Engine<br/>Shared EF Core DB (SQLite / SQL Server)"]
    Core --> SF["Storefront Layer<br/>21 Drop-In Widgets, Razor Views,<br/>Headless Catalog API &amp; Built-In /checkout"]
    Core --> OPS["Global Operations<br/>Multi-Store, Markets, 28 Languages + RTL,<br/>17 Gateways, 6 Carriers, 4 Tax Engines, 3PL"]
    Core --> AI["AI &amp; Automation<br/>Umbraco.AI (25 tools),<br/>Umbraco.Automate (36 triggers / 30 actions),<br/>Built-In MCP (91 tools), UCP"]
    Core --> DEV["Agency DevOps<br/>uSync, Umbraco Deploy,<br/>JSON Config Sync, Testing NuGet"]
```

## Five Reasons Agencies &amp; Merchants Choose Merchello

### 1. Zero Commercial License Fees — Unlimited Stores, Domains &amp; Markets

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
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-providers</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![17 Built-In Payment Gateways](../assets/screenshots/backoffice-providers-payments-all.png){ loading=lazy }

<figcaption><strong>17 Built-In Payment Gateways:</strong> Stripe, PayPal, Braintree, WorldPay, Mollie, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, Revolut, Shop Pay, Amazon Pay, Quickpay, Manual/PO, Gift Card, and $0 Free Orders.</figcaption>
</figure>
</div>

### 2. Zero CMS Content-Node Bloat (Dedicated Relational Catalog)

Storing 50,000 SKUs and variant combinations as Umbraco Document nodes slows down backoffice trees, content caches, and deployments. Merchello stores products, variants, add-ons, warehouse stock ledgers, orders, and invoices in dedicated, indexed EF Core tables inside your shared Umbraco database—while rendering clean root-level or localized URLs (`/classic-cotton-tee`, `/de/produkte/baumwoll-tshirt`) and letting editors enrich products with Umbraco **Element Types** and **Media**.

### 3. True Global &amp; European Commerce Out of the Box

- **Multi-Store &amp; Store Switcher:** Manage multiple brands/regions from a pinned Backoffice Active Store Switcher (plus `All Stores` aggregate queue) with per-store currencies, domains, provider overrides, webhooks, and User Group RBAC.
- **Tax-Inclusive (Gross) Pricing + B2B VAT Stripping:** Enter retail VAT-inclusive prices (`£19.99`) with penny-accurate VAT back-out, automatic VAT stripping for authenticated `TaxExempt` B2B accounts, and optional EU OSS/IOSS cross-border dynamic VAT.
- **Fixed Per-Currency Price Lists &amp; Markets:** Pin exact market prices (`£19.99` / `$24.99` / `€22.99`) with zero reverse-FX rounding drift, psychological `.99`/`.95` rounding rules, and Member Group &amp; Segment B2B pricing tiers.
- **28-Language Localization &amp; Native RTL:** Full Backoffice, Checkout, and Storefront Widget parity across all 28 Umbraco languages—including automatic `dir="rtl"` mirroring for Arabic and Hebrew.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Mini-Cart Drawer](../assets/screenshots/storefront-mini-cart-drawer.png){ loading=lazy }

<figcaption><strong>21 Drop-In Storefront Widgets:</strong> Ship live search, slide-over mini-cart, country switchers, product grids, and customer portals in minutes—zero CDN required.</figcaption>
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

- **Multi-Gateway Subscriptions:** Provider-managed recurring billing across **Stripe, PayPal, and Braintree** (not locked to a single gateway), including mixed recurring + one-off carts and self-service portal controls.
- **True Component-Inventory Bundles:** Automatically computes bundle stock from the lowest component warehouse availability, rolls up live COGS, and atomically reserves/allocates every component SKU on checkout and packing slips.
- **B2B Draft Orders, Quotes &amp; DataSync:** Build wholesale quotes with PO numbers, Quote PDFs, timed stock holds, and hosted payment links; migrate products, inventory, customers, and historical orders from Shopify or CSV via the guided **Store Migration Studio**.
- **Enterprise Logistics, GDPR &amp; RBAC:** Priority multi-warehouse routing, flat-rate weight/price/quantity tiers, live rates from UPS/FedEx/DHL/EasyPost/Shipmondo, ShipBob 3PL, Supplier Direct SFTP/FTP/Email fulfilment, 18 granular Umbraco User Group permissions, native store-currency Refund Caps, Art. 15/20 DSAR JSON exports, and Art. 17 PII erasure across 24 tables.

### 5. First-Class AI, Automation &amp; Agency DevOps

- **Native `Umbraco.AI` &amp; `Umbraco.Automate` Companions:** 25 permission-gated Copilot tools, 6 entity adapters, 36 store-aware workflow triggers, 30 actions, and 5 Backoffice pickers.
- **Built-In OAuth 2.1 MCP Server (`2025-11-25`, 91 tools) &amp; UCP:** Connect Claude, ChatGPT, VS Code, or Cursor safely via diff-previewed Backoffice proposals where secrets never touch an LLM.
- **Agency DevOps Ready:** Deterministic zero-PII/zero-secret config sync via `Umbraco.Community.Merchello.uSync`, `Umbraco.Community.Merchello.Deploy`, and **Store Settings &rarr; Config Sync**, plus `Umbraco.Community.Merchello.Testing` fluent builders.

## Platform Comparison at a Glance

| Capability | Merchello (`2.x`/`3.x`) | Commercial Umbraco Commerce | External SaaS (e.g., Shopify) |
| --- | --- | --- | --- |
| **License &amp; Cost** | **MIT Open Source (Free, unlimited stores)** | Paid per-domain commercial license | Monthly SaaS + transaction/app fees |
| **Multi-Store &amp; Markets** | Built-in + Fixed Price Lists + Store Switcher | Built-in (paid per domain/store) | Shopify Plus required for expansion stores |
| **Gross (Tax-Inclusive) &amp; B2B VAT** | Built-in + Avalara, Stripe Tax, TaxJar | Built-in + add-ons | Built-in (limited B2B without Plus) |
| **Languages &amp; RTL** | **28 Umbraco languages + native RTL** | Partial / dictionary-driven | Theme &amp; app dependent |
| **Subscriptions** | **Multi-gateway (Stripe, PayPal, Braintree)** | Stripe-focused | Third-party paid apps |
| **Product Bundles** | **True component warehouse inventory** | Bundle line grouping | Basic / app-dependent |
| **Storefront Widgets &amp; Checkout** | **21 Zero-CDN Widgets + Self-Hosted Checkout** | Checkout add-on | Hosted externally (limited DOM control) |
| **Native Umbraco.AI + Automate + MCP** | **All 3 first-party (91 MCP tools)** | Separate / partial | None (external APIs) |
| **DevOps (`uSync`, `Deploy`, `Testing`)** | **First-party companion packages** | First-party add-ons | Manual / CLI |

## Next Steps

- **Evaluating a switch?** Read [Switching from Umbraco Commerce](migrating-from-umbraco-commerce.md).
- **Ready to test drive?** Follow [Installing Merchello](installation.md) and launch the Starter Site in under 5 minutes.
- **Choosing your frontend architecture?** Compare all 5 build styles in [Choose Your Storefront Approach](ways-to-build.md).
