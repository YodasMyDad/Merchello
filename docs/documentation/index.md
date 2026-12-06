---
description: Enterprise ecommerce for Umbraco 17 LTS (v2) and Umbraco 18 (v3) — quick start, storefront journey, and complete developer documentation for Merchello.
---

# Merchello Documentation

Welcome to **Merchello**, an enterprise ecommerce package for **Umbraco 17 LTS** and **Umbraco 18** (`net10.0`). Merchello runs inside your Umbraco site and database, giving you a full backoffice commerce suite, a self-hosted Light-DOM Lit checkout, native Umbraco.AI integration, and a 12-interface pluggable provider architecture — while leaving your storefront HTML, CSS, and content modelling 100% under your control.

## Choose Your Starting Point

| If you are... | Start here |
| --- | --- |
| **Starting a brand-new store** and want a working storefront to explore or adapt | Install the [Starter Site Template](getting-started/installation.md#option-1-starter-site-template-new-projects) and follow the [Starter Site Walkthrough](getting-started/starter-site-walkthrough.md). |
| **Adding ecommerce to an existing Umbraco site** | [Install the NuGet package](getting-started/installation.md#option-2-nuget-package-existing-project), then follow [Build Your Store](getting-started/build-your-store.md) step by step. |
| **Upgrading from v1.x or moving Umbraco 17 → 18** | Read the [Upgrading Guide (v1.x → v2 / v3)](getting-started/upgrading.md) before updating packages. |

## Quick Start

Merchello ships one dedicated major release line per Umbraco major version. All 6 NuGet packages ship in lockstep on [nuget.org](https://www.nuget.org/packages/Umbraco.Community.Merchello) and [GitHub Releases](https://github.com/YodasMyDad/Merchello/releases):

| Merchello Version | Umbraco CMS | `Umbraco.AI.Core` (optional) | Branch |
| --- | --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `v17/main` *(tracked by `main`)* |
| **`3.x`** | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `v18/main` |

=== "Starter Site Template"

    Includes a complete Umbraco project with Merchello pre-wired, sample Razor views (Home, Category, Product, Basket), ViewComponents, and uSync starter content.

    ```bash
    # Umbraco 17 LTS (replace 2.0.0 with 3.0.0 for Umbraco 18)
    dotnet new install Umbraco.Community.Merchello.StarterSite::2.0.0
    dotnet new merchello-starter -n MyStore
    ```

=== "Existing Umbraco Site"

    Adds the Merchello backoffice section, shared EF Core tables/migrations, REST APIs, virtual product routing, and built-in `/checkout/*` views; you build your own Home, Category, Product, and Basket views.

    ```bash
    # Umbraco 17 LTS (replace 2.0.0 with 3.0.0 for Umbraco 18)
    dotnet add package Umbraco.Community.Merchello --version 2.0.0

    # Optional: Native Umbraco.AI Copilot tools, entity adapters & knowledge set
    dotnet add package Umbraco.Community.Merchello.AI --version 2.0.0
    ```

    Register Merchello in `Program.cs` and add minimal defaults to `appsettings.json`:

    ```csharp
    builder.CreateUmbracoBuilder()
        .AddBackOffice()
        .AddWebsite()
        .AddComposers()
        .AddMerchello()
        .Build();
    ```

    ```json
    {
      "Merchello": {
        "InstallSeedData": true,
        "StoreCurrencyCode": "USD",
        "DefaultShippingCountry": "US"
      }
    }
    ```

## The 5-Step Storefront Journey

Building a custom storefront on Merchello follows five straightforward steps:

```text
1. Install  ──▶  2. Model & Route Products  ──▶  3. Display Prices & Stock  ──▶  4. Wire Basket & Mini-Cart  ──▶  5. Customize Checkout & Go Live
```

1. **[Install Merchello](getting-started/installation.md)** — Add the package, run the Setup Wizard (Simple or Advanced Mode), and optionally load [Seed Data](getting-started/seed-data.md) locally.
2. **[Model & Route Products](getting-started/build-your-store.md)** — Create products in the backoffice, build category pages with `IProductService`, and drop `~/Views/Products/Default.cshtml` for automatic [Product Page Routing](products/product-routing.md).
3. **[Display Prices & Stock](storefront/price-display.md)** — Render tax-inclusive, multi-currency prices and location-aware [Product Availability](storefront/product-availability.md) through `IStorefrontContextService`.
4. **[Wire Basket & Mini-Cart](shopping/basket-api.md)** — Connect Add to Basket, quantity updates, and a header cart badge using `/api/merchello/storefront/basket/*` (or [Basket Service in C#](shopping/basket-service.md)).
5. **[Customize Checkout & Go Live](getting-started/go-live-checklist.md)** — Brand `/checkout` in Store Settings (or extend it with [Razor checkout slots](checkout/checkout-razor.md)), configure live payment/shipping/tax providers, and verify launch readiness.

## Documentation Map

### Onboarding & Storefront

| Section | Covers |
| --- | --- |
| [Getting Started](getting-started/installation.md) | [Installation](getting-started/installation.md), [How Merchello Works](getting-started/project-structure.md), [Build Your Store](getting-started/build-your-store.md), [Starter Site Walkthrough](getting-started/starter-site-walkthrough.md), [Seed Data](getting-started/seed-data.md), [Configuration Reference](getting-started/configuration-reference.md), [Go-Live Checklist](getting-started/go-live-checklist.md), [Upgrading](getting-started/upgrading.md) |
| [Store Configuration](store-configuration/store-settings.md) | Store identity, **Simple vs Advanced Mode & Setup Wizard**, countries/regions, warehouses, suppliers |
| [Products & Catalogue](products/products-overview.md) | Products, variants, add-ons, digital products, collections, filters, inventory, [CSV Import / Export](products/product-import-export.md) |
| [Storefront](storefront/storefront-context.md) | `StorefrontDisplayContext`, tax-inclusive & multi-currency [Price Display](storefront/price-display.md), [Product Availability](storefront/product-availability.md) |
| [Shopping & Cart](shopping/basket-service.md) | `ICheckoutService` basket operations and cookie-backed [Basket API (JavaScript)](shopping/basket-api.md) |
| [Checkout](checkout/checkout-flow.md) | Self-hosted Light-DOM Lit checkout, [Razor views & `data-checkout-slot` injection](checkout/checkout-razor.md), addresses, shipping, discounts, auth, express checkout, abandoned cart recovery |

### Payments, Shipping & Tax

| Section | Covers |
| --- | --- |
| [Payments](payments/payment-system-overview.md) | **10 built-in providers** (Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, Manual), saved methods, refunds, payment links |
| [Shipping](shipping/shipping-overview.md) | **6 built-in providers** (Flat Rate + FedEx, UPS, DHL Express, EasyPost, Shipmondo), order grouping, packages, shipments |
| [Tax](tax/tax-overview.md) | **4 built-in providers** (Manual, Avalara AvaTax, Stripe Tax, TaxJar), tax groups, regional rates, shipping tax (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`) |

### Customers, Orders & Growth

| Section | Covers |
| --- | --- |
| [Customers](customers/customer-management.md) | Customer records, B2B account terms, manual & automated segments |
| [Orders & Invoices](orders/orders-overview.md) | Order lifecycle, invoice editing, manual orders, PDF customer statements |
| [Discounts](discounts/discounts-overview.md) | Percentage, fixed, buy-X-get-Y, free shipping, code & automatic rules, segment targeting |
| [Upsells](upsells/upsells-overview.md) | Inline cross-sells, checkout order bumps, interstitials, post-purchase one-click offers |
| [Multi-Currency](multi-currency/multi-currency-overview.md) | Exchange rate providers (Frankfurter ECB), on-the-fly display conversion, invoice rate locking |
| [Product Feeds](product-feeds/product-feeds-overview.md) & [UCP](ucp/ucp-overview.md) | Google Shopping XML feeds, auto-discounts, Universal Commerce Protocol `v2026-08-25` for AI agents |
| [Umbraco.AI Integration](ai/umbraco-ai.md) | Optional `Umbraco.Community.Merchello.AI` companion package (entity adapters, Copilot tools, knowledge set) |
| [Reporting](reporting/reporting-overview.md) | Sales analytics, KPIs, best sellers, CSV export |

### Operations, Extending & Architecture

| Section | Covers |
| --- | --- |
| [Backoffice UI](backoffice/backoffice-overview.md) | Merchello backoffice workspaces, pickers, SignalR presence, and extending with Umbraco manifests or `IMerchelloAction` |
| [Fulfilment](fulfilment/fulfilment-overview.md) | ShipBob 3PL and Supplier Direct (`OnPaid` / `ExplicitRelease` via Email, FTP, or SFTP) |
| [Email](email/email-overview.md) & [Webhooks](webhooks/webhooks-overview.md) | MJML/Razor email templates, HMAC-signed webhooks, unified outbound delivery & retries |
| [Notifications](notifications/notification-system.md) | Cancelable & post-event notification pipeline with priority ordering |
| [Extending Merchello](extending/extension-manager.md) | `ExtensionManager` (12 plugin interfaces), custom providers, handlers, grouping strategies, feed resolvers |
| [API Reference](api/storefront-api.md) | Storefront, checkout, admin (`/umbraco/api/v1`), webhooks, downloads, [OpenAPI / Swagger](api/openapi-swagger.md) |
| [Platform & Internals](advanced/entity-relationships.md) | [Entity Relationships](advanced/entity-relationships.md), [Factories](advanced/factories.md), [`CrudResult<T>`](advanced/crud-result-pattern.md), [PDF Generation](advanced/pdf-generation.md), [Umbraco EF Core Notes](advanced/umbraco-ef-core.md), [Background Jobs](background-jobs/background-jobs.md), [Caching](caching/caching.md), [Health Checks](health-checks/health-checks.md) |

## Links

- [GitHub Repository](https://github.com/YodasMyDad/Merchello) | [NuGet Package](https://www.nuget.org/packages/Umbraco.Community.Merchello) | [Report an Issue](https://github.com/YodasMyDad/Merchello/issues)
