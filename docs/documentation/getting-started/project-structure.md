# Project Structure and Architecture

## Solution Projects

| Project | Role |
| --- | --- |
| [Merchello.Core](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core) | Domain models, `MerchelloDbContext`, services, 25 factories, providers, notifications, and hosted jobs. No dependency on Umbraco's web/UI layer. |
| [Merchello.Core.Sqlite](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.Sqlite) & [Merchello.Core.SqlServer](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.SqlServer) | Provider-specific EF Core migrations and composers (shipped transitively with `Umbraco.Community.Merchello`). |
| [Merchello](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello) | Umbraco web host / RCL: `Startup.AddMerchello()`, controllers, routing, checkout/email Razor views, SignalR hubs, and Lit/Vite backoffice UI. |
| [Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) | Example Umbraco v17 storefront and source for [Merchello.StarterSite.Template](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.StarterSite.Template) (regenerated via [prepare-starter-template.ps1](https://github.com/YodasMyDad/Merchello/blob/main/scripts/prepare-starter-template.ps1)). |

Supporting repo projects: `Merchello.ActionExamples` (example `IMerchelloAction` plugin), `Merchello.ArchitectureAnalyzers` (Roslyn rules), and `Merchello.Tests` (xUnit/Moq/Shouldly suite).

### Merchello.Core Layout

```text
Merchello.Core/
  Accounting/       Invoices, credit notes, reminders, statements
  Actions/          IMerchelloAction abstractions
  AddressLookup/    Address autocomplete providers
  Caching/          ICacheService, MerchelloCacheRefresher
  Checkout/         Basket, checkout session, order grouping, abandoned cart
  Customers/        Customers, segments, criteria evaluator
  Data/             MerchelloDbContext, migrations, DbSeeder
  Developer/        Notification discovery diagnostics
  DigitalProducts/  HMAC download tokens, delivery links
  Discounts/        Discount engine, BuyXGetY calculator
  Email/            Email config, token resolver, MJML compiler
  ExchangeRates/    Currency conversion providers (Frankfurter)
  Fulfilment/       3PL submission, status sync, ShipBob, Supplier Direct
  HealthChecks/     Built-in store diagnostics
  Locality/         Countries, subdivisions, Address model, ILocalityCatalog
  Notifications/    Cancelable & post-event notification pipeline
  Payments/         Payment lifecycle, providers, vaulting, idempotency
  ProductFeeds/     Google Shopping XML feeds, auto-discounts
  ProductSync/      Shopify-format CSV import/export
  Products/         ProductRoots, variants, options, collections, filters, inventory
  Protocols/        Universal Commerce Protocol (UCP) for AI agents
  Reporting/        Sales analytics, KPIs, best sellers
  Settings/         Backoffice-persisted store configuration (MerchelloStore)
  Shared/           CrudResult<T>, MerchelloSettings, ExtensionManager, rate limiter
  Shipping/         Flat-rate & live-rate providers, quotes, cost resolver, shipments
  Storefront/       StorefrontContextService, StorefrontDisplayContext
  Suppliers/        Supplier entities & services
  Tax/              Tax groups/rates, ITaxOrchestrationService, shipping tax
  Upsells/          Upsell rules, engine, analytics, post-purchase
  Warehouses/       Warehouses, service regions, stock, provider configs, supplier DTOs
  Webhooks/         OutboundDelivery, HMAC signing, topic registry
```

*(Scaffolded planned folders `Auditing/`, `GiftCards/`, `Returns/`, `Search/`, `Stores/`, and `Subscriptions/` also exist; see [Coming Soon](../planned/planned-features.md).)*

Feature folders are created only when needed and follow one layout: `Dtos/` (`*Dto`), `Extensions/`, `Factories/`, `Mapping/` (custom, no AutoMapper), `Models/` (internal domain types), and `Services/{Interfaces,Parameters}/`.

### Merchello (Web Layer) Layout

```text
Merchello/
  App_Plugins/Merchello/Views/  Built-in Checkout & Email Razor views
  Client/                       TypeScript/Lit/Vite backoffice UI + public checkout scripts
  Composers/                    Umbraco composers
  Controllers/                  Backoffice (/umbraco/api/v1) & storefront/checkout/UCP APIs
  Email/                        Razor email renderer & MJML helpers
  Extensions/                   View, media, and TipTap helpers
  Factories/                    MerchelloPublishedElementFactory
  Filters/                      CheckoutExceptionFilter, Swagger security filters
  Middleware/                   MerchelloStartupFilter, UCP auth, Google auto-discount
  Models/                       MerchelloProductViewModel, MerchelloPublishedProduct, checkout models
  Presence/                     Real-time backoffice editing presence (SignalR)
  Routing/                      ProductContentFinder, CheckoutContentFinder
  Services/                     Web-layer services & DTO mappers
  Startup.cs                    Single AddMerchello(pluginAssemblies) entry point
  Styles/                       Tailwind checkout stylesheet source
  Tax/                          Web-layer tax helpers
  wwwroot/App_Plugins/Merchello Built backoffice bundle & static checkout assets
```

### Merchello.Site (Starter Store) Layout

```text
Merchello.Site/
  Basket/           BasketController, Basket partial model
  Category/         CategoryController, Category & CategoryPageViewModel
  Home/             HomeController, Home partial model (BestSellers)
  Shared/           BaseController, ViewComponents (ProductBox, ProductFilters, etc.), extensions
  Views/            Website.cshtml, Home, Basket, Category, Products/{Default,Partials}, Emails/
  uSync/v17/        Pre-exported content, document types, and data types
  Program.cs        Standard Umbraco host calling .AddMerchello()
  appsettings.json  Full configuration example
```

## Architecture Principles

### Layering & Dependency Direction

Dependencies flow inward only: `Your Site (Merchello.Site) → Merchello → Merchello.Core`. When Core needs a web capability (such as Razor rendering or media URL resolution), Core defines the interface and `Merchello` provides the implementation.

- **Controllers:** HTTP orchestration only — no business logic, no `DbContext`.
- **Services:** Business logic and `EFCoreScope` data access using RORO parameter objects; queries return entities directly, mutations return `CrudResult<T>`.
- **Factories:** All domain entity creation (25 singleton factories registered in `Startup.cs`; never `new Entity {}`).

```csharp
// Query returns entities directly
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId],
    MinPrice = 10m,
    OrderBy = ProductOrderBy.PriceAsc,
    CurrentPage = 1,
    AmountPerPage = 12
});

// Mutation returns CrudResult<T>
var result = await productService.CreateProductRoot(createDto, cancellationToken);
if (!result.Success) { /* inspect result.Messages */ }
```

### Pluggable Provider Architecture

`ExtensionManager` discovers **12 plugin interfaces** in `Startup.DiscoverProviderAssemblies()` (pass external assemblies to `AddMerchello(pluginAssemblies)` if not loaded at startup):

| Interface | Built-in Implementations |
| --- | --- |
| `IPaymentProvider` | Manual, Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay (10) |
| `IShippingProvider` | Flat Rate, UPS, FedEx, DHL Express, EasyPost, Shipmondo (6) |
| `ITaxProvider` | Manual, Avalara AvaTax, Stripe Tax, TaxJar (4) |
| `IFulfilmentProvider` | ShipBob, Supplier Direct (2) |
| `IExchangeRateProvider` | Frankfurter (ECB) |
| `IAddressLookupProvider` | GetAddress.io |
| `IOrderGroupingStrategy` | `DefaultOrderGroupingStrategy` (warehouse-based; custom strategies pluggable) |
| `ICommerceProtocolAdapter` | `UCPProtocolAdapter` |
| `IProductFeedValueResolver` | 6 built-in Google Shopping resolvers |
| `IEmailAttachment` | Custom dynamic email attachments |
| `IHealthCheck` | 4 built-in store diagnostics |
| `IMerchelloAction` | Custom backoffice admin actions |

## Where Your Code Goes

Extend Merchello from your own site project without modifying `Merchello.Core` or `Merchello`:

- **Controllers:** inherit `SurfaceController` / `RenderController` and inject Merchello services.
- **Product views:** add `.cshtml` files under `~/Views/Products/` (or custom `ProductViewLocations`).
- **Extensions:** implement provider interfaces, `IOrderGroupingStrategy`, or notification handlers in your site or plugin assembly.

## Next Steps

- [Starter Site Walkthrough](./starter-site-walkthrough.md) — tour of controllers and views
- [Configuration Reference](./configuration-reference.md) — all `appsettings.json` options
- [Extension Manager](../extending/extension-manager.md) — how plugin discovery works
- [Products Overview](../products/products-overview.md) — product and variant data model
