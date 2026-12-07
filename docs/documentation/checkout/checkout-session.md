---
description: Understand how Merchello stores in-flight checkout state in HttpContext.Session, including sliding/absolute timeouts, shipping selections, and 30-minute fingerprinted shipping quotes.
---

# Checkout Session

Merchello stores transient, per-basket checkout state in `HttpContext.Session` (not the database) as camelCase JSON under `MerchelloCheckout_{basketId}`. While the database `Basket` persists line items, totals, and latest addresses, `CheckoutSession` tracks in-flight checkout progress: shipping selections, server-quoted carrier rates, delivery dates, upsell attribution, and the active `InvoiceId` used for payment ownership checks.

Sources: [CheckoutSession.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/CheckoutSession.cs) · [QuotedShippingCost.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/QuotedShippingCost.cs) · [CheckoutSessionService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/CheckoutSessionService.cs)

## Session Model

| Property | Type | Default / Purpose |
|----------|------|-------------------|
| `BasketId` | `Guid` | Basket owning this checkout session |
| `BillingAddress`, `ShippingAddress` | `Address` | Captured checkout addresses |
| `ShippingSameAsBilling` | `bool` | Defaults to **`true`**; whether shipping mirrors billing |
| `SelectedShippingOptions` | `Dictionary<Guid, string>` | GroupId (or WarehouseId) → selection key (`so:{guid}` or `dyn:{provider}:{serviceCode}`) |
| `QuotedShippingCosts` | `Dictionary<Guid, QuotedShippingCost>` | GroupId → server-recorded quote (`Cost`, `QuotedAt`, `SelectionKey`, `BasketFingerprint`, `RatesIncludeTax`) |
| `SelectedDeliveryDates` | `Dictionary<Guid, DateTime>` | Optional per-group requested delivery dates |
| `CurrentStep` | `CheckoutStep` | Current progress (default `CheckoutStep.Information`) |
| `AcceptsMarketing` | `bool` | Marketing opt-in flag |
| `CreatedAt`, `LastActivityAt` | `DateTime` | Sliding and absolute timeout timestamps (UTC) |
| `InvoiceId` | `Guid?` | Active invoice ID used for payment ownership checks |
| `UpsellImpressions`, `RemovedAutoAddUpsells` | `List<...>` | Upsell conversion attribution and auto-add suppression |

### Quoted Shipping Costs & 30-Minute Expiry

Each entry in `QuotedShippingCosts` is a [`QuotedShippingCost`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/QuotedShippingCost.cs) record:

```csharp
public record QuotedShippingCost(
    decimal Cost,
    DateTime QuotedAt,
    string? SelectionKey = null,
    string? BasketFingerprint = null,
    bool RatesIncludeTax = false);
```

- **30-minute lifetime (`DefaultQuoteLifetime`):** Quotes expire automatically after **30 minutes** (`TimeSpan.FromMinutes(30)`).
- **Scoped validation (`IsValidFor`):** A stored quote only applies when it is unexpired, matches the exact `SelectionKey`, and matches `BasketFingerprint` (a SHA-256 hash of destination country/region/postal code plus basket items and quantities). If the shopper edits their cart or address, the stale quote is automatically discarded.
- **Rate protection:** When valid, `CheckoutService.SaveShippingSelectionsAsync` honours `Math.Min(liveCost, quotedCost)` so shoppers never pay more than quoted while still benefiting if a live rate drops.

### Session Timeouts

