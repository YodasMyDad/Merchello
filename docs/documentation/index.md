# Merchello Documentation

Enterprise ecommerce for **Umbraco v17+** (`net10.0`) with an integrated Shopify-style checkout, backoffice management UI, and a 12-interface pluggable provider architecture.

## Quick Start

Merchello ships as two NuGet packages in lockstep on [nuget.org](https://www.nuget.org/packages/Umbraco.Community.Merchello) (latest version on [GitHub Releases](https://github.com/YodasMyDad/Merchello/releases)):

```bash
# Option 1: Scaffold a complete starter site
dotnet new install Umbraco.Community.Merchello.StarterSite::<version>
dotnet new merchello-starter -n MyStore

# Option 2: Add to an existing Umbraco v17+ project
dotnet add package Umbraco.Community.Merchello --version <version>
```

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

**Recommended path:** [Installation](getting-started/installation.md) → [Starter Site Walkthrough](getting-started/starter-site-walkthrough.md) → [Project Structure](getting-started/project-structure.md) → [Configuration Reference](getting-started/configuration-reference.md) → [Seed Data](getting-started/seed-data.md).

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
| [Payments](payments/payment-system-overview.md) | 6 built-in providers (Manual, Stripe, PayPal, Braintree, WorldPay, Amazon Pay), vaulting, refunds, payment links |
| [Shipping](shipping/shipping-overview.md) | Flat-rate and live-rate (UPS, FedEx) providers, order grouping, packages, shipments |
| [Tax](tax/tax-overview.md) | Tax groups, rates, shipping tax (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`), Manual & Avalara |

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
| [Product Feeds](product-feeds/product-feeds-overview.md) & [UCP](ucp/ucp-overview.md) | Google Shopping XML feeds, auto-discounts, Universal Commerce Protocol for AI agents |
| [Reporting](reporting/reporting-overview.md) | Sales analytics, KPIs, best sellers, CSV export |
| [Extending Merchello](extending/extension-manager.md) | `ExtensionManager` (12 plugin types), custom providers, handlers, grouping, resolvers |
| [API Reference](api/storefront-api.md) | Storefront, checkout, admin (`/umbraco/api/v1`), webhooks, downloads, [OpenAPI / Swagger](api/openapi-swagger.md) |
| [Platform & Advanced](advanced/factories.md) | Factories, `CrudResult<T>`, [Background Jobs](background-jobs/background-jobs.md), [Caching](caching/caching.md), [Health Checks](health-checks/health-checks.md), actions, EF Core |

## Links

- [GitHub Repository](https://github.com/YodasMyDad/Merchello) | [NuGet Package](https://www.nuget.org/packages/Umbraco.Community.Merchello) | [Report an Issue](https://github.com/YodasMyDad/Merchello/issues)
