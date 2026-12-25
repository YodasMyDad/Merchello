---
description: Configure and render product recommendations, checkout order bumps, auto-add upsells, one-click post-purchase offers, and rate-limited upsell analytics events in Merchello.
---

# Upsells and Post-Purchase Offers

Merchello recommends additional products across the shopping journey via backoffice `UpsellRule` definitions. [`IUpsellEngine`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/Interfaces/IUpsellEngine.cs) evaluates triggers, eligibility, scheduling, and regional availability without mutating the basket.

Two opt-in mechanisms extend beyond read-only suggestions:

- **Auto-add upsells:** rules with `AutoAddToBasket = true` are added on `BasketItemAddedNotification` by `AutoAddUpsellHandler` (priority `2300`); if a shopper removes an auto-added item, `AutoAddRemovalTracker` (priority `2300`) suppresses re-adding it for that basket. A rule adds one unit of a product, once: more of the trigger product, or a changed recommendation, adds nothing. Units that the shopper adds themselves stay when the trigger product is removed, and when the shopper signs in. Basket items name the product that brought them along in `autoAddedForProductName` (null for a rule on the basket's value). Analytics credits the rule with its own unit only.
- **Post-purchase upsells:** run **after** successful payment via [`IPostPurchaseUpsellService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/Interfaces/IPostPurchaseUpsellService.cs) (`PaymentPostPurchaseHandler`, priority `1900`), charging a vaulted payment method and editing the paid invoice.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/upsells</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Backoffice Upsells Workspace](../assets/screenshots/backoffice-upsells.png){ loading=lazy }

<figcaption><strong>Backoffice Upsell Rules:</strong> Manage Post Purchase, Inline, Order Bump, and Interstitial rules with impression, CTR, conversion, and revenue analytics.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/basket</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Storefront Basket Upsell Suggestions](../assets/screenshots/storefront-basket.png){ loading=lazy }

<figcaption><strong>Storefront Delivery:</strong> Free-shipping threshold prompts and inline cross-sells rendered directly on the basket and checkout pages.</figcaption>
</figure>
</div>

## Display Locations & Checkout Modes

[`UpsellDisplayLocation`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/UpsellDisplayLocation.cs) (`[Flags]` integer enum): `Checkout` (`1`, supports `Inline`/`Interstitial`/`OrderBump`), `Basket` (`2`), `ProductPage` (`4`), `Email` (`8`, enriched by `UpsellEmailEnrichmentHandler`, priority `2050`), and `Confirmation` (`16`, `CheckoutUpsellMode.PostPurchase` runs here).

`checkoutMode` ([`CheckoutUpsellMode.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/CheckoutUpsellMode.cs)): `Inline` (collapsible section), `Interstitial` (full-panel offer before checkout form until dismissed), `OrderBump` (checkout checkbox; `defaultChecked: true` pre-selects), or `PostPurchase` (one-click post-payment offer requiring a vaulted payment method).

## Fetching Storefront Suggestions

