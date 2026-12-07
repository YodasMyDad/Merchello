---
description: Choose between flat-rate and live carrier shipping, understand Simple vs Advanced mode setup, and follow Merchello's shipping architecture and selection key contract.
---

# Shipping System Overview

Merchello supports both **flat-rate** destination-based shipping and **dynamic real-time carrier rates** across six built-in providers, organized around warehouses and order groups.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/providers/shipping</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Shipping Providers Workspace](../assets/screenshots/backoffice-providers-shipping.png){ loading=lazy }

<figcaption><strong>Shipping Providers Hub:</strong> Combine built-in Flat Rate rules with live carrier APIs (UPS, FedEx, DHL Express, EasyPost, Shipmondo).</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/warehouses</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Warehouses and Service Regions](../assets/screenshots/backoffice-warehouses.png){ loading=lazy }

<figcaption><strong>Warehouse Origins &amp; Regions:</strong> Define origin addresses, eligible delivery regions, and per-warehouse shipping options or carrier markups.</figcaption>
</figure>
</div>

## Which Shipping Setup Should I Choose?

| Approach | Best For | Pros & Trade-Offs |
|----------|----------|-------------------|
| **[Flat Rate](flat-rate-shipping.md)** (`flat-rate`) | Simple pricing, free shipping, weight tiers, postcode surcharges, Click & Collect | Zero external API latency or credentials; predictable checkout pricing and delivery-date picker support. |
| **Direct Carrier** ([FedEx](dynamic-shipping-providers.md#fedex), [UPS](dynamic-shipping-providers.md#ups), [DHL Express](dynamic-shipping-providers.md#dhl-express)) | Stores with their own carrier contract & negotiated rates | Live quotes from your shipper account based on exact box weights, dimensions, and addresses. Requires carrier developer credentials and accurate product packaging. |
| **Multi-Carrier Aggregator** ([EasyPost](dynamic-shipping-providers.md#easypost), [Shipmondo](dynamic-shipping-providers.md#shipmondo)) | Quoting multiple carriers through a single API key | EasyPost covers US/global carriers (USPS, UPS, FedEx, DHL); Shipmondo covers Nordic/European carriers (GLS, PostNord, DAO, Bring, DHL). |
| **Hybrid (Flat Rate + Dynamic)** | Most growing stores | Offer a flat-rate Standard/Free option alongside live Express/Overnight carrier rates — and keep flat-rate options selectable if a carrier API ever times out. |

## Built-in Providers

| Provider | Key | Type | Live Rates | Delivery Dates | Tracking | International |
| -------- | --- | ---- | ---------- | -------------- | -------- | ------------- |
| [Flat Rate](flat-rate-shipping.md) | `flat-rate` | Static (DB lookup) | No | Yes | No | Yes |
| [FedEx](dynamic-shipping-providers.md#fedex) | `fedex` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [UPS](dynamic-shipping-providers.md#ups) | `ups` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [DHL Express](dynamic-shipping-providers.md#dhl-express) | `dhl` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [EasyPost](dynamic-shipping-providers.md#easypost) | `easypost` | Dynamic (Aggregator) | Yes | No | Yes | Yes |
| [Shipmondo](dynamic-shipping-providers.md#shipmondo) | `shipmondo` | Dynamic (Aggregator) | Yes | No | Yes | Yes |

- **Flat-rate providers** resolve pre-configured costs from `ShippingOption`, `ShippingCost`, weight tiers, and postcode rules with no external API calls.
- **Dynamic providers** (`ConfigCapabilities.UsesLiveRates = true`) fetch live rates from carrier APIs using package weights, dimensions, and origin/destination addresses. Services are discovered dynamically per route and filtered or marked up per warehouse via `WarehouseProviderConfig`.

!!! important "Never mix live-rate providers with fixed costs"
    Dynamic providers (`UsesLiveRates = true`) must not rely on fixed-cost entries in the database. If you want a carrier-named option at a fixed price (for example, `"FedEx Ground $8.99"`), create it with `ProviderKey = "flat-rate"`.

## Simple Mode vs Advanced Mode

Where you manage shipping options in the backoffice depends on your store mode (configured under **Merchello > Settings** — see [Store Settings & Modes](../store-configuration/store-settings.md)):

- **Simple Mode** (single-warehouse stores, default on fresh installs): manage service regions, flat-rate options, and warehouse carrier settings in one place under **Merchello > Shipping**. Checkout displays a single simplified `"Shipping"` group label.
- **Advanced Mode** (multi-warehouse, supplier, or 3PL stores): manage service regions, flat-rate options, and per-warehouse dynamic provider configs individually under **Merchello > Warehouses > [Warehouse]**.
- **Global carrier credentials** (FedEx, UPS, DHL Express, EasyPost, Shipmondo) are always configured under **Merchello > Providers > Shipping** in both modes.

## Before Shipping Works at Checkout

If checkout shows *"No shipping options available"*, verify these four prerequisites in order:

1. **Warehouse with origin address:** You have at least one warehouse with an origin country and postal code (created automatically by the Simple Mode Setup Wizard).
2. **Service regions enabled:** The warehouse lists the customer's shipping country/state as a serviceable region — otherwise `Warehouse.CanServeRegion()` excludes it.
3. **Products assigned & packaged:** Each shippable product is linked to that warehouse (with available stock or untracked stock) and has package weights/dimensions configured when using weight tiers or live carriers.
4. **Rates configured:** The warehouse has at least one Flat Rate shipping option **or** a Dynamic Shipping Provider enabled both globally (**Merchello > Providers > Shipping**) and on the warehouse (`WarehouseProviderConfig`).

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
| `ProviderCalculated` | Active external tax provider calculates shipping tax from full order context (Avalara, Stripe Tax, TaxJar) |

Never hardcode shipping tax rates or reimplement the proportional formula outside `ITaxCalculationService`. See [Shipping Tax](../tax/shipping-tax.md).

## Next Steps

- [Flat Rate Shipping](flat-rate-shipping.md) — destination pricing, weight tiers, postcode rules, and setup recipes
- [Dynamic Shipping Providers](dynamic-shipping-providers.md) — FedEx, UPS, DHL Express, EasyPost, and Shipmondo setup
- [Package Configuration](package-configuration.md) — product weights, box dimensions, and HS codes
- [Order Grouping Strategies](order-grouping.md) — how baskets split into shipment groups
- [Shipments](shipments.md) — creating shipments and tracking numbers after checkout
- [Checkout Shipping Selection](../checkout/checkout-shipping.md) — wiring shipping selectors on the storefront
- [Creating Shipping Providers](../extending/creating-shipping-providers.md) — authoring a custom carrier integration
