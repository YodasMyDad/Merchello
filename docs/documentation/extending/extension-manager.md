---
description: How Merchello discovers plugins with ExtensionManager, when to register pluginAssemblies for .NET lazy loading, DI activation rules, and troubleshooting.
---

# Extension Manager and Plugin Architecture

Merchello discovers custom providers, strategies, resolvers, health checks, email attachments, and backoffice actions at startup via [`ExtensionManager`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Reflection/ExtensionManager.cs). No manual DI registration is required for plugin types.

## Discovery Flow

When `AddMerchello()` runs in `Program.cs`:

```text
AddMerchello(pluginAssemblies?)
  -> Adds Merchello (typeof(Startup).Assembly)
     + Merchello.Core (typeof(MerchelloDbContext).Assembly)
     + explicit pluginAssemblies
  -> DiscoverProviderAssemblies() scans AppDomain.CurrentDomain.GetAssemblies()
     (skips System*, Microsoft*, netstandard*, mscorlib*)
  -> AssemblyManager.SetAssemblies() stores the distinct assembly list
  -> Provider managers call ExtensionManager.GetInstances<T>(useCaching: true, serviceProvider: ...)
```

Plugin classes must be **`public`** and **non-abstract** (`DiscoverProviderAssemblies()` and `ExtensionManager` scan via `assembly.GetExportedTypes()`).

## Discovered Plugin Interfaces (17)

Authoritative list: [`DiscoverProviderAssemblies()` in `Startup.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs).

| Interface | Purpose & Built-in Examples | Guide |
| --- | --- | --- |
| [`IPaymentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentProvider.cs) | 17 built-in payment providers (14 gateways: Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, Buckaroo, Nets Easy, Opayo, Kustom, Klarna + 3 built-in: Manual, Gift Card, Zero) | [Payment Providers](creating-payment-providers.md) |
| [`IShippingProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs) | 6 built-in shipping providers (Flat Rate, UPS, FedEx, DHL Express, EasyPost, Shipmondo) | [Shipping Providers](creating-shipping-providers.md) |
| [`ITaxProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Interfaces/ITaxProvider.cs) | 4 built-in tax providers (Manual, Avalara, Stripe Tax, TaxJar) | [Tax Providers](creating-tax-providers.md) |
| [`IFulfilmentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/Interfaces/IFulfilmentProvider.cs) | 2 built-in 3PL fulfilment providers (ShipBob, Supplier Direct) | [Fulfilment Providers](creating-fulfilment-providers.md) |
| [`ISearchProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Search/Providers/Interfaces/ISearchProvider.cs) | 2 built-in search providers (Database, Lucene BM25) | [Product Search](../products/product-search.md) |
| [`IExchangeRateProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/Interfaces/IExchangeRateProvider.cs) | Currency exchange rate sources (Frankfurter) | [Exchange Rate Providers](creating-exchange-rate-providers.md) |
| [`IAddressLookupProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/Interfaces/IAddressLookupProvider.cs) | Address autocomplete and validation (getAddress.io) | [Address Lookup Providers](creating-address-lookup-providers.md) |
| [`IOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/Interfaces/IOrderGroupingStrategy.cs) | Order grouping strategies (Default Warehouse) | [Order Grouping](custom-order-grouping.md) |
| [`ICommerceProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs) | Commerce protocol adapters (UCP) | [Protocol Adapters](commerce-protocol-adapters.md) |
| [`IProductFeedValueResolver`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/Interfaces/IProductFeedValueResolver.cs) | Built-in product feed value resolvers for Google & OpenAI feeds | [Product Feed Resolvers](creating-product-feed-resolvers.md) |
| [`IDiscountRuleProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Providers/Interfaces/IDiscountRuleProvider.cs) | 5 built-in composable discount rule providers for `ALL`/`ANY`/`FUNNEL` trees | [Discount Rules & Adapters](discount-rules-and-adapters.md) |
| [`IPriceAdjuster`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Providers/Interfaces/IPriceAdjuster.cs) | Custom line-item price adjusters run by `IPriceAdjusterPipeline` | [Discount Rules & Adapters](discount-rules-and-adapters.md) |
| [`IAmountAdjuster`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Providers/Interfaces/IAmountAdjuster.cs) | Custom order-level amount adjusters run by `IPriceAdjusterPipeline` | [Discount Rules & Adapters](discount-rules-and-adapters.md) |
| [`IImportSourceAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DataSync/Adapters/Interfaces/IImportSourceAdapter.cs) | Store migration & DataSync import source adapters | [Product Import / Export](../products/product-import-export.md) |
| [`IMerchelloAction`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Actions/Interfaces/IMerchelloAction.cs) | Custom backoffice/entity actions | [Actions System](../advanced/actions-system.md) |
| [`IHealthCheck`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/HealthChecks/Interfaces/IHealthCheck.cs) | Built-in configuration & catalog health checks | [Health Checks](../health-checks/health-checks.md) |
| [`IEmailAttachment`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Interfaces/IEmailAttachment.cs) | Email attachment generators (Invoice PDF, Order PDF, Line Items CSV) | [Email System](../email/email-overview.md) |

