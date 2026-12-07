---
description: Choose between Merchello's built-in /checkout flow and headless Checkout API, understand when inventory is reserved and invoices are created, and review payment integration types.
---

# Checkout Flow Overview

Merchello gives you two ways to run checkout, both powered by the exact same server-side pricing, tax, shipping, discount, and payment engine:

=== "Path 1: Built-In Checkout (Recommended)"

    **Just link your cart button to `/checkout`.**

    Merchello ships a complete, Shopify-style single-page checkout inside its Razor Class Library, powered by a self-hosted Light-DOM Lit + TypeScript app with **zero external CDN dependencies**.

    - Works automatically with every enabled payment, shipping, tax, and address-lookup provider.
    - Supports multi-currency, tax-inclusive display, express wallets (Apple Pay, Google Pay, PayPal), saved payment methods, discounts, upsells, and abandoned-cart recovery.
    - Customize branding, colors, fonts, and policies in **Merchello → Settings**, or inject custom Razor markup using named slots without forking the checkout app. See [Customizing Views](./checkout-razor.md).

=== "Path 2: Headless / Custom Checkout API"

    **Disable built-in routes and drive `/api/merchello/checkout/*` directly.**

    If you are building a separate Next.js, Nuxt, React, or mobile checkout:

    1. Set `"Merchello:EnableCheckout": false` in `appsettings.json` so `/checkout/*` and `/checkout/reset-password` are not intercepted (and configure `"Merchello:Cookies": { "SameSite": "None" }` if running split-origin).
    2. Follow the complete [Headless & SPA Guide](../getting-started/headless-spa-guide.md), step-by-step [Checkout API Walkthrough](./checkout-api.md), and full DTO schemas in [Checkout API Reference](../api/checkout-api.md).
    3. Use `GET /api/merchello/checkout/state` or `POST /api/merchello/checkout/initialize` to hydrate your UI, save addresses and shipping selections, complete payments (branching on `hasPostPurchaseOffers`), and render receipts from `GET /api/merchello/checkout/confirmation/{invoiceId}`.

## The Shopper Lifecycle

Understanding **when** Merchello checks stock, reserves inventory, creates the invoice, and clears the basket saves hours of debugging:

```mermaid
flowchart TB
    S1["1. Shopping & Basket<br/>Stored in store currency; stock checked, NOT reserved yet"]
    S2["2. Checkout Page (/checkout or POST /initialize)<br/>Addresses saved → items grouped by warehouse → live/flat rates quoted"]
    S3["3. Payment Initiated (POST /pay, /express, or /process-direct-payment)<br/>Stock re-validated → Invoice & Orders created → Exchange rate locked<br/>Inventory RESERVED (ReservedStock += qty) · Notifications DEFERRED"]
    S4["4. Payment Confirmed (Card / Wallet / Webhook / DirectForm)<br/>Payment recorded → Deferred emails, webhooks & downloads fire<br/>Signed ConfirmationToken set → Basket & Session CLEARED"]
    S5["5. Post-Purchase Offer (Optional) → Confirmation (/checkout/confirmation/{id})<br/>ConfirmationToken verified → Receipt & instant digital downloads shown"]

    S1 --> S2 --> S3 --> S4 --> S5
```

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Built-In Single-Page Checkout](../assets/screenshots/checkout-single-page.png){ loading=lazy }

<figcaption><strong>Built-In Single-Page Checkout:</strong> Self-hosted Light-DOM Lit app with live shipping methods, automatic discounts, inline order bumps, and all payment integration modes.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout/confirmation/inv-0113</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Order Confirmation Receipt](../assets/screenshots/checkout-confirmation.png){ loading=lazy }

<figcaption><strong>Signed Order Confirmation:</strong> Time-bound Data Protection confirmation cookie with order details, shipping method, and savings summary.</figcaption>
</figure>
</div>

### What Happens Behind the Scenes

- **When inventory is reserved:** Adding an item to the basket or opening `/checkout` does **not** lock stock. Tracked inventory is validated and reserved (`ReservedStock += qty`) when payment starts and the unpaid `Invoice` is created. If a shopper abandons payment, `UnpaidInvoiceExpirationJob` automatically cancels the unpaid invoice after `UnpaidInvoiceExpirationHours` (default **24 hours**) and releases the reservation.
- **When the invoice is created:** `POST /pay` (or `POST /express`) creates the `Invoice` and one `Order` per shipping group, locking the presentment-to-store exchange rate. Retrying payment on the same basket reuses the matching unpaid invoice instead of creating duplicate orders. `DirectForm` methods (such as Purchase Order) defer invoice creation until form validation passes in `POST /process-direct-payment`.
- **When the basket clears:** As soon as payment succeeds, Merchello deletes the `MerchBasketId` cookie and clears the checkout session. Rendering `/checkout/confirmation/{invoiceId}` also clears the cookie and per-request cache defensively before displaying the receipt or redirecting to `ConfirmationRedirectUrl`.

!!! warning "Single source of truth invariant"
    Controllers never access `DbContext` or calculate money. All basket subtotals, discounts, tax, and shipping totals come from `ICheckoutService.CalculateBasketAsync()`. Never charge a payment gateway from display-currency estimates; invoicing always uses the locked rate conversion path.

## Virtual Routes (Built-In Checkout)

