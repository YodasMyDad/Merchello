# Checkout Session

Per-basket checkout state stored in `HttpContext.Session` (not the database) as JSON under `MerchelloCheckout_{basketId}`. While the basket persists line items, totals, and latest addresses in the database, the session holds in-flight state: shipping selections, server-quoted carrier rates, delivery dates, upsell attribution, and the active `InvoiceId` used to enforce payment ownership.

Source: [CheckoutSession.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/CheckoutSession.cs) · [CheckoutSessionService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/CheckoutSessionService.cs)

## Session Model

| Property | Type | Purpose |
|----------|------|---------|
| `BasketId` | `Guid` | Basket owning the session |
| `BillingAddress`, `ShippingAddress` | `Address` | Captured addresses |
| `ShippingSameAsBilling` | `bool` | Whether shipping mirrors billing |
| `SelectedShippingOptions` | `Dictionary<Guid, string>` | GroupId (or WarehouseId) → selection key (`so:{guid}` or `dyn:{provider}:{serviceCode}`) |
| `QuotedShippingCosts` | `Dictionary<Guid, QuotedShippingCost>` | GroupId → server-recorded `(decimal Cost, DateTime QuotedAt)` |
| `SelectedDeliveryDates` | `Dictionary<Guid, DateTime>` | Optional per-group requested delivery dates |
| `CurrentStep` | `CheckoutStep` | Current progress (default `Information`) |
| `AcceptsMarketing` | `bool` | Marketing opt-in flag |
| `CreatedAt`, `LastActivityAt` | `DateTime` | Sliding/absolute timeout tracking |
| `InvoiceId` | `Guid?` | Created invoice ID for payment ownership checks |
| `UpsellImpressions`, `RemovedAutoAddUpsells` | `List<...>` | Upsell attribution and auto-add suppression |

**Timeouts (`Merchello:Checkout`):** `SessionSlidingTimeoutMinutes` (`30`, `0` disables; refreshed on every `GetSessionAsync`), `SessionAbsoluteTimeoutMinutes` (`240`, `0` disables), and `LogSessionExpirations` (`true`). Missing or expired sessions return a fresh session at `CheckoutStep.Information`.

## ICheckoutSessionService

!!! tip "Prefer `ICheckoutService`"
    `ICheckoutService.SaveAddressesAsync()` and `SaveShippingSelectionsAsync()` wrap session saves with basket recalculation, promotional discount refresh, notifications, and DB persistence.

| Method | Behaviour |
|--------|-----------|
| `GetSessionAsync(basketId, ct)` | Loads session, checks expiry, refreshes `LastActivityAt`, or returns fresh session |
| `SaveAddressesAsync(params, ct)` | Saves addresses + `AcceptsMarketing`; **clears `SelectedShippingOptions` and `SelectedDeliveryDates` when shipping country changes** |
| `SaveEmailAsync(basketId, email, ct)` | Updates `BillingAddress.Email` only (keeps shipping selections) |
| `SetCurrentStepAsync(basketId, step, ct)` | Sets `CurrentStep` |
| `SaveShippingSelectionsAsync(params, ct)` | Saves `Selections`, optional `DeliveryDates`, and `QuotedCosts` |
| `SetInvoiceIdAsync(basketId, invoiceId, ct)` | Binds active invoice ID for `CheckoutPaymentsOrchestrationService.ValidateInvoiceCheckoutOwnershipAsync` |
| `AddUpsellImpressionsAsync(params, ct)` / `TrackRemovedAutoAddAsync(basketId, record, ct)` | Tracks upsell impressions and customer-removed auto-add items in session |
| `CacheBasket(basket)` / `GetCachedBasket()` | Per-request basket cache in `HttpContext.Items["merchello:Basket"]` |
| `ClearSessionAsync(basketId, ct)` | Deletes the session entry after order completion |

## Usage

```csharp
// Early email capture (does not clear shipping selections)
await checkoutSessionService.SaveEmailAsync(basketId, "customer@example.com", ct);

// Addresses (domain Address models; Shipping ignored when SameAsBilling = true)
await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
{
    BasketId = basketId, Billing = billing, Shipping = shipping, SameAsBilling = true, AcceptsMarketing = false
}, ct);

// Shipping selections + server-quoted costs
await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
{
    BasketId = basketId,
    Selections = new() { [group1Id] = "so:flat-rate-guid", [group2Id] = "dyn:fedex:FEDEX_GROUND" },
    QuotedCosts = new()
    {
        [group1Id] = new QuotedShippingCost(5.99m, DateTime.UtcNow),
        [group2Id] = new QuotedShippingCost(12.50m, DateTime.UtcNow)
    }
}, ct);

// Bind invoice for payment ownership validation, then clear after completion
await checkoutSessionService.SetInvoiceIdAsync(basketId, invoiceId, ct);
await checkoutSessionService.ClearSessionAsync(basketId, ct);
```

- **Selection keys (`so:{guid}` / `dyn:{provider}:{serviceCode}`):** Parsed by `SelectionKeyExtensions.TryParse` into `Order.ShippingProviderKey`, `Order.ShippingServiceCode`, and `Order.ShippingServiceName` at order creation ([Checkout Shipping](checkout-shipping.md)).
- **Quoted cost protection:** `CheckoutService.SaveShippingSelectionsAsync` honours server-stored `QuotedShippingCosts` using `Math.Min(liveCost, quotedCost)` so customers never pay more than quoted while still getting rate drops. See also [Checkout Addresses](checkout-addresses.md).