[`StorefrontUpsellController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontUpsellController.cs) (`merchello-storefront` OpenAPI spec):

| Method | Route | Notes |
| --- | --- | --- |
| `GET` | `/api/merchello/storefront/upsells?location=Basket&countryCode=GB&regionCode=ENG` | Evaluates current basket at `location`. Optional `countryCode`/`regionCode` fall back to basket shipping address, then `IStorefrontContextService.GetDisplayContextAsync()`. |
| `GET` | `/api/merchello/storefront/upsells/product/{productId}?countryCode=GB&regionCode=ENG` | Evaluates rules for a specific product at `ProductPage` (`4`). Falls back to storefront shipping location, then display context. |

Both return `UpsellSuggestionDto[]` with prices already resolved in display currency:

- **Group fields:** `upsellRuleId`, `heading`, `message`, `checkoutMode`, `defaultChecked`, `displayStyles`, `products[]`.
- **Product fields:** `productId`, `productRootId`, `name`, `description`, `sku`, `price`, `formattedPrice`, `priceIncludesTax`, `taxRate` (percentage, e.g. `20`), `taxAmount`, `formattedTaxAmount`, `onSale`, `previousPrice`, `formattedPreviousPrice`, `url`, `imageUrl`, `productTypeName`, `availableForPurchase`, `hasVariants`, `variants[]` (`productId`, `name`, `sku`, `price`, `formattedPrice`, `availableForPurchase`). When `DisplayPricesIncTax = false`, `priceIncludesTax = false`, `taxRate = 0`, and `taxAmount`/`formattedTaxAmount` are `null`.

### Storefront View & JavaScript Integration

The starter site renders product upsells in [`_ProductUpsells.cshtml`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductUpsells.cshtml) via [`merchello-api.js`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/wwwroot/scripts/merchello-api.js). Note that the `x-for` / `x-text` / `@click` template snippet below is **Starter-Site Alpine.js markup** (Merchello's built-in checkout uses Light-DOM Lit; adapt the bindings to your storefront framework):

```javascript
const productRes = await MerchelloApi.upsells.getProductSuggestions(productId);
const basketRes = await MerchelloApi.upsells.getSuggestions("Basket", { countryCode, regionCode });
```

```html
<!-- Starter-Site Alpine.js example (built-in checkout uses Light-DOM Lit) -->
<template x-for="suggestion in upsellSuggestions" :key="suggestion.upsellRuleId">
    <section class="product-upsells">
        <h2 x-text="suggestion.heading"></h2>
        <div class="row g-3">
            <template x-for="product in suggestion.products" :key="product.productId">
                <a :href="product.url || '#'" @click="trackProductUpsellClick(suggestion.upsellRuleId, product.productId)">
                    <img x-show="product.imageUrl" :src="product.imageUrl" :alt="product.name">
                    <h6 x-text="product.name"></h6>
                    <div x-text="product.formattedPrice"></div>
                </a>
            </template>
        </div>
    </section>
</template>
```

## Post-Purchase Upsells

Requirements: `Merchello:Upsells:EnablePostPurchase = true` (default), an **authenticated customer** (guests excluded), a payment provider with `SupportsVaultedPayments = true` and `IsVaultingEnabled = true` plus a saved payment method for that customer, active rules targeting `UpsellDisplayLocation.Confirmation` (`16`) with `CheckoutUpsellMode.PostPurchase`, and a valid `Constants.Cookies.ConfirmationToken` (`Merchello.ConfirmationToken`) cookie matching `invoiceId`.

When eligible, `PaymentPostPurchaseHandler` places the invoice's orders `OnHold` for `PostPurchaseFulfillmentHoldMinutes` (default `5` min). An order that is already on hold gets no offer. Neither does an order that somebody placed with the email address of an account without signing in to it. Only the signed-in account holder can be charged, so only they get the offers and see the saved payment method: for anybody else `GET /post-purchase/{invoiceId}` answers `404` (not signed in) or `403` (another member). Ending the window only releases orders the window put on hold. An order that staff, a payment dispute, or a 3PL also put on hold stays `OnHold` until staff release it. Payment completion DTOs (`ProcessPaymentResultDto`, `PaymentReturnResultDto`, `ExpressCheckoutResponseDto`, `CaptureWidgetOrderResultDto`) expose `hasPostPurchaseOffers` for headless routing; non-post-purchase `Confirmation` upsells return in `OrderConfirmationDto.confirmationUpsells` via `GET /api/merchello/checkout/confirmation/{invoiceId}`.

Routed under `/api/merchello/checkout/post-purchase` ([`PostPurchaseUpsellController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PostPurchaseUpsellController.cs)). All `POST` mutation routes (`/preview`, `/add`, `/skip`) enforce **`StorefrontCsrfValidator`** (same-origin / configured CORS validation), and every endpoint enforces dual **per-IP** (`post-purchase-ip:{action}:{ip}`) and **per-IP+invoice** (`post-purchase:{action}:{ip}:{invoiceId}`) 1-minute rate limits (`429 Too Many Requests`):