When `EnableCheckout` is `true` (default), `CheckoutContentFinder` runs after Umbraco's URL content finder, so real Umbraco content nodes always take priority if you create one. Unmatched `/checkout/*` routes resolve automatically:

| URL | Step | View |
|-----|------|------|
| `/checkout`, `/checkout/information`, `/checkout/shipping`, `/checkout/payment` | `Information`, `Shipping`, `Payment` | `SinglePage.cshtml` |
| `/checkout/post-purchase/{invoiceId}` *(or `/checkout/postpurchase/{invoiceId}`)* | `PostPurchase` | `PostPurchase.cshtml` |
| `/checkout/confirmation/{invoiceId}` | `Confirmation` | `Confirmation.cshtml` |
| `/checkout/return` | `PaymentReturn` | `Return.cshtml` |
| `/checkout/cancel` | `PaymentCancelled` | `Cancel.cshtml` |
| `/checkout/recover/{token}` | Abandoned-cart restore | Redirects to `/checkout/information` |
| `/checkout/reset-password` | Password reset (`CheckoutPasswordResetController`, disabled when `EnableCheckout: false`) | `ResetPassword.cshtml` |

## Payment Provider Integration Types

Checkout is completely provider-agnostic via `IPaymentProvider`. Each enabled payment method declares a `PaymentIntegrationType` that tells checkout how to collect payment:

| `PaymentIntegrationType` | How It Works | Built-In Examples |
|--------------------------|--------------|-------------------|
| `Redirect` (`0`) | Redirects shopper to an external hosted payment page, then returns to `/checkout/return` | Stripe Checkout, Amazon Pay, **Mollie**, **Quickpay**, **Revolut** |
| `HostedFields` (`10`) | Embeds PCI-compliant card iframes inline via provider SDK | Stripe Elements, Stripe Card Elements, Braintree Hosted Fields, WorldPay Access Checkout |
| `Widget` (`20`) | Renders an embedded wallet button or local payment widget | Apple Pay, Google Pay, PayPal Buttons, Klarna, **Shop Pay**, Braintree EU local methods |
| `DirectForm` (`30`) | Renders server-defined form fields (invoice deferred until validation passes) | Purchase Order (checkout), Manual Payment (backoffice only) |

Methods with `IsExpressCheckout = true` appear at the top of checkout, skip address/shipping forms, and create + capture the order in one call. See [Express Checkout](./express-checkout.md).

## Guest Checkout, Digital Products & Security

- **Guest vs. member accounts:** Physical orders only require an email address (a `Customer` record is auto-created at invoice creation). Digital products require an Umbraco member account; enforced server-side via `BasketHasDigitalProductsAsync` ([Checkout Authentication](./checkout-authentication.md)).
- **Confirmation security:** `/checkout/confirmation/{invoiceId}` and `/checkout/post-purchase/{invoiceId}` require a Data Protection-signed, time-bound `Merchello.ConfirmationToken` cookie bound to `invoiceId` and send `Cache-Control: no-store` headers so shared browsers cannot inspect past orders.
- **Custom redirect & downloads:** Set **Confirmation Redirect URL** in **Merchello > Settings > Checkout** to send completed shoppers to your own thank-you page (`{url}?invoiceId={id}&invoiceNumber={number}`). Products using `DigitalDeliveryMethod.InstantDownload` show download links directly on confirmation ([Digital Products](../products/digital-products.md)).
- **Post-purchase & recovery:** Eligible logged-in shoppers with a vaulted payment method can see one-click post-purchase offers at `/checkout/post-purchase/{invoiceId}` before confirmation. Abandoned carts restore via `/checkout/recover/{token}` ([Abandoned Cart Recovery](./abandoned-cart.md)).

??? info "Reference: Internal Controllers & Services"
    | Layer | Role | Source |
    |-------|------|--------|
    | `CheckoutContentFinder` | Maps `/checkout/*` to virtual `MerchelloCheckoutPage` | [CheckoutContentFinder.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/CheckoutContentFinder.cs) |
    | `MerchelloCheckoutController` | Umbraco `RenderController` building `CheckoutViewModel` and rendering RCL views | [MerchelloCheckoutController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/MerchelloCheckoutController.cs) |
    | `CheckoutApiController` | Public JSON API at `/api/merchello/checkout` | [CheckoutApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs) |
    | `CheckoutPaymentsApiController` | Payment, express checkout, and widget routes on `/api/merchello/checkout` | [CheckoutPaymentsApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPaymentsApiController.cs) |
    | `CheckoutLogApiController` | Client-side checkout log ingestion (`POST /api/merchello/checkout/log`) | [CheckoutLogApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutLogApiController.cs) |
    | `ICheckoutService` | Basket math, order grouping, addresses, shipping, initialization, confirmation | [ICheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) |
    | `ICheckoutSessionService` | Per-basket `HttpContext.Session` state | [ICheckoutSessionService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutSessionService.cs) |

## Next Steps

- [Customizing Views](./checkout-razor.md): branding, analytics hooks, named Razor slots, and view overrides
- [Express Checkout](./express-checkout.md): enable Apple Pay, Google Pay, and PayPal in 3 steps
- [Payment Providers](../payments/payment-providers.md): configure Stripe, PayPal, Braintree, WorldPay, Mollie, Quickpay, Revolut, Shop Pay, or Amazon Pay
- [Shipping Overview](../shipping/shipping-overview.md): set up flat-rate rules and live carrier rates