## Registering Your Assembly

Because .NET loads referenced assemblies **lazily** (only when a type from that assembly is first touched by executing code), where your plugin lives determines whether you need to pass `pluginAssemblies`:

- **Inside your main Umbraco web project:** The entry assembly is already loaded in `AppDomain.CurrentDomain` when `AddMerchello()` runs, so `DiscoverProviderAssemblies()` finds any `public` concrete plugin class automatically.
- **In a separate class library or NuGet package:** Even if your web project references the class library, the CLR may **not** have loaded its DLL yet when `AddMerchello()` executes. Pass the assembly explicitly via `pluginAssemblies` so it is guaranteed to be loaded and scanned:

```csharp
builder.CreateUmbracoBuilder()
    .AddMerchello(pluginAssemblies: [typeof(AcmeShippingProvider).Assembly])
    .Build();
```

!!! warning ".NET Lazy Assembly Loading Trap"
    A referenced class library that isn't directly called during `Program.cs` startup will **not** appear in `AppDomain.CurrentDomain.GetAssemblies()` when `AddMerchello()` runs. If your provider compiles cleanly in a separate project but never shows up in the backoffice, pass `pluginAssemblies: [typeof(MyProvider).Assembly]` to `AddMerchello()`.

## Auto-Discovered by ExtensionManager vs Registered via `IComposer`

Not every Merchello extensibility point uses `ExtensionManager`. Use this table to choose the right registration mechanism:

| Extension Kind | Mechanism | How to Wire It |
| --- | --- | --- |
| The 17 plugin interfaces above (providers, strategies, search, discount rules, adjusters, resolvers, actions, health checks, attachments, protocol adapters) | **`ExtensionManager`** | Make the class `public` and non-abstract; pass `pluginAssemblies` to `AddMerchello()` if it lives in a separate class library |
| [Notification handlers](notification-handlers.md) (`INotificationAsyncHandler<T>`) | **`IComposer`** | `builder.AddNotificationAsyncHandler<TNotification, THandler>()` |
| Custom services, [factories](../advanced/factories.md), options, named `HttpClient`s | **`IComposer` / `Program.cs`** | `builder.Services.AddScoped<...>()`, `AddSingleton<...>()`, `AddHttpClient(...)` |
| Custom [background jobs](../background-jobs/background-jobs.md) (`BackgroundService`) | **`IComposer` / `Program.cs`** | `builder.Services.AddHostedService<MyBackgroundJob>()` |
| Backoffice UI manifests (workspaces, pickers, sidebars) | **Umbraco manifests** | `umbraco-package.json` / TypeScript manifest bundle (see [Backoffice UI](../backoffice/backoffice-overview.md)) |

## Instantiation and Dependency Injection

`ExtensionManager.GetInstances<T>()` always instantiates implementations via `ActivatorUtilities.CreateInstance(serviceProvider, implementation, args)` (passing `args` when supplied, or calling the two-argument overload otherwise). Any registered DI service can be constructor-injected:

```csharp
public class AcmeShippingProvider(
    ICurrencyService currencyService,
    IHttpClientFactory httpClientFactory,
    ILogger<AcmeShippingProvider> logger)
    : ShippingProviderBase(currencyService)
{
    // Dependencies resolved from DI
}
```

!!! warning "Constructor injection only"
    Setter injection, service-locator patterns, and post-construction wiring are not supported. If a `Merchello.Core` plugin needs a web dependency, define the interface in `Merchello.Core`, implement and register it in the web host, and inject the interface via constructor.

## Provider Managers, Enablement, and Caching

