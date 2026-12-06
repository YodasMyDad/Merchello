# Merchello Documentation

Enterprise ecommerce for **Umbraco v17 LTS & v18** (`net10.0`) with an integrated self-hosted Lit checkout, backoffice management UI, native Umbraco.AI integration, and a 12-interface pluggable provider architecture.

## Version Compatibility & Quick Start

Merchello ships dedicated major release lines per Umbraco major version (all 6 packages ship in lockstep on [nuget.org](https://www.nuget.org/packages/Umbraco.Community.Merchello) and [GitHub Releases](https://github.com/YodasMyDad/Merchello/releases)):

| Merchello Version | Umbraco CMS | `Umbraco.AI.Core` (optional) | Branch |
| --- | --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `v17/main` *(tracked by `main`)* |
| **`3.x`** | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `v18/main` |

```bash
# Option 1: Scaffold a complete starter site (use ::2.0.0 for U17 or ::3.0.0 for U18)
dotnet new install Umbraco.Community.Merchello.StarterSite::2.0.0
dotnet new merchello-starter -n MyStore

# Option 2: Add to an existing Umbraco project (use 2.0.0 for U17 or 3.0.0 for U18)
dotnet add package Umbraco.Community.Merchello --version 2.0.0

# Optional: Native Umbraco.AI integration
dotnet add package Umbraco.Community.Merchello.AI --version 2.0.0
```

> **Upgrading from `v1.0.x`?** See the [Upgrading Guide (v1.x → v2 / v3)](getting-started/upgrading.md) for breaking changes, security defaults, and migration steps.

Register Merchello in `Program.cs` ([starter example](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Program.cs)):

```csharp
builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello()
    .Build();
```

Add core store settings to `appsettings.json` ([full example](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/appsettings.json)):

```json
{
  "Merchello": {
    "InstallSeedData": true,
    "StoreCurrencyCode": "USD",
    "DefaultShippingCountry": "US"
  }
}
```

**Recommended path:** [Installation](getting-started/installation.md) → [Upgrading (v1.x → v2 / v3)](getting-started/upgrading.md) → [Starter Site Walkthrough](getting-started/starter-site-walkthrough.md) → [Project Structure](getting-started/project-structure.md) → [Configuration Reference](getting-started/configuration-reference.md) → [Seed Data](getting-started/seed-data.md).

## Documentation Map

### Storefront & Core

| Section | Covers |
| --- | --- |
| [Getting Started](getting-started/installation.md) | Installation, project layout, configuration, seed data, starter walkthrough |
| [Store Configuration](store-configuration/store-settings.md) | Store settings, countries/regions, warehouses, suppliers |
| [Products & Catalogue](products/products-overview.md) | Products, variants, add-ons, digital products, collections, filters, inventory, CSV sync |
| [Storefront](storefront/storefront-context.md) | `StorefrontDisplayContext`, price display, stock availability |
| [Shopping & Cart](shopping/basket-service.md) | `ICheckoutService` basket operations and storefront basket REST API |
| [Checkout](checkout/checkout-flow.md) | Sessions, addresses, shipping, discounts, auth, express checkout, abandoned recovery |

### Payments, Shipping & Tax

| Section | Covers |
| --- | --- |
| [Payments](payments/payment-system-overview.md) | 10 built-in providers (Manual, Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay), vaulting, refunds, payment links |
| [Shipping](shipping/shipping-overview.md) | Flat-rate and 5 live-rate (UPS, FedEx, DHL Express, EasyPost, Shipmondo) providers, order grouping, packages, shipments |
| [Tax](tax/tax-overview.md) | Tax groups, rates, shipping tax (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`), Manual, Avalara AvaTax, Stripe Tax & TaxJar |

### Customers, Orders & Marketing

| Section | Covers |
| --- | --- |
| [Customers](customers/customer-management.md) | Customer records, account terms, manual & automated segments |
| [Orders & Invoices](orders/orders-overview.md) | Order lifecycle, invoice editing, manual orders, PDF statements |
| [Discounts](discounts/discounts-overview.md) | Percentage, fixed, buy-X-get-Y, free shipping, segment targeting |
| [Upsells](upsells/upsells-overview.md) | Inline cross-sells, order bumps, interstitials, post-purchase one-click offers |
| [Multi-Currency](multi-currency/multi-currency-overview.md) | Exchange rates, on-the-fly display conversion, invoice rate locking |

### Integrations, Extensions & Reference

| Section | Covers |
| --- | --- |
| [Fulfilment](fulfilment/fulfilment-overview.md) | ShipBob 3PL and Supplier Direct (`OnPaid` / `ExplicitRelease`) |
| [Email](email/email-overview.md) & [Webhooks](webhooks/webhooks-overview.md) | MJML/Razor email templates, HMAC-signed webhooks, unified outbound delivery |
| [Notifications](notifications/notification-system.md) | Internal event pipeline, cancelable hooks, priority ordering |
| [Product Feeds](product-feeds/product-feeds-overview.md) & [UCP](ucp/ucp-overview.md) | Google Shopping XML feeds, auto-discounts, Universal Commerce Protocol `v2026-08-25` for AI agents |
| [Umbraco.AI Integration](ai/umbraco-ai.md) | Optional `Umbraco.Community.Merchello.AI` companion package (entity adapters, Copilot tools, knowledge set) |
| [Reporting](reporting/reporting-overview.md) | Sales analytics, KPIs, best sellers, CSV export |
| [Extending Merchello](extending/extension-manager.md) | `ExtensionManager` (12 plugin types), custom providers, handlers, grouping, resolvers |
| [API Reference](api/storefront-api.md) | Storefront, checkout, admin (`/umbraco/api/v1`), webhooks, downloads, [OpenAPI / Swagger](api/openapi-swagger.md) |
| [Platform & Advanced](advanced/factories.md) | Factories, `CrudResult<T>`, [Background Jobs](background-jobs/background-jobs.md), [Caching](caching/caching.md), [Health Checks](health-checks/health-checks.md), actions, EF Core |

## Links

- [GitHub Repository](https://github.com/YodasMyDad/Merchello) | [NuGet Package](https://www.nuget.org/packages/Umbraco.Community.Merchello) | [Report an Issue](https://github.com/YodasMyDad/Merchello/issues)
