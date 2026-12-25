---
description: How Merchello discovers plugins with ExtensionManager, when to pass pluginAssemblies for .NET lazy loading, DI activation rules, and troubleshooting.
---

# Extension Manager and Plugin Architecture

Merchello discovers custom providers, strategies, resolvers, health checks, email attachments, and backoffice actions at startup via [`ExtensionManager`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Reflection/ExtensionManager.cs) — no manual DI registration required.

## Discovery Flow

```text
AddMerchello(pluginAssemblies?)
  -> Adds Merchello + Merchello.Core + explicit pluginAssemblies
  -> DiscoverProviderAssemblies() scans AppDomain.CurrentDomain.GetAssemblies()
     (skips System*, Microsoft*, netstandard*, mscorlib*)
  -> AssemblyManager.SetAssemblies() caches the distinct list
  -> Provider managers call ExtensionManager.GetInstances<T>(useCaching, serviceProvider)
```

Plugin classes must be **`public`**, **non-`abstract`**, and **non-generic** (`GetExportedTypes()` skips `internal` types).

## Discovered Plugin Interfaces (18)

Authoritative list: [`DiscoverProviderAssemblies()` in `Startup.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs).

| Interface | Built-In Implementations | Guide |
| --- | --- | --- |
| [`IPaymentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentProvider.cs) | 18 (15 gateways: Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, TrueLayer + Manual, Gift Card, Zero) | [Payment Providers](creating-payment-providers.md) |
| [`IShippingProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs) | 6 (Flat Rate, UPS, FedEx, DHL Express, EasyPost, Shipmondo) | [Shipping Providers](creating-shipping-providers.md) |
| [`ITaxProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Interfaces/ITaxProvider.cs) | 4 (Manual, Avalara, Stripe Tax, TaxJar) | [Tax Providers](creating-tax-providers.md) |
| [`IFulfilmentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/Interfaces/IFulfilmentProvider.cs) | 2 (ShipBob, Supplier Direct) | [Fulfilment Providers](creating-fulfilment-providers.md) |
| [`ISearchProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Search/Providers/Interfaces/ISearchProvider.cs) | 2 built-in (Database, Lucene BM25) + official `Umbraco.Community.Merchello.Search` (`UmbracoSearchProvider`) | [Custom Search Providers](creating-search-providers.md) |
| [`IReviewProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Reviews/Providers/Interfaces/IReviewProvider.cs) | 4 (Native `merchello`, Trustpilot, REVIEWS.io, Feefo) | [Review Providers](creating-review-providers.md) |
| [`IExchangeRateProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/Interfaces/IExchangeRateProvider.cs) | 1 (Frankfurter ECB) | [Exchange Rate Providers](creating-exchange-rate-providers.md) |
| [`IAddressLookupProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/Interfaces/IAddressLookupProvider.cs) | 2 (getAddress.io, Google Places) | [Address Lookup Providers](creating-address-lookup-providers.md) |
| [`IOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/Interfaces/IOrderGroupingStrategy.cs) | Default Warehouse (`default-warehouse`) | [Order Grouping](custom-order-grouping.md) |
| [`ICommerceProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs) | UCP | [Protocol Adapters](commerce-protocol-adapters.md) |
| [`IProductFeedValueResolver`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/Interfaces/IProductFeedValueResolver.cs) | 18 resolvers for Google & OpenAI feeds | [Product Feed Resolvers](creating-product-feed-resolvers.md) |
| [`IDiscountRuleProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Providers/Interfaces/IDiscountRuleProvider.cs) | 5 composable rules (`ALL`/`ANY`/`FUNNEL`) | [Discount Rules & Adapters](discount-rules-and-adapters.md) |
| [`IPriceAdjuster`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Providers/Interfaces/IPriceAdjuster.cs) / [`IAmountAdjuster`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Providers/Interfaces/IAmountAdjuster.cs) | Line-item and order-level `IPriceAdjusterPipeline` hooks | [Discount Rules & Adapters](discount-rules-and-adapters.md) |
| [`IImportSourceAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DataSync/Adapters/Interfaces/IImportSourceAdapter.cs) | 5 DataSync adapters (Generic CSV, Shopify CSV, Merchello Extended CSV, Shopify Admin API, Reviews CSV) | [Custom DataSync Adapters](creating-import-source-adapters.md) |
| [`IMerchelloAction`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Actions/Interfaces/IMerchelloAction.cs) | Custom backoffice/entity actions | [Actions System](../advanced/actions-system.md) |
| [`IHealthCheck`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/HealthChecks/Interfaces/IHealthCheck.cs) | Configuration & catalog health checks | [Health Checks](../health-checks/health-checks.md) |
| [`IEmailAttachment`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Interfaces/IEmailAttachment.cs) | Invoice PDF, Order PDF, Line Items CSV | [Email System](../email/email-overview.md) |

## Registering External Assemblies (`.NET` Lazy Loading)

- **Main Umbraco web project:** Entry assembly is already loaded when `AddMerchello()` runs — discovered automatically.
- **Separate class library:** .NET loads referenced DLLs lazily, so types not touched before `AddMerchello()` won't be in `AppDomain.CurrentDomain.GetAssemblies()`. Pass `pluginAssemblies` (`IEnumerable<Assembly>`) explicitly:

```csharp
builder.CreateUmbracoBuilder()
    .AddMerchello([typeof(AcmeShippingProvider).Assembly])
    .Build();
```

- **Companion NuGet package (`IComposer`):** Call `AssemblyManager.AddAssembly(typeof(MyPlugin).Assembly)` inside your package's `IComposer` (this is how `MerchelloSearchComposer` registers `Umbraco.Community.Merchello.Search`). `AssemblyManager.AddAssembly` is safe before or after `AddMerchello()` regardless of composer execution order.

## ExtensionManager vs `IComposer` Registration

| Extension Kind | Mechanism | Registration |
| --- | --- | --- |
| The 18 plugin interfaces above | **`ExtensionManager`** | `public` non-abstract class; pass `[typeof(MyPlugin).Assembly]` to `AddMerchello(...)` or call `AssemblyManager.AddAssembly(assembly)` from a companion `IComposer` |
| [Notification handlers](../notifications/notification-system.md) (`INotificationAsyncHandler<T>`) | **`IComposer`** | `builder.AddNotificationAsyncHandler<TNotification, THandler>()` |
| Services, [factories](../advanced/factories.md), options, named `HttpClient`s | **`IComposer` / `Program.cs`** | `builder.Services.AddScoped<...>()`, `AddSingleton<...>()`, `AddHttpClient(...)` |
| Your own rules for order status changes (`IOrderStatusHandler`) | **`IComposer` / `Program.cs`** | `builder.Services.AddScoped<IOrderStatusHandler, MyOrderStatusHandler>()`. Its methods can run twice for one change, because Merchello repeats a database transaction when the database is busy. Only change the order there. Send emails and call other systems from an `OrderStatusChangedNotification` handler |
| [Background jobs](../background-jobs/background-jobs.md) (`BackgroundService`) | **`IComposer` / `Program.cs`** | `builder.Services.AddHostedService<MyBackgroundJob>()` |
| Backoffice UI extensions | **Umbraco manifests** | `umbraco-package.json` / TS manifest bundle ([UI Extension Manifests](ui-extension-manifests.md)) |

## DI Activation, Enablement & Caching

- **Constructor injection only:** `ExtensionManager.GetInstances<T>()` instantiates via `ActivatorUtilities.CreateInstance(serviceProvider, implementation, args)`. Setter injection and service locators are unsupported. If a `Merchello.Core` plugin needs web dependencies, define the interface in `Merchello.Core`, implement/register it in the web host, and constructor-inject it.
- **Required fields:** A provider's configuration field is required unless you set `IsRequired = false`. A store must fill in every required field before it can save its own settings, so set it on every field your provider works without.
- **Managers & activation:** Domain managers (`PaymentProviderManager`, `ShippingProviderManager`, `TaxProviderManager`, `FulfilmentProviderManager`, `ExchangeRateProviderManager`, `AddressLookupProviderManager`, `SearchProviderManager`, `ReviewProviderManager`, `CommerceProtocolManager`, `ActionResolver`, `EmailAttachmentResolver`) partition caches per `storeId` (isolating Store Overrides with `useCaching: false` instances; `SearchProviderManager` is system-wide), configure a store's instance with either the complete global settings or the store's own complete set (never a mix), and control activation:
  - *Payment, Shipping, Fulfilment:* Multiple enabled via `IsEnabled` on `ProviderConfiguration` subclasses in `merchelloProviderConfigurations` (**Merchello → Configuration → Providers**).
  - *Tax, Exchange Rate, Address Lookup, Reviews, Search:* Single active provider via `SetActiveProviderAsync()` (`Tax`, `Exchange Rate`, `Address Lookup`, and `Reviews` support per-store overrides; `Search` is system-wide).
  - *`IOrderGroupingStrategy`:* Selected by key or assembly-qualified type name via `Merchello:OrderGroupingStrategy` in `appsettings.json`.
  - *`ICommerceProtocolAdapter`:* Adapter's `IsEnabled` property (e.g., UCP settings in Backoffice).
- **Lifetime:** `useCaching: true` caches discovered `Type` lists per interface in `AssemblyManager`; `GetInstances<T>()` creates fresh instances per call (using a temporary `IServiceScope` if `serviceProvider` is `null`, or a manager-owned `IServiceScope` for cached configured providers).

## Troubleshooting Checklist

1. **Class library not loaded?** Pass `[typeof(MyPlugin).Assembly]` to `AddMerchello(...)` (#1 cause).
2. **Visibility/modifiers?** Must be `public`, non-`abstract`, non-generic.
3. **Filtered assembly prefix?** `System*`, `Microsoft*`, `netstandard*`, `mscorlib*` are skipped unless passed via `pluginAssemblies`.
4. **Unresolvable DI parameter?** Check startup/runtime logs for `ActivatorUtilities.CreateInstance` failures.
5. **Duplicate `Alias` / `Key`?** Collides with built-in plugins (e.g., `ActionResolver` keeps first only) — use vendor-prefixed keys.
6. **Discovered but inactive?** Enable/configure in **Merchello > Providers** (assign shipping/fulfilment to warehouses; activate single-active tax/FX/address providers; set `Merchello:OrderGroupingStrategy` for grouping).
7. **Notification handler?** Not discovered by `ExtensionManager` — register via `builder.AddNotificationAsyncHandler<,>()`.

## Next Steps

- [Payment](creating-payment-providers.md) · [Shipping](creating-shipping-providers.md) · [Tax](creating-tax-providers.md) · [Fulfilment](creating-fulfilment-providers.md) · [Exchange Rate](creating-exchange-rate-providers.md) · [Address Lookup](creating-address-lookup-providers.md) · [Search](creating-search-providers.md) · [Reviews](creating-review-providers.md)
- [Order Grouping](custom-order-grouping.md) · [Product Feed Resolvers](creating-product-feed-resolvers.md) · [Notification System](../notifications/notification-system.md) · [Protocol Adapters](commerce-protocol-adapters.md)