Each plugin domain wraps `ExtensionManager` in a manager (`PaymentProviderManager`, `ShippingProviderManager`, `TaxProviderManager`, `FulfilmentProviderManager`, `ExchangeRateProviderManager`, `AddressLookupProviderManager`, `CommerceProtocolManager`, `ActionResolver`, `EmailAttachmentResolver`) that handles configuration loading, activation, and instance lifetime.

Discovery finds every matching class; whether it runs is controlled per manager:

| Plugin Type | Activation Mechanism |
| --- | --- |
| Payment, Shipping, Fulfilment | Multiple enabled concurrently via `IsEnabled` on `ProviderConfiguration` subclasses (`PaymentProviderSetting`, `ShippingProviderConfiguration`, `FulfilmentProviderConfiguration`) in `merchelloProviderConfigurations` (toggled in **Merchello > Providers**) |
| Tax, Exchange Rate, Address Lookup | Single active provider via `SetActiveProviderAsync()` (`TaxProviderSetting`, `ExchangeRateProviderSetting`, `AddressLookupProviderSetting`) |
| `IOrderGroupingStrategy` | Selected by key or assembly-qualified type name in `appsettings.json`: `"Merchello": { "OrderGroupingStrategy": "vendor-grouping" }` |
| `ICommerceProtocolAdapter` | Adapter's own `IsEnabled` property (e.g., `UCPProtocolAdapter` returns `true` and configures capabilities in Backoffice **Merchello > Settings > UCP**) |

### Caching & Lifetime

- **Type cache (`useCaching: true`):** Caches discovered `Type` lists per interface in `AssemblyManager` for the app lifetime (cleared on restart or `AssemblyManager.SetAssemblies()`).
- **Instances:** `ExtensionManager.GetInstances<T>()` creates fresh instances on each call. When `serviceProvider` is `null`, it creates and immediately disposes a temporary `IServiceScope`; managers that cache instances pass a managed `IServiceScope` so scoped dependencies outlive the call.

## Troubleshooting: Why Isn't My Plugin Appearing?

Walk through this checklist when a custom provider, action, or strategy doesn't show up:

1. **Separate class library not loaded at startup?** Pass `pluginAssemblies: [typeof(MyPlugin).Assembly]` to `AddMerchello()`. This is the #1 cause.
2. **Class visibility or modifiers?** The class must be `public`, non-`abstract`, and non-generic (`internal` classes are skipped by `GetExportedTypes()`).
3. **Assembly name filtered out?** `DiscoverProviderAssemblies()` skips assemblies whose name starts with `System`, `Microsoft`, `netstandard`, or `mscorlib`. Pass them explicitly via `pluginAssemblies` if you have a matching prefix.
4. **Unresolvable constructor dependency?** If a constructor parameter isn't registered in DI, `ActivatorUtilities.CreateInstance` throws when the manager loads instances. Check startup/runtime logs for activation errors.
5. **Duplicate `Alias` or `Key`?** Duplicate provider aliases or action keys collide with built-in plugins (for example, `ActionResolver` logs a warning and keeps only the first instance). Choose a unique, vendor-prefixed key (e.g., `acme-shipping`).
6. **Discovered, but not active?** Discovery only makes the plugin *available* in **Merchello > Providers**. Payment, shipping, and fulfilment providers must be configured and enabled (and shipping/fulfilment providers assigned to warehouses); tax, exchange rate, and address lookup providers must be explicitly activated; order grouping strategies must be selected in `appsettings.json`.
7. **Trying to auto-discover a notification handler?** Notification handlers are **not** discovered by `ExtensionManager`; register them with `builder.AddNotificationAsyncHandler<TNotification, THandler>()` in an `IComposer`.

## Next Steps

- [Custom Payment Providers](creating-payment-providers.md) | [Custom Shipping Providers](creating-shipping-providers.md) | [Custom Tax Providers](creating-tax-providers.md)
- [Custom Fulfilment Providers](creating-fulfilment-providers.md) | [Custom Exchange Rate Providers](creating-exchange-rate-providers.md) | [Custom Address Lookup Providers](creating-address-lookup-providers.md)
- [Custom Order Grouping](custom-order-grouping.md) | [Product Feed Resolvers](creating-product-feed-resolvers.md) | [Notification Handlers](notification-handlers.md) | [Commerce Protocol Adapters](commerce-protocol-adapters.md)
