# Shipping System Overview

Merchello supports flat-rate destination-based shipping and dynamic real-time carrier rates, organized around warehouses and order groups.

## Provider Types & Built-in Providers

| Provider | Key | Type | Live Rates | Delivery Dates | Tracking | International |
| -------- | --- | ---- | ---------- | -------------- | -------- | ------------- |
| [Flat Rate](flat-rate-shipping.md) | `flat-rate` | Static (DB lookup) | No | Yes | No | Yes |
| [FedEx](dynamic-shipping-providers.md#fedex) | `fedex` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [UPS](dynamic-shipping-providers.md#ups) | `ups` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [DHL Express](dynamic-shipping-providers.md#dhl-express) | `dhl` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [EasyPost](dynamic-shipping-providers.md#easypost) | `easypost` | Dynamic (Aggregator API) | Yes | No | Yes | Yes |
| [Shipmondo](dynamic-shipping-providers.md#shipmondo) | `shipmondo` | Dynamic (Aggregator API) | Yes | No | Yes | Yes |

- **Flat-rate providers** resolve pre-configured costs from `ShippingOption`, `ShippingCost`, weight tiers, and postcode rules with no external API calls.
- **Dynamic providers** (`ConfigCapabilities.UsesLiveRates = true`) fetch live rates from carrier APIs using package weights, dimensions, and origin/destination addresses. They discover services dynamically per route (filtered and marked up via `WarehouseProviderConfig`) or by configured `ServiceType`.

!!! important "Never mix live-rate providers with fixed costs"
    Dynamic providers (`UsesLiveRates = true`) must not rely on fixed-cost entries in the database. If you want a carrier-named option at a fixed price (e.g., "FedEx Ground $8.99"), create it with `ProviderKey = "flat-rate"`.

## Architecture

Shipping is split across three core services:

| Service | Responsibility | Source |
| ------- | -------------- | ------ |
| `IShippingService` | Basket/product shipping orchestration; calls the active `IOrderGroupingStrategy` | [IShippingService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/Interfaces/IShippingService.cs) |
| `IShippingQuoteService` | Quote retrieval and 10-minute caching (`shipping-quote:` prefix, `shipping-quotes` tag) | [IShippingQuoteService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/Interfaces/IShippingQuoteService.cs) |
| `IShippingCostResolver` | Single source of truth for flat-rate base cost and weight-tier resolution | [ShippingCostResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/ShippingCostResolver.cs) |

!!! important "Single sources of truth"
    Always call `IShippingService.GetShippingOptionsForBasket()` for basket options, `IShippingQuoteService.GetQuotes*()` for quotes, and `IShippingCostResolver.ResolveBaseCost()` for flat-rate fallback resolution. Do not reimplement cost-matching logic elsewhere.

### Flat-Rate Cost Resolution Priority

[`ShippingCostResolver.ResolveBaseCost()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/ShippingCostResolver.cs) evaluates destination costs in strict order:

1. **State/Region** — exact country + region code (e.g., `US` + `CA`)
2. **Country** — country code with no region (e.g., `US`)
3. **Universal** — wildcard `*` with no region
4. **Fixed Cost** — option's `FixedCost` fallback (normalized to `0` for `flat-rate` when `null`)

```csharp
decimal? cost = shippingCostResolver.ResolveBaseCost(
    costs: shippingOption.ShippingCosts,
    countryCode: "US",
    regionCode: "CA",
    fixedCostFallback: shippingOption.FixedCost);
```

### Warehouse-Based Allocation

Each warehouse defines serviceable countries/regions, assigned shipping options, optional dynamic provider configs (`WarehouseProviderConfig`), and stock priority. At checkout, items are allocated to warehouses in order:

1. `ProductRootWarehouse.PriorityOrder`
2. Service region eligibility (`Warehouse.CanServeRegion()`)
3. Stock availability (`Stock - Reserved >= quantity`)

## Shipping vs Fulfilment

Merchello keeps customer-facing rate quoting strictly separate from back-of-house logistics:

| Concern | Shipping (`IShippingProvider`) | Fulfilment (`IFulfilmentProvider`) |
| ------- | ------------------------------ | ---------------------------------- |
| Purpose | Checkout rates and delivery options | 3PL submission, status tracking, inventory sync |
| Lifecycle | Checkout (before payment) | Post-payment order processing |
| Built-in providers | Flat Rate, FedEx, UPS, DHL Express, EasyPost, Shipmondo | ShipBob, Supplier Direct |

Never mix carrier quoting logic with warehouse submission logic. The only bridge is the inferred `ShippingServiceCategory` (`Standard`, `Express`, `Overnight`, `Economy`), which fulfilment providers map to their own shipping method names. See [Fulfilment Overview](../fulfilment/fulfilment-overview.md).

## Checkout Flow & Selection Key Contract

1. Customer enters a shipping address (country/region).
2. `IShippingService.GetShippingOptionsForBasket()` delegates to the active `IOrderGroupingStrategy` to group shippable items by warehouse.
3. Each group resolves flat-rate options (including grouped package weight tiers) and live carrier quotes (unless blocked).
4. Customer selects one option per group; totals recalculate and selections + dynamic `QuotedCosts` are saved to the checkout session.

Shipping selections use a stable wire-protocol key contract parsed by [`SelectionKeyExtensions.TryParse()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Extensions/SelectionKeyExtensions.cs):

| Type | Format | Example | Parsed Output |
| ---- | ------ | ------- | ------------- |
| Flat-rate | `so:{guid}` | `so:a1b2c3d4-...` | `shippingOptionId` (legacy plain GUID also accepted) |
| Dynamic | `dyn:{provider}:{serviceCode}` | `dyn:fedex:FEDEX_GROUND` | `providerKey`, `serviceCode` |

During order creation, parsed keys populate `Order.ShippingProviderKey`, `Order.ShippingServiceCode`, and `Order.ShippingServiceName`. Preserve `QuotedCosts` in the checkout session so dynamic rates shown at selection time match what the customer pays.

### Product Shipping Restrictions

- **`ProductRoot.AllowExternalCarrierShipping = false`** — suppresses dynamic carrier options for the entire shipping group containing that product (flat-rate only).
- **`ProductRoot.IsDigitalProduct = true`** — excluded from shipping groups entirely.
- **Allow/Exclude Lists** — `Product.ShippingRestrictionMode` (`None`, `AllowList`, `ExcludeList`) filters `AllowedShippingOptions` / `ExcludedShippingOptions`.
- **Package Configuration** — weights and dimensions drive weight tiers and live carrier quotes.

## IShippingService Reference

Defined in [`IShippingService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/Interfaces/IShippingService.cs):

| Method | Purpose |
| ------ | ------- |
| `GetShippingOptionsForBasket(parameters, ct)` | Grouped shipping options for a basket via the active `IOrderGroupingStrategy` |
| `GetShippingSummaryForReview(basket, address, selections, ct)` | Shipping summary for order review |
| `GetRequiredWarehouses(basket, address, ct)` | Warehouses required to fulfil the basket |
| `GetAllShippingOptions(ct)` | All configured shipping options |
| `GetShippingOptionsForProductAsync(productId, country, region, ct)` | Product-page delivery estimates |
| `GetShippingOptionByIdAsync(id, ct)` | Single shipping option by ID |
| `GetShippingOptionsForWarehouseAsync(warehouseId, country, state, ct)` | Eligible options for a warehouse to a destination |
| `GetFulfillmentOptionsForProductAsync(productId, country, state, ct)` | Best fulfilling warehouse and stock status for a destination |
| `GetDefaultFulfillingWarehouseAsync(productId, ct)` | Default highest-priority warehouse with stock when no address is known |

## Shipping Tax

Shipping tax configuration is queried from [`ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Interfaces/ITaxProviderManager.cs) as a [`ShippingTaxConfigurationResult`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Models/ShippingTaxConfigurationResult.cs):

| Mode | Behavior |
| ---- | -------- |
| `NotTaxed` | Shipping is exempt from tax |
| `FixedRate` | Applies the returned fixed tax rate to shipping |
| `Proportional` | Weighted average of basket item tax rates (EU/UK VAT) via [`ITaxCalculationService.CalculateProportionalShippingTax()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Services/Interfaces/ITaxCalculationService.cs) |
| `ProviderCalculated` | Active tax provider calculates shipping tax from full order context (e.g., Avalara) |

Never hardcode shipping tax rates or reimplement the proportional formula outside `ITaxCalculationService`. See [Shipping Tax](../tax/shipping-tax.md).

## Related Topics

- [Flat Rate Shipping](flat-rate-shipping.md)
- [Dynamic Shipping Providers](dynamic-shipping-providers.md)
- [Order Grouping Strategies](order-grouping.md)
- [Package Configuration](package-configuration.md)
- [Shipments](shipments.md)
- [Checkout Shipping Selection](../checkout/checkout-shipping.md)
- [Fulfilment Overview](../fulfilment/fulfilment-overview.md)
- [Tax Overview](../tax/tax-overview.md)
- [Creating Shipping Providers](../extending/creating-shipping-providers.md)
