---
description: Choose between flat-rate and live carrier shipping, understand Simple vs Advanced mode, order grouping strategies, package configuration, HS codes, and Merchello's selection key contract.
---

# Shipping System Overview

Merchello supports **flat-rate** destination-based shipping and **dynamic real-time carrier rates** across six built-in providers, organized around warehouses, order groups, and product packages.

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

## Choosing a Setup & Built-in Providers

| Approach | Best For | Key Characteristics |
| --- | --- | --- |
| **[Flat Rate](flat-rate-shipping.md)** (`flat-rate`) | Simple pricing, free shipping, weight tiers, postcode surcharges, Click & Collect | Static DB lookup (`ShippingOption`, `ShippingCost`, weight tiers, postcode rules); zero external latency; delivery-date picker support. |
| **Direct Carrier** ([FedEx](dynamic-shipping-providers.md#fedex), [UPS](dynamic-shipping-providers.md#ups), [DHL Express](dynamic-shipping-providers.md#dhl-express)) | Stores with own carrier contracts & negotiated rates | Live REST quotes (`ConfigCapabilities.UsesLiveRates = true`) from exact box weights/dimensions/addresses; per-warehouse filtering & markups via `WarehouseProviderConfig`. |
| **Multi-Carrier Aggregator** ([EasyPost](dynamic-shipping-providers.md#easypost), [Shipmondo](dynamic-shipping-providers.md#shipmondo)) | Quoting multiple carriers with one API key | EasyPost (US/global: USPS, UPS, FedEx, DHL); Shipmondo (Nordic/European: GLS, PostNord, DAO, Bring, DHL). |
| **Hybrid (Flat Rate + Dynamic)** | Most growing stores | Flat-rate Standard/Free alongside live Express/Overnight, with flat-rate fallback if a carrier API times out. |

| Provider | Key | Type | Live Rates | Delivery Dates | Tracking | International |
| --- | --- | --- | --- | --- | --- | --- |
| [Flat Rate](flat-rate-shipping.md) | `flat-rate` | Static (DB lookup) | No | Yes | No | Yes |
| [FedEx](dynamic-shipping-providers.md#fedex) | `fedex` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [UPS](dynamic-shipping-providers.md#ups) | `ups` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [DHL Express](dynamic-shipping-providers.md#dhl-express) | `dhl` | Dynamic (REST API) | Yes | No | Yes | Yes |
| [EasyPost](dynamic-shipping-providers.md#easypost) | `easypost` | Dynamic (Aggregator) | Yes | No | Yes | Yes |
| [Shipmondo](dynamic-shipping-providers.md#shipmondo) | `shipmondo` | Dynamic (Aggregator) | Yes | No | Yes | Yes |

!!! important "Never mix live-rate providers with fixed costs"
    Dynamic providers (`UsesLiveRates = true`) must not rely on fixed-cost DB entries. For a carrier-named option at a fixed price (e.g., `"FedEx Ground $8.99"`), create it with `ProviderKey = "flat-rate"`.

### Simple Mode vs Advanced Mode

Configured under **Merchello → Configuration & Developer → Store Settings** ([Store Settings & Modes](../store-configuration/store-settings.md)):

- **Simple Mode** (single-warehouse default): manage **Shipping Rates**, **Destinations**, **Dispatch Address**, and **Click & Collect / Local Pickup** under **Merchello → Logistics → Shipping**. Globally enabled dynamic carriers work automatically in Simple Mode once a Dispatch Address is set. Checkout displays a single `"Shipping"` group label.
- **Advanced Mode** (multi-warehouse, supplier, or 3PL): manage regions, flat-rate options, multi-location Click & Collect, and per-warehouse `WarehouseProviderConfig` overrides (enable/disable toggles, percentage markups, transit-day overrides, and service exclusions) under **Merchello → Logistics → Warehouses → [Warehouse]**.
- **Global carrier credentials** always live under **Merchello → Configuration & Developer → Providers → Shipping** in both modes.

### Checkout Prerequisites

If checkout shows *"No shipping options available"*, verify:

1. **Warehouse origin address:** At least one warehouse has an origin country and postal code (created automatically by the Simple Mode Setup Wizard).
2. **Service regions enabled:** The warehouse covers the customer's shipping country/state (`Warehouse.CanServeRegion()`).
3. **Products assigned & packaged:** Each shippable product is linked to that warehouse (in stock or untracked) with package weights/dimensions for weight tiers or live carriers.
4. **Rates configured:** At least one Flat Rate option, **Click & Collect / Local Pickup**, **or** a Dynamic Provider enabled globally (**Merchello → Configuration & Developer → Providers → Shipping**) with a Dispatch/Origin Address set (and not disabled or excluding all services via per-warehouse `WarehouseProviderConfig` in Advanced Mode).

## Architecture & Single Sources of Truth

| Service | Responsibility | Source |
| --- | --- | --- |
| `IShippingService` | Basket/product shipping orchestration; resolves and invokes active `IOrderGroupingStrategy` | [IShippingService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/Interfaces/IShippingService.cs) |
| `IShippingQuoteService` | Quote retrieval and 10-minute caching (`shipping-quote:` prefix, `shipping-quotes` tag) | [IShippingQuoteService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/Interfaces/IShippingQuoteService.cs) |
| `IShippingCostResolver` | Flat-rate base cost, weight/price/quantity tiers, and postcode rule resolution | [ShippingCostResolver.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/ShippingCostResolver.cs) |

!!! important "Single sources of truth"
    Always enter through `IShippingService.GetShippingOptionsForBasket()` (never call grouping strategies directly), `IShippingQuoteService.GetQuotes*()`, and `IShippingCostResolver.ResolveBaseCost()`. Never reimplement cost-matching logic elsewhere.

### Flat-Rate Cost Resolution Priority

[`ShippingCostResolver.ResolveBaseCost()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/ShippingCostResolver.cs) evaluates destination costs in strict order: **1. State/Region** (`US` + `CA`) → **2. Country** (`US`, no region) → **3. Universal** (`*`, no region) → **4. `FixedCost` fallback** (only defaults to `0` for `flat-rate` when the option has zero `ShippingCosts`, zero `PriceTiers`, and zero `QuantityTiers`; otherwise unlisted destinations return `null` and are ineligible):

```csharp
decimal? cost = shippingCostResolver.ResolveBaseCost(
    costs: shippingOption.ShippingCosts, countryCode: "US", regionCode: "CA", fixedCostFallback: shippingOption.FixedCost);
```

### Shipping vs Fulfilment

| Concern | Shipping (`IShippingProvider`) | Fulfilment (`IFulfilmentProvider`) |
| --- | --- | --- |
| Purpose & Lifecycle | Checkout rates and delivery options (before payment) | 3PL submission, status tracking, inventory sync (post-payment) |
| Built-in providers | Flat Rate, FedEx, UPS, DHL Express, EasyPost, Shipmondo | ShipBob, Supplier Direct |

Never mix carrier quoting with warehouse submission. The only bridge is inferred `ShippingServiceCategory` (`Standard`, `Express`, `Overnight`, `Economy`), which fulfilment providers map to their own method names ([Fulfilment Overview](../fulfilment/fulfilment-overview.md)).

## Selection Key Contract & Product Restrictions

Shipping selections use a stable wire-protocol contract parsed by [`SelectionKeyExtensions`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Extensions/SelectionKeyExtensions.cs) (`TryParse()`, `IsLocalPickup()`, `TryParseLocalPickup()`):

| Type | Format | Example | Parsed Output |
| --- | --- | --- | --- |
| Flat-rate | `so:{guid}` | `so:a1b2c3d4-...` | `shippingOptionId` via `TryParse()` (legacy plain GUID also accepted) |
| Dynamic | `dyn:{provider}:{serviceCode}` | `dyn:fedex:FEDEX_GROUND` | `providerKey`, `serviceCode` via `TryParse()` |
| Local pickup (Click & Collect) | `pickup:{warehouseId}` | `pickup:a1b2c3d4-...` | `warehouseId` via `IsLocalPickup()` / `TryParseLocalPickup()` (sets `Order.FulfillmentType = ShipmentType.LocalPickup`, `ShippingProviderKey = "local-pickup"`) |

During order creation, parsed keys populate `Order.ShippingProviderKey`, `Order.ShippingServiceCode`, and `Order.ShippingServiceName`. Preserve `QuotedCosts` in the checkout session so dynamic rates shown at selection time match what the customer pays.

**Product-level shipping controls:**

- `ProductRoot.AllowExternalCarrierShipping = false`: suppresses dynamic carrier options for the entire shipping group containing that product (flat-rate only).
- `ProductRoot.IsDigitalProduct = true`: excluded from shipping groups entirely.
- `Product.ShippingRestrictionMode` (`None`, `AllowList`, `ExcludeList`): filters `AllowedShippingOptions` / `ExcludedShippingOptions`.

## Order Grouping Strategies

Order grouping splits a basket into one or more **OrderGroups** at checkout; each group gets its own shipping selector and becomes a separate `Order` under the single `Invoice`:

- **Single warehouse:** one group (`"Shipping"` in Simple Mode).
- **Multi-warehouse:** separate groups per origin (e.g., `"Shipment from London"` and `"Shipment from New York"`), each showing only that warehouse's options and summing into one checkout total.

### Default Strategy (`default-warehouse`)

[`DefaultOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/DefaultOrderGroupingStrategy.cs) (`"default-warehouse"`):

1. Fails fast if `ShippingAddress.CountryCode` is empty.
2. Skips `ProductRoot.IsDigitalProduct = true` items.
3. Selects warehouses via `IWarehouseService.SelectWarehouseForProduct()` in strict priority: `ProductRootWarehouse.PriorityOrder` → `Warehouse.CanServeRegion()` → stock (`Stock - Reserved >= quantity`).
4. Splits multi-warehouse stock cleanly across separate groups when no single warehouse can fulfil the quantity.
5. Groups items sharing the same warehouse and compatible shipping options (or per-line-item `LineItemShippingSelections` during order edits).
6. Sums each group's combined package weights and applies flat-rate weight tiers and postcode rules.
7. Queries `IShippingQuoteService.GetQuotesForWarehouseAsync()` sequentially per group (skipped if any item has `AllowExternalCarrierShipping = false`).

### Customizing Grouping

| Need | Recommended Approach |
| --- | --- |
| Standard single/multi-warehouse priority & split-stock routing | Keep `"default-warehouse"`. |
| Rename groups, filter options for specific buyers, add handling fees, or block delivery | Handle cancelable `OrderGroupingModifyingNotification` (without reimplementing allocation/quoting). |
| Group by a custom axis (marketplace `VendorId`, cold-chain, pre-order dates) | Implement [`IOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/Interfaces/IOrderGroupingStrategy.cs) ([Custom Order Grouping Strategies](../extending/custom-order-grouping.md)). |

Activate a custom strategy in `appsettings.json` (`OrderGroupingStrategyResolver` matches metadata key first, then `FullName`/`AssemblyQualifiedName`, falling back to `"default-warehouse"`; `ExtensionManager` discovers implementations automatically, or pass external assemblies to `AddMerchello(pluginAssemblies)`):

```json
{ "Merchello": { "OrderGroupingStrategy": "vendor-grouping" } }
```

!!! tip "Invariants for custom strategies"
    Fail fast with `OrderGroupingResult.Fail("Country required")` when `CountryCode` is empty; generate **deterministic `GroupId`** values (default: MD5 of `warehouseId` + sorted option IDs) so selections survive recalculations; call `.UnwrapJsonElement()` on `ExtendedData` values; honor `AllowExternalCarrierShipping = false` and skip `IsDigitalProduct = true`. `ShippingService` / `CheckoutService` publish `OrderGroupingModifyingNotification` (cancelable) and `OrderGroupingNotification` (read-only) centrally — strategies must **not** publish them directly.

| Type | Properties |
| --- | --- |
| `OrderGroup` | `GroupId` (`Guid`), `GroupName` (`string`), `WarehouseId` (`Guid?`, nullable for non-warehouse strategies), `LineItems` (`List<ShippingLineItem>`), `AvailableShippingOptions` (`List<ShippingOptionInfo>`), `SelectedShippingOptionId` (`string?`, `SelectionKey`), `Metadata` (`Dictionary<string, object>`) |
| `OrderGroupingContext` | `Basket`, `BillingAddress`/`ShippingAddress`, `CustomerId`/`CustomerEmail`, preloaded `Products` (`IReadOnlyDictionary<Guid, Product>`) & `Warehouses` (`IReadOnlyDictionary<Guid, Warehouse>`), `SelectedShippingOptions` (`GroupId → SelectionKey`), `LineItemShippingSelections` (`(WarehouseId, SelectionKey)` order-edit overrides), `ExtendedData` |

## Package Configuration and Customs HS Codes

Configure physical box weights and dimensions under **Merchello → Catalog & Marketing → Products → [Product]** (stored in metric units on [`ProductPackage`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductPackage.cs)):

| Property | Type | Unit | Notes |
| --- | --- | --- | --- |
| `Weight` | `decimal` | `kg` | Required for flat-rate weight tiers and live carrier quotes |
| `LengthCm`, `WidthCm`, `HeightCm` | `decimal?` | `cm` | Optional for flat-rate; strongly recommended for carrier dimensional weight |

- **Root vs variant inheritance:** `Product.PackageConfigurations` (when non-empty) **completely replaces** `ProductRoot.DefaultPackageConfigurations`; when empty, variants inherit root defaults:
  ```csharp
  var packages = product.PackageConfigurations.Count > 0
      ? product.PackageConfigurations
      : product.ProductRoot?.DefaultPackageConfigurations ?? [];
  ```
- **Multi-box products:** Multiple `ProductPackage` entries emit one `ShipmentPackage` per box per unit (e.g., qty `3` × `2` boxes = `6` packages).
- **Add-on weight merging:** Dependent add-ons (matched via `ExtendedData["ParentLineItemId"]`, falling back to `DependantLineItemSku`) add `ExtendedData["WeightKg"]` into the **first package** of each parent unit rather than creating synthetic extra boxes; if the parent has no packages, a single `ShipmentPackage(addonWeightPerUnit)` is created.
- **Carrier fallbacks & unit conversions:** All 5 dynamic providers fall back to a single `0.5 kg` package if no positive package weight is configured. FedEx (US origins) and UPS (US/PR origins) automatically convert metric packages to `lb` and rounded-up whole `in`, while non-US origins send `kg` and whole `cm` (UPS adds a `10 × 10 × 10 cm` fallback for GB/PL domestic shipments without dimensions); DHL Express sends `kg` (min `0.1 kg`) and `cm` (defaulting missing dimensions to `10 × 10 × 10 cm`); EasyPost converts `kg → oz` (min `0.1 oz`) and `cm → in`; Shipmondo converts `kg → rounded-up integer g` and rounds dimensions up (`Math.Ceiling`) to whole `cm`.
- **Customs HS codes:** Store Harmonized System tariff codes at the variant level on `Product.HsCode` (consumed by carrier integrations and fulfilment product sync).

## `IShippingService` Reference & Shipping Tax

| Method | Purpose |
| --- | --- |
| `GetShippingOptionsForBasket(parameters, ct)` | Grouped shipping options via active `IOrderGroupingStrategy` |
| `GetShippingSummaryForReview(basket, address, selections, ct)` | Shipping summary for order review |
| `GetRequiredWarehouses(basket, address, ct)` | Warehouses required to fulfil the basket |
| `GetAllShippingOptions(ct)` | All configured shipping options |
| `GetShippingOptionsForProductAsync(productId, country, region, ct)` | Product-page delivery estimates |
| `GetShippingOptionByIdAsync(id, ct)` | Single shipping option by ID |
| `GetShippingOptionsForWarehouseAsync(warehouseId, country, state, ct)` | Eligible options for a warehouse to a destination |
| `GetFulfillmentOptionsForProductAsync(productId, country, state, ct)` | Best fulfilling warehouse and stock status for a destination |
| `GetDefaultFulfillingWarehouseAsync(productId, ct)` | Default highest-priority warehouse with stock when no address is known |

**Shipping tax** is resolved via [`ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Interfaces/ITaxProviderManager.cs) returning [`ShippingTaxConfigurationResult`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Models/ShippingTaxConfigurationResult.cs) (`NotTaxed`, `FixedRate`, `Proportional` via `ITaxCalculationService.CalculateProportionalShippingTax()`, or `ProviderCalculated`). Never hardcode rates or duplicate proportional math — see [Shipping Tax](../tax/shipping-tax.md).

## Next Steps

- [Flat Rate Shipping](flat-rate-shipping.md): destination pricing, weight tiers, postcode rules, and setup recipes
- [Dynamic Shipping Providers](dynamic-shipping-providers.md): FedEx, UPS, DHL Express, EasyPost, and Shipmondo setup
- [Custom Order Grouping Strategies](../extending/custom-order-grouping.md): step-by-step custom `IOrderGroupingStrategy` walkthrough
- [Shipments](shipments.md): creating shipments and tracking numbers after checkout
- [Checkout Steps](../checkout/checkout-steps.md): wiring shipping selectors on the storefront
- [Creating Shipping Providers](../extending/creating-shipping-providers.md): authoring a custom carrier integration
- [Notification System](../notifications/notification-system.md): handling `OrderGroupingModifyingNotification`
