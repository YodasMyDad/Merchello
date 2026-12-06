# Extension Manager and Plugin Architecture

Merchello discovers custom providers, strategies, resolvers, and actions at startup via [`ExtensionManager`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Reflection/ExtensionManager.cs) — no manual DI registration required.

## Discovery Flow

When `AddMerchello()` runs in `Program.cs` / `Startup.cs`:

```text
AddMerchello(pluginAssemblies?)
  -> Adds Merchello (typeof(Startup).Assembly) + Merchello.Core (typeof(MerchelloDbContext).Assembly) + explicit pluginAssemblies
  -> DiscoverProviderAssemblies() scans AppDomain.CurrentDomain.GetAssemblies()
     (skips System*, Microsoft*, netstandard*, mscorlib*)
  -> AssemblyManager.SetAssemblies() stores the distinct assembly list
  -> Provider managers call ExtensionManager.GetInstances<T>(useCaching: true, serviceProvider: ...)
```

Plugin classes must be **`public`** and non-abstract (`DiscoverProviderAssemblies()` and `ExtensionManager` scan via `assembly.GetExportedTypes()`).

## Discovered Plugin Interfaces (12)

Authoritative list: [`DiscoverProviderAssemblies()` in `Startup.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs).

| Interface | Purpose | Guide |
|---|---|---|
| [`IPaymentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentProvider.cs) | Payment gateways (Manual, Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay) | [Payment Providers](creating-payment-providers.md) |
| [`IShippingProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs) | Shipping rate providers (FlatRate, UPS, FedEx, DHL Express, EasyPost, Shipmondo) | [Shipping Providers](creating-shipping-providers.md) |
| [`ITaxProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Interfaces/ITaxProvider.cs) | Tax calculation providers (Manual, Avalara AvaTax, Stripe Tax, TaxJar) | [Tax Providers](creating-tax-providers.md) |
| [`IFulfilmentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/Interfaces/IFulfilmentProvider.cs) | 3PL fulfilment providers (ShipBob, Supplier Direct) | [Fulfilment Providers](creating-fulfilment-providers.md) |
| [`IExchangeRateProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/Interfaces/IExchangeRateProvider.cs) | Currency exchange rate sources (Frankfurter) | [Exchange Rate Providers](creating-exchange-rate-providers.md) |
| [`IAddressLookupProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/Interfaces/IAddressLookupProvider.cs) | Address autocomplete and validation | [Address Lookup Providers](creating-address-lookup-providers.md) |
| [`IOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/Interfaces/IOrderGroupingStrategy.cs) | Order grouping strategies | [Order Grouping](custom-order-grouping.md) |
| [`ICommerceProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs) | Commerce protocol adapters (UCP) | [Protocol Adapters](commerce-protocol-adapters.md) |
| [`IProductFeedValueResolver`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ProductFeeds/Services/Interfaces/IProductFeedValueResolver.cs) | Product feed field resolvers | [Product Feed Resolvers](creating-product-feed-resolvers.md) |
| [`IMerchelloAction`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Actions/Interfaces/IMerchelloAction.cs) | Custom backoffice/entity actions | [Actions System](../advanced/actions-system.md) |
| [`IHealthCheck`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/HealthChecks/Interfaces/IHealthCheck.cs) | Backoffice health checks | [Health Checks](../health-checks/health-checks.md) |
| [`IEmailAttachment`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Interfaces/IEmailAttachment.cs) | Email attachment generators | [Email System](../email/email-overview.md) |

## Registering Your Assembly

- **Automatic discovery (recommended):** Reference your project or NuGet package from the host web project. Once loaded in the `AppDomain`, `DiscoverProviderAssemblies()` finds any `public` concrete implementation automatically.
- **Explicit registration:** If an assembly is loaded dynamically or not yet loaded when `AddMerchello()` executes, pass it explicitly:

```csharp
builder.CreateUmbracoBuilder()
    .AddMerchello(pluginAssemblies: [typeof(AcmeShippingProvider).Assembly])
    .Build();
```

## Instantiation and Dependency Injection

`ExtensionManager.GetInstances<T>()` activates implementations with `ActivatorUtilities.CreateInstance(serviceProvider, type)` (falling back to `Activator.CreateInstance` only when explicit constructor `args` are supplied). Any registered DI service can be constructor-injected:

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
|---|---|
| Payment, Shipping, Fulfilment | Multiple enabled concurrently via `IsEnabled` on `ProviderConfiguration` subclasses (`PaymentProviderSetting`, `ShippingProviderConfiguration`, `FulfilmentProviderConfiguration`) in `merchelloProviderConfigurations` (toggled in **Merchello > Providers**) |
| Tax, Exchange Rate, Address Lookup | Single active provider via `SetActiveProviderAsync()` (`TaxProviderSetting`, `ExchangeRateProviderSetting`, `AddressLookupProviderSetting`) |
| `IOrderGroupingStrategy` | Selected by key or assembly-qualified type name in `appsettings.json`: `"Merchello": { "OrderGroupingStrategy": "vendor-grouping" }` |
| `ICommerceProtocolAdapter` | Adapter's own `IsEnabled` property (e.g., `UCPProtocolAdapter` returns `true` and configures capabilities under `Merchello:Protocols:Ucp`) |

### Caching & Lifetime

- **Type cache (`useCaching: true`):** Caches discovered `Type` lists per interface in `AssemblyManager` for the app lifetime (cleared on restart or `AssemblyManager.SetAssemblies()`).
- **Instances:** `ExtensionManager.GetInstances<T>()` creates fresh instances on each call. When `serviceProvider` is `null`, it creates and immediately disposes a temporary `IServiceScope`; managers that cache instances pass a managed `IServiceScope` so scoped dependencies outlive the call.

## Next Steps

- [Custom Payment Providers](creating-payment-providers.md) | [Custom Shipping Providers](creating-shipping-providers.md) | [Custom Tax Providers](creating-tax-providers.md)
- [Custom Fulfilment Providers](creating-fulfilment-providers.md) | [Custom Exchange Rate Providers](creating-exchange-rate-providers.md) | [Custom Address Lookup Providers](creating-address-lookup-providers.md)
- [Custom Order Grouping](custom-order-grouping.md) | [Product Feed Resolvers](creating-product-feed-resolvers.md) | [Notification Handlers](notification-handlers.md) | [Commerce Protocol Adapters](commerce-protocol-adapters.md)
