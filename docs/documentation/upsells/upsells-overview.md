---
description: Configure and render product recommendations, checkout order bumps, auto-add upsells, one-click post-purchase offers, and rate-limited upsell analytics events in Merchello.
---

# Upsells and Post-Purchase Offers

Merchello recommends additional products across the shopping journey using backoffice-configured rules (`UpsellRule`). [`IUpsellEngine`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/Interfaces/IUpsellEngine.cs) evaluates triggers, eligibility, scheduling, and regional availability to return suggestions without mutating the basket.

Two opt-in mechanisms extend beyond read-only suggestions:

- **Auto-add upsells** — rules with `AutoAddToBasket = true` are added on `BasketItemAddedNotification` by `AutoAddUpsellHandler` (priority `2300`); if a shopper removes an auto-added item, `AutoAddRemovalTracker` (priority `2300`) suppresses re-adding it for that checkout session.
- **Post-purchase upsells** — run **after** successful payment via [`IPostPurchaseUpsellService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/Interfaces/IPostPurchaseUpsellService.cs) (`PaymentPostPurchaseHandler`, priority `1900`), charging a vaulted payment method and applying an invoice edit to the paid invoice.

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

[`UpsellDisplayLocation`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/UpsellDisplayLocation.cs) is a `[Flags]` enum (serialized as an integer) so one rule can target multiple placements:

| Flag | Value | Placement |
| --- | ---: | --- |
| `Checkout` | `1` | Checkout flow (`Inline`, `Interstitial`, or `OrderBump`) |
| `Basket` | `2` | Basket / cart page |
| `ProductPage` | `4` | Product detail page |
| `Email` | `8` | Transactional emails (enriched via `UpsellEmailEnrichmentHandler`, priority `2050`) |
| `Confirmation` | `16` | Post-purchase / confirmation screen (`CheckoutUpsellMode.PostPurchase` rules run here) |

When targeting checkout or post-purchase, `checkoutMode` ([`CheckoutUpsellMode.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/CheckoutUpsellMode.cs)) controls rendering:

| Mode | Behavior |
| --- | --- |
| `Inline` | Collapsible section in checkout |
| `Interstitial` | Full-panel offer before the checkout form until dismissed |
| `OrderBump` | Checkout form checkbox; `defaultChecked: true` pre-selects (opt-out) |
| `PostPurchase` | One-click offer after payment, before confirmation (requires a vaulted payment method) |

## Fetching Storefront Suggestions