| Method | Route | Rate Limit (IP / IP+Invoice per min) | Payload / Behavior |
| --- | --- | --- | --- |
| `GET` | `/api/merchello/checkout/post-purchase/{invoiceId}` | **60 / 30** | Available suggestions, saved method summary, remaining window seconds |
| `POST` | `/api/merchello/checkout/post-purchase/{invoiceId}/preview` | **60 / 20** | Preview delta price, tax, and shipping (`{ productId, quantity, addons }`); enforces `StorefrontCsrfValidator` |
| `POST` | `/api/merchello/checkout/post-purchase/{invoiceId}/add` | **30 / 10** | `{ productId, quantity, upsellRuleId, savedPaymentMethodId, idempotencyKey, addons, shownTotal }`. Never charges more than `shownTotal` when you send it. Enforces `StorefrontCsrfValidator`, `Merchello.ConfirmationToken`, and authenticated invoice owner. Charges vaulted method, records `Payment`, edits invoice (`IInvoiceEditService`), releases hold, logs `Conversion`. Charges nothing while the tax provider doesn't answer. If the edit fails after the charge, or would give another total than was charged, the item isn't added and the order stays `OnHold` with a staff note. Returns `409` while the payment is [still processing](#payments-that-are-still-processing). |
| `POST` | `/api/merchello/checkout/post-purchase/{invoiceId}/skip` | **30 / 10** | Releases the post-purchase hold and clears post-purchase window metadata (window expiry also releases hold). Returns `400` while a payment is still processing; enforces `StorefrontCsrfValidator` |

### Payments that are still processing

Some charges are not final straight away: the gateway accepts the payment but settles it later, or never answers. `/add` then returns `409 Conflict` with `success: false`, `isPending: true`, and an `errorMessage` to show the shopper. The built-in page shows a "Payment Processing" message, removes the offers, and emits `checkout:post_purchase_pending`. This is not a decline. Don't offer the item again or retry; calling `/add` again returns the same `409` and never charges twice.

The order stays `OnHold` with a staff note until the gateway reports the outcome:

- **Payment settles:** the item is added and the order is released. If the item no longer costs exactly what was paid, the order total was changed in the meantime, or the order can't be edited any more, the order stays as it is and a staff note asks you to check it, then add the item or refund the payment.
- **Payment fails:** the order is released without the item.
- **A failure is reported that may be about another payment:** nothing changes, because clearing the wrong payment could charge the shopper twice. A staff note asks you to check the payment in the gateway. If it failed, use [**Release hold**](../orders/order-holds.md) on the order.
- **No outcome arrives:** check the payment in the gateway, then use **Release hold** on the order. If the payment settles later, the item is still added when the order allows it, or a staff note asks you to check the order. If you sell the item by hand instead, by adding it to the order and taking a new payment, that payment is not mistaken for the first one.

## Analytics Event Tracking

Send `Impression` and `Click` batches to `POST /api/merchello/storefront/upsells/events` ([`UpsellEventType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/UpsellEventType.cs); client-submitted `Conversion` events are ignored):

```javascript
await fetch('/api/merchello/storefront/upsells/events', {
    method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ events: [{ upsellRuleId, eventType: "Click", productId, displayLocation: 4 }] })
});
```

- **Limits:** max **50 events/request** (`400 Bad Request` above 50) and **60 requests/min per IP** (`upsell-events:{ip}`, `429 Too Many Requests`).
- **Attribution vs analytics:** `GET /api/merchello/storefront/upsells` records session impressions (`ICheckoutSessionService.AddUpsellImpressionsAsync`) so `UpsellConversionHandler` (priority `2200`) attributes order conversions. Still post `Impression`/`Click` events to `/events` to track analytics impressions (including `ProductPage`).

## Configuration (`Merchello:Upsells` → `UpsellSettings`)

Source: [`UpsellSettings.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/UpsellSettings.cs) (see [Configuration Reference](../getting-started/configuration-reference.md)): `MaxSuggestionsPerLocation` (`3`), `CacheDurationSeconds` (`300`, key `merchello:upsells:active`), `EventRetentionDays` (`90`, purged by `UpsellStatusJob`), `EnablePostPurchase` (`true`), `PostPurchaseFulfillmentHoldMinutes` (`5`).

## Related Topics

- [Checkout Flow](../checkout/checkout-flow.md)
- [Saved Payment Methods](../payments/saved-payment-methods.md): required for post-purchase upsells
- [Email System](../email/email-overview.md): upsells in transactional emails
- [Rate Limiting](../advanced/rate-limiting.md): built-in endpoint rate limits
- [Services & APIs Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md): internal upsell service catalog