Configured under `Merchello:Checkout` (see [Configuration Reference](../getting-started/configuration-reference.md#checkout-infrastructure-settings)):

- `SessionSlidingTimeoutMinutes`: **`30`** (`0` disables; refreshed on every `GetSessionAsync`)
- `SessionAbsoluteTimeoutMinutes`: **`240`** (`0` disables)
- `LogSessionExpirations`: **`true`**

Merchello automatically configures ASP.NET Core `SessionOptions.IdleTimeout` to be at least `SessionSlidingTimeoutMinutes` so ASP.NET Core's 20-minute default never silently truncates active checkout sessions. Missing or expired sessions return a fresh `CheckoutSession` reset to `CheckoutStep.Information` (with `ShippingSameAsBilling = true`).

!!! tip "Split-origin headless SPAs"
    When your SPA runs on a different origin from Umbraco, configure `"Merchello:Cookies": { "SameSite": "None" }` (and optional `"Domain"`) in `appsettings.json`. Merchello automatically aligns ASP.NET Core `SessionOptions.Cookie` (`SameSite`, `Secure = CookieSecurePolicy.Always`, `Domain`) so `CheckoutSession` persists across cross-origin requests. See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md).

## `ICheckoutSessionService`

!!! tip "Prefer `ICheckoutService` for checkout mutations"
    `ICheckoutService.SaveAddressesAsync()` and `SaveShippingSelectionsAsync()` wrap session saves with basket recalculation, promotional discount refresh, notifications, and database persistence. Call `ICheckoutSessionService` directly only when reading or managing session state explicitly.

| Method | Behaviour |
|--------|-----------|
| `GetSessionAsync(basketId, ct)` | Loads session, checks sliding/absolute expiry, refreshes `LastActivityAt`, or returns a fresh session |
| `SaveAddressesAsync(params, ct)` | Saves addresses and `AcceptsMarketing`; **clears `SelectedShippingOptions` and `SelectedDeliveryDates` when the shipping country changes** |
| `SaveEmailAsync(basketId, email, ct)` | Updates `BillingAddress.Email` only (preserves shipping selections) |
| `SetCurrentStepAsync(basketId, step, ct)` | Updates `CurrentStep` |
| `SaveShippingSelectionsAsync(params, ct)` | Saves `Selections`, optional `DeliveryDates`, and server `QuotedCosts` |
| `SetInvoiceIdAsync(basketId, invoiceId, ct)` | Binds the active invoice ID for `ValidateInvoiceCheckoutOwnershipAsync` |
| `AddUpsellImpressionsAsync(params, ct)` / `TrackRemovedAutoAddAsync(basketId, record, ct)` | Tracks upsell impressions and shopper-removed auto-add items in session |
| `CacheBasket(basket)` / `GetCachedBasket()` | Per-request basket cache in `HttpContext.Items["merchello:Basket"]` |
| `ClearSessionAsync(basketId, ct)` | Removes the session entry after order completion |

## Usage Example

```csharp
// Early email capture (preserves shipping selections)
await checkoutSessionService.SaveEmailAsync(basketId, "customer@example.com", ct);

// Addresses (domain Address models; Shipping is ignored when SameAsBilling = true)
await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
{
    BasketId = basketId,
    Billing = billing,
    Shipping = shipping,
    SameAsBilling = true,
    AcceptsMarketing = false
}, ct);

// Shipping selections + server-quoted costs (30-minute lifetime, fingerprinted to basket)
var fingerprint = QuotedShippingCost.ComputeBasketFingerprint(basket);
await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
{
    BasketId = basketId,
    Selections = new() { [group1Id] = "so:flat-rate-guid", [group2Id] = "dyn:fedex:FEDEX_GROUND" },
    QuotedCosts = new()
    {
        [group1Id] = new QuotedShippingCost(5.99m, DateTime.UtcNow, "so:flat-rate-guid", fingerprint),
        [group2Id] = new QuotedShippingCost(12.50m, DateTime.UtcNow, "dyn:fedex:FEDEX_GROUND", fingerprint)
    }
}, ct);

// Bind invoice for payment ownership checks, then clear after completion
await checkoutSessionService.SetInvoiceIdAsync(basketId, invoiceId, ct);
await checkoutSessionService.ClearSessionAsync(basketId, ct);
```

## Next Steps

- [Shipping Selection](./checkout-shipping.md): selection key format, live quotes, and order mapping
- [Checkout Addresses](./checkout-addresses.md): address validation and lookup
- [Checkout Flow Overview](./checkout-flow.md): end-to-end checkout lifecycle