Endpoints live on [`StorefrontUpsellController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontUpsellController.cs) (included in the `merchello-storefront` OpenAPI document):

| Method | Route | Notes |
| --- | --- | --- |
| `GET` | `/api/merchello/storefront/upsells?location=Basket&countryCode=GB&regionCode=ENG` | Evaluates the current basket at `location` (`UpsellDisplayLocation`). `countryCode`/`regionCode` are optional (falls back to basket shipping address, then `IStorefrontContextService.GetDisplayContextAsync()`). |
| `GET` | `/api/merchello/storefront/upsells/product/{productId}?countryCode=GB&regionCode=ENG` | Evaluates rules for a specific product at `ProductPage` (`4`). Falls back to storefront shipping location, then display context. |

Both return `UpsellSuggestionDto[]` with prices already resolved in display currency:

```json
[
    {
        "upsellRuleId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
        "heading": "Complete the look",
        "message": "Customers who bought this also loved these items",
        "checkoutMode": "Inline",
        "defaultChecked": false,
        "displayStyles": null,
        "products": [
            {
                "productId": "...",
                "productRootId": "...",
                "name": "Leather Belt",
                "description": "<p>Full-grain leather belt</p>",
                "sku": "BELT-BRN-M",
                "price": 36.00,
                "formattedPrice": "£36.00",
                "priceIncludesTax": true,
                "taxRate": 20,
                "taxAmount": 6.00,
                "formattedTaxAmount": "£6.00",
                "onSale": false,
                "previousPrice": null,
                "formattedPreviousPrice": null,
                "url": "/leather-belt/belt-brn-m",
                "imageUrl": "/media/products/belt.jpg",
                "productTypeName": "Accessories",
                "availableForPurchase": true,
                "hasVariants": true,
                "variants": [
                    {
                        "productId": "...",
                        "name": "Medium",
                        "sku": "BELT-BRN-M",
                        "price": 36.00,
                        "formattedPrice": "£36.00",
                        "availableForPurchase": true
                    }
                ]
            }
        ]
    }
]
```

`taxRate` is a percentage (`20` = 20%). When `DisplayPricesIncTax` is `false`, `priceIncludesTax` is `false`, `taxRate` is `0`, and `taxAmount`/`formattedTaxAmount` are `null`.

### Storefront View & JavaScript Integration

The starter site renders product upsells in [`_ProductUpsells.cshtml`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductUpsells.cshtml) and calls [`merchello-api.js`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/wwwroot/scripts/merchello-api.js):

```javascript
// Product page
const productRes = await MerchelloApi.upsells.getProductSuggestions(productId);
if (productRes.success) this.upsellSuggestions = productRes.data || [];

// Basket page (re-fetch when country/region changes)
const basketRes = await MerchelloApi.upsells.getSuggestions("Basket", { countryCode, regionCode });
if (basketRes.success) this.upsellSuggestions = basketRes.data || [];
```

```html
<template x-for="suggestion in upsellSuggestions" :key="suggestion.upsellRuleId">
    <section class="product-upsells">
        <h2 x-text="suggestion.heading"></h2>
        <div class="row g-3">
            <template x-for="product in suggestion.products" :key="product.productId">
                <a :href="product.url || '#'"
                   @click="trackProductUpsellClick(suggestion.upsellRuleId, product.productId)">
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

Post-purchase offers appear after payment succeeds and before order confirmation. They require:

- `Merchello:Upsells:EnablePostPurchase` enabled (default `true`)
- An **authenticated customer** (guest checkouts are excluded)
- A payment provider with `SupportsVaultedPayments = true` and `IsVaultingEnabled = true`, plus a saved payment method belonging to that customer
- Active upsell rules targeting `UpsellDisplayLocation.Confirmation` (`16`) with `CheckoutMode = CheckoutUpsellMode.PostPurchase`
- A valid confirmation-token cookie (`Constants.Cookies.ConfirmationToken`, verified against `invoiceId`)

When eligible, `PaymentPostPurchaseHandler` places the invoice's orders `OnHold` for `PostPurchaseFulfillmentHoldMinutes` (default `5` minutes). All payment completion responses (`ProcessPaymentResultDto`, `PaymentReturnResultDto`, `ExpressCheckoutResponseDto`, and `CaptureWidgetOrderResultDto`) include `hasPostPurchaseOffers` so headless SPAs can route shoppers to a post-purchase step before confirmation. Non-post-purchase `Confirmation` upsells are returned in `OrderConfirmationDto.confirmationUpsells` via `GET /api/merchello/checkout/confirmation/{invoiceId}`.

### Post-Purchase API

Routed under `/api/merchello/checkout/post-purchase` ([`PostPurchaseUpsellController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PostPurchaseUpsellController.cs), included in the `merchello-storefront` OpenAPI document):

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/api/merchello/checkout/post-purchase/{invoiceId}` | Available suggestions, saved method summary, and remaining window seconds |
| `POST` | `/api/merchello/checkout/post-purchase/{invoiceId}/preview` | Preview delta price, tax, and shipping (`{ productId, quantity, addons }`) |
| `POST` | `/api/merchello/checkout/post-purchase/{invoiceId}/add` | Charge saved payment method, record payment, edit invoice, release hold (requires both `Merchello.ConfirmationToken` and an authenticated member owning the invoice) |
| `POST` | `/api/merchello/checkout/post-purchase/{invoiceId}/skip` | Release fulfilment hold and clear post-purchase window metadata |

**Add request (`POST .../add`):**

```json
{
    "productId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
    "quantity": 1,
    "upsellRuleId": "...",
    "savedPaymentMethodId": "...",
    "idempotencyKey": "unique-key-per-attempt",
    "addons": []
}
```

`idempotencyKey` prevents duplicate charges on retries. Adding an item charges the vaulted method, records a new `Payment` on the same `Invoice`, applies the invoice edit (`IInvoiceEditService`), releases the fulfilment hold, and records a `Conversion` analytics event. If recording the payment or applying the invoice edit fails after capture, a critical log entry is written for manual review and the hold is released. Skipping or letting the window expire also releases the hold.

## Analytics Event Tracking

Record `Impression` and `Click` analytics events in batches via `POST /api/merchello/storefront/upsells/events` ([`UpsellEventType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/UpsellEventType.cs)):

```javascript
await fetch('/api/merchello/storefront/upsells/events', {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
        events: [{
            upsellRuleId,
            eventType: "Click", // "Impression" or "Click" (Conversion is recorded server-side)
            productId,
            displayLocation: 4  // UpsellDisplayLocation integer flag
        }]
    })
});
```

### Batch & Rate Limits

`POST /api/merchello/storefront/upsells/events` enforces two protections:

- **Maximum batch size:** Up to **50 events per request** — larger batches return **`400 Bad Request`**.
- **Rate limit:** Up to **60 requests/minute per IP** (`upsell-events:{ip}`) — excess requests return **`429 Too Many Requests`**.

!!! note "Session impressions vs. analytics events"
    `GET /api/merchello/storefront/upsells` stores session-level impression records on the checkout session (`ICheckoutSessionService.AddUpsellImpressionsAsync`) so `UpsellConversionHandler` (priority `2200`) can attribute conversions when an order is created. To count **analytics impressions** (and for `ProductPage` suggestions), still send `Impression` and `Click` events to `POST /api/merchello/storefront/upsells/events`. Any `Conversion` event posted to this endpoint is ignored.

## Configuration

Binds to [`UpsellSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/UpsellSettings.cs) under `Merchello:Upsells`:

| Key | Default | Purpose |
| --- | --- | --- |
| `MaxSuggestionsPerLocation` | `3` | Maximum suggestion groups returned per location |
| `CacheDurationSeconds` | `300` | Active-rule cache TTL (`merchello:upsells:active`) |
| `EventRetentionDays` | `90` | Analytics event retention (purged by `UpsellStatusJob`) |
| `EnablePostPurchase` | `true` | Global toggle for post-purchase offers |
| `PostPurchaseFulfillmentHoldMinutes` | `5` | Post-purchase window and order hold duration |

## Related Topics

- [Checkout Flow](../checkout/checkout-flow.md)
- [Saved Payment Methods](../payments/saved-payment-methods.md) — required for post-purchase upsells
- [Email System](../email/email-overview.md) — upsells in transactional emails
- [Rate Limiting](../advanced/rate-limiting.md) — built-in endpoint rate limits
- [Services & APIs Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md) — internal upsell service catalog
