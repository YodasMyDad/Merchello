# Checkout Shipping Selection

During checkout, physical basket items are split into **order groups** (by warehouse by default). Each group gets eligible shipping options, requires one selection before payment, and becomes a separate `Order` on the invoice.

Source: [ICheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) · [DefaultOrderGroupingStrategy.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/DefaultOrderGroupingStrategy.cs) · [OrderGroup.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/Models/OrderGroup.cs)

## Order Grouping

Grouping is pluggable via `IOrderGroupingStrategy` (discovered by `ExtensionManager`) and selected by top-level `Merchello:OrderGroupingStrategy` (default `"default-warehouse"`):

```json
{ "Merchello": { "OrderGroupingStrategy": "vendor-grouping" } }
```

`default-warehouse` groups physical items by warehouse (splitting multi-warehouse stock allocations proportionally and skipping digital products). See [Custom Order Grouping](../extending/custom-order-grouping.md).

`GetOrderGroupsParameters` requires both `Basket` and `Session` (for shipping address and prior selections):

```csharp
var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
var result = await checkoutService.GetOrderGroupsAsync(
    new GetOrderGroupsParameters { Basket = basket, Session = session }, ct);
// Each group: GroupId (deterministic), GroupName, WarehouseId?, LineItems,
//             AvailableShippingOptions, SelectedShippingOptionId
```

Empty `ShippingAddress.CountryCode` fails with `"Shipping address must have a valid country code"`. Flat-rate weight tiers are recomputed against final per-group package weight, then dynamic carrier quotes run sequentially (Umbraco's `EFCoreScope` uses `AsyncLocal` state and does not support concurrency). Publishes cancelable `OrderGroupingModifyingNotification` and `OrderGroupingNotification`.

## Flat-Rate vs Dynamic Shipping

| Aspect | Flat-Rate (`flat-rate`) | Dynamic Live-Rate (built-in: UPS, FedEx, DHL Express, EasyPost, Shipmondo) |
|--------|-------------------------|------------------------------------------|
| **Pricing** | `IShippingCostResolver.ResolveBaseCost()`: `State → Country → Universal(*) → FixedCost` (+ weight tiers) | Live carrier API via `IShippingQuoteService` (`UsesLiveRates = true`), cached under `shipping-quote:` |
| **Selection key** | `so:{shippingOptionGuid}` | `dyn:{providerKey}:{serviceCode}` (e.g. `dyn:fedex:FEDEX_GROUND`) |
| **Visibility** | Enabled provider + destination cost | Enabled provider + `WarehouseProviderConfig` |
| **Product opt-out** | Product shipping exclusions | `ProductRoot.AllowExternalCarrierShipping = false` skips dynamic options for the whole group |

!!! warning "Selection Key Contract"
    Do not invent custom formats — `SelectionKeyExtensions.TryParse` parses `so:{guid}` and `dyn:{provider}:{serviceCode}` across validation, order creation, and fulfilment.

## Saving Selections & Quoted Rates

```csharp
var result = await checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
{
    Basket = basket,
    Session = session,
    Selections = new() { [group1Id] = "so:flat-rate-guid", [group2Id] = "dyn:fedex:FEDEX_GROUND" },
    DeliveryDates = null // optional Dictionary<Guid, DateTime>
}, ct);
```

`SaveShippingSelectionsAsync` validates selections, honours server-stored `session.QuotedShippingCosts` using `Math.Min(liveCost, quotedCost)` (client-submitted `QuotedCosts` are never trusted for charging, so customers never pay more than quoted and still get rate drops), recalculates totals via `CalculateBasketAsync()`, refreshes promotional discounts, persists the **basket** to DB, saves selections/quotes to `HttpContext.Session`, sets `CurrentStep = CheckoutStep.Payment`, and publishes `ShippingSelectionChangedNotification`.

**Single-page initialize:** `POST /api/merchello/checkout/initialize` (`{ "countryCode": "GB", "autoSelectShipping": true }`) restores valid `previousShippingSelections` first, then auto-selects remaining groups using the store strategy (cheapest by default), returning `shippingGroups`, `combinedShippingTotal`, and `formattedCombinedShippingTotal`.

## Pre-Checkout Shipping Estimate

```javascript
const res = await fetch('/api/merchello/storefront/basket/estimated-shipping?countryCode=GB');
const data = await res.json();
// displayEstimatedShipping, formattedDisplayEstimatedShipping, displayTotal, formattedDisplayTotal, displayTax, groupCount
```

`countryCode` and `regionCode` are optional (falling back to the storefront location cookie). Auto-selects the cheapest option per group and returns `EstimatedShippingDto` without saving to session or DB.

## Order Mapping

At order creation (`InvoiceService`), `SelectionKeyExtensions.TryParse` populates `Order`-level fields (not `Invoice`):

| Selection Key | `Order` Fields |
|---------------|----------------|
| `so:{guid}` | `ShippingProviderKey = option.ProviderKey` (typically `"flat-rate"`), `ShippingServiceCode` from option |
| `dyn:{provider}:{serviceCode}` | `ShippingProviderKey = {provider}`, `ShippingServiceCode = {serviceCode}` |
| *(Digital-only order)* | `ShippingProviderKey = "digital"`, `ShippingServiceCode = "digital"`, `ShippingServiceName = "Digital delivery"` |

Physical orders also store `ShippingServiceName`, `ShippingServiceCategory`, `QuotedShippingCost`, and `QuotedAt` to drive fulfilment routing (`category → default provider method → raw service code`).

See [Shipping Overview](../shipping/shipping-overview.md), [Dynamic Shipping Providers](../shipping/dynamic-shipping-providers.md), [Shipping Tax](../tax/shipping-tax.md), and [Fulfilment Overview](../fulfilment/fulfilment-overview.md).
