---
description: Learn how Merchello groups basket items into shipments, quotes flat-rate and live carrier rates (FedEx, UPS, DHL Express, EasyPost, Shipmondo), validates 30-minute quotes, and maps selections onto orders.
---

# Checkout Shipping Selection

During checkout, physical items in the basket are split into **order groups** (by warehouse by default). Each group displays eligible shipping options, requires one selection before payment, and becomes a separate `Order` on the created invoice.

Sources: [ICheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) · [DefaultOrderGroupingStrategy.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/DefaultOrderGroupingStrategy.cs) · [OrderGroup.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/Models/OrderGroup.cs)

## Order Grouping

Grouping is pluggable via `IOrderGroupingStrategy` (discovered automatically by `ExtensionManager`) and selected via `Merchello:OrderGroupingStrategy` in `appsettings.json` (default `"default-warehouse"`):

```json
{
  "Merchello": {
    "OrderGroupingStrategy": "vendor-grouping"
  }
}
```

The default `"default-warehouse"` strategy groups physical items by warehouse (splitting multi-warehouse stock allocations proportionally and skipping digital items). See [Custom Order Grouping](../extending/custom-order-grouping.md).

`GetOrderGroupsParameters` requires both `Basket` and `Session` (for shipping destination and prior selections):

```csharp
var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
var result = await checkoutService.GetOrderGroupsAsync(
    new GetOrderGroupsParameters { Basket = basket, Session = session }, ct);
// Each group: GroupId (deterministic), GroupName, WarehouseId?, LineItems,
//             AvailableShippingOptions, SelectedShippingOptionId
```

An empty `ShippingAddress.CountryCode` fails with `"Shipping address must have a valid country code"`. Flat-rate weight tiers are recomputed against final per-group package weight, then dynamic carrier quotes run sequentially (Umbraco's `EFCoreScope` uses `AsyncLocal` ambient state and does not allow concurrent DB calls on one scope). Grouping publishes cancelable `OrderGroupingModifyingNotification` and `OrderGroupingNotification`.

## Flat-Rate vs. Dynamic Live-Rate Shipping

| Aspect | Flat-Rate (`flat-rate`) | Dynamic Live-Rate (FedEx, UPS, DHL Express, EasyPost, Shipmondo) |
|--------|-------------------------|------------------------------------------------------------------|
| **Pricing** | `IShippingCostResolver.ResolveBaseCost()`: `State → Country → Universal(*) → FixedCost` (+ weight tiers) | Live carrier API via `IShippingQuoteService` (`UsesLiveRates = true`), cached 10 min under `shipping-quote:` |
| **Selection key** | `so:{shippingOptionGuid}` | `dyn:{providerKey}:{serviceCode}` (e.g., `dyn:fedex:FEDEX_GROUND`, `dyn:easypost:USPS:Priority`) |
| **Visibility** | Enabled provider + destination cost | Enabled provider + `WarehouseProviderConfig` |
| **Product opt-out** | Product shipping restrictions (`AllowList`/`ExcludeList`) | `ProductRoot.AllowExternalCarrierShipping = false` skips dynamic options for the whole group |

!!! warning "Selection Key Contract"
    Do not invent custom key formats — `SelectionKeyExtensions.TryParse` parses `so:{guid}` and `dyn:{provider}:{serviceCode}` across validation, order creation, and fulfilment routing.

## Saving Selections & Quoted Rate Protection

```csharp
var result = await checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
{
    Basket = basket,
    Session = session,
    Selections = new() { [group1Id] = "so:flat-rate-guid", [group2Id] = "dyn:fedex:FEDEX_GROUND" },
    DeliveryDates = null // optional Dictionary<Guid, DateTime>
}, ct);
```

`SaveShippingSelectionsAsync` validates selections, recalculates totals via `CalculateBasketAsync()`, refreshes promotional discounts, persists the **basket** to the database, stores selections and quotes in `HttpContext.Session`, sets `CurrentStep = CheckoutStep.Payment`, and publishes `ShippingSelectionChangedNotification`.

### 30-Minute Quote Expiry & Basket Fingerprint Invalidation

Client-submitted `QuotedCosts` are never trusted for charging. Instead, Merchello honours server-recorded `session.QuotedShippingCosts` using `Math.Min(liveCost, quotedCost)` — so shoppers never pay more than quoted while still benefiting if a rate drops — **only while the quote remains valid**:

- **30-minute expiry:** Quotes expire after **30 minutes** (`QuotedShippingCost.DefaultQuoteLifetime`).
- **Basket fingerprint check:** Each quote stores a SHA-256 `BasketFingerprint` computed from destination country/region/postal code and basket line items/quantities, plus the exact `SelectionKey`. If the shopper changes items, quantities, shipping destination, or shipping option — or takes longer than 30 minutes — the stale quote is automatically invalidated and fresh rates are used.

### Single-Page Initialization

`POST /api/merchello/checkout/initialize` (`{ "countryCode": "GB", "autoSelectShipping": true }`) restores valid `previousShippingSelections` first, then auto-selects remaining groups using `Merchello:ShippingAutoSelectStrategy` (`"cheapest"` by default), returning `shippingGroups`, `combinedShippingTotal`, and `formattedCombinedShippingTotal`.

## Pre-Checkout Shipping Estimate

To display an estimate on your basket page without saving anything to session or DB:

```javascript
const res = await fetch('/api/merchello/storefront/basket/estimated-shipping?countryCode=GB');
const data = await res.json();
// displayEstimatedShipping, formattedDisplayEstimatedShipping, displayTotal, formattedDisplayTotal, displayTax, groupCount
```

`countryCode` and `regionCode` are optional (falling back to the storefront location cookie).

## Order Mapping

At order creation (`InvoiceService`), `SelectionKeyExtensions.TryParse` writes shipping metadata onto each `Order` (not `Invoice`):

| Selection Key | `Order` Fields |
|---------------|----------------|
| `so:{guid}` | `ShippingProviderKey = option.ProviderKey` (typically `"flat-rate"`), `ShippingServiceCode` from option |
| `dyn:{provider}:{serviceCode}` | `ShippingProviderKey = {provider}`, `ShippingServiceCode = {serviceCode}` |
| *(Digital-only order)* | `ShippingProviderKey = "digital"`, `ShippingServiceCode = "digital"`, `ShippingServiceName = "Digital delivery"` |

Physical orders also store `ShippingServiceName`, `ShippingServiceCategory`, `QuotedShippingCost`, and `QuotedAt` to drive fulfilment service mapping (`category → default provider method → raw service code`).

## Related Guides

- [Shipping Overview](../shipping/shipping-overview.md) — flat-rate and carrier shipping architecture
- [Dynamic Shipping Providers](../shipping/dynamic-shipping-providers.md) — configure FedEx, UPS, DHL Express, EasyPost, and Shipmondo
- [Checkout Session](./checkout-session.md) — `QuotedShippingCost` and session timeouts
- [Shipping Tax](../tax/shipping-tax.md) — proportional, fixed-rate, and provider-calculated shipping tax
- [Fulfilment Overview](../fulfilment/fulfilment-overview.md) — mapping order shipping services to 3PL providers
