# Checkout Flow Overview

Merchello provides a built-in, Shopify-style checkout rendered from Razor Class Library (RCL) views powered by a self-hosted Light-DOM Lit + TypeScript application (zero CDN dependencies). It works with any enabled payment and shipping provider, supporting multi-currency, tax-inclusive display, express checkout, and abandoned-cart recovery. Override views only for custom layouts ([Customizing Checkout Views](checkout-razor.md)).

## Architecture

| Layer | Role | Source |
|-------|------|--------|
| `CheckoutContentFinder` | Maps `/checkout/*` to virtual `MerchelloCheckoutPage` | [CheckoutContentFinder.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/CheckoutContentFinder.cs) |
| `MerchelloCheckoutController` | Umbraco `RenderController` building `CheckoutViewModel` and rendering RCL views | [MerchelloCheckoutController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/MerchelloCheckoutController.cs) |
| `CheckoutApiController` | Public AJAX API at `/api/merchello/checkout` | [CheckoutApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs) |
| `CheckoutPaymentsApiController` | Payment, express checkout, and widget routes on `/api/merchello/checkout` | [CheckoutPaymentsApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPaymentsApiController.cs) |
| `CheckoutLogApiController` | Client-side checkout log ingestion (`POST /api/merchello/checkout/log`) | [CheckoutLogApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutLogApiController.cs) |
| `ICheckoutService` | Basket math, order grouping, addresses, shipping, init, confirmation | [ICheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) |
| `ICheckoutSessionService` | Per-basket `HttpContext.Session` state | [ICheckoutSessionService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutSessionService.cs) |

!!! warning "Invariant"
    Controllers never access `DbContext` or calculate money. All basket math flows through `ICheckoutService.CalculateBasketAsync()`.

## Virtual Routing & Steps

`CheckoutContentFinder` runs after Umbraco's `ContentFinderByUrl` (so Umbraco content nodes take priority if created). Unmatched `/checkout/*` paths resolve to a `CheckoutStep` and render RCL views under `~/App_Plugins/Merchello/Views/Checkout/`:

| `CheckoutStep` | URL | View |
|----------------|-----|------|
| `Information` (`0`), `Shipping` (`1`), `Payment` (`2`) | `/checkout`, `/checkout/information`, `/checkout/shipping`, `/checkout/payment` | `SinglePage.cshtml` |
| `Confirmation` (`3`) | `/checkout/confirmation/{invoiceId}` | `Confirmation.cshtml` |
| `PaymentReturn` (`4`) | `/checkout/return` | `Return.cshtml` |
| `PaymentCancelled` (`5`) | `/checkout/cancel` | `Cancel.cshtml` |
| `PostPurchase` (`6`) | `/checkout/post-purchase/{invoiceId}` (or `/checkout/postpurchase/{invoiceId}`) | `PostPurchase.cshtml` |

Additional routes: `/checkout/recover/{token}` (abandoned-cart restore in `MerchelloCheckoutController`) and `/checkout/reset-password` (`CheckoutPasswordResetController`).

## Single-Page Initialization

`POST /api/merchello/checkout/initialize` ([Checkout API Reference](checkout-api.md)) initializes and updates checkout state:

```javascript
await fetch('/api/merchello/checkout/initialize', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ countryCode: 'GB', stateCode: null, autoSelectShipping: true, email: null })
});
```

1. Sets the storefront shipping country cookie and syncs basket currency to the storefront context.
2. Rejects early if the basket has digital products without a customer account.
3. Recalculates basket totals and runs `IOrderGroupingStrategy`.
4. Restores valid `previousShippingSelections` if provided, or auto-selects shipping per store settings (cheapest by default).
5. Returns basket, shipping groups, and display-currency combined shipping total.

## Payment Provider Integration Types

Checkout is provider-agnostic via `IPaymentProvider`. Each method declares a `PaymentIntegrationType`:

| `PaymentIntegrationType` | Behaviour | Examples |
|--------------------------|-----------|----------|
| `Redirect` (`0`) | External hosted payment page | Stripe Checkout (redirect), Amazon Pay |
| `HostedFields` (`10`) | Inline card iframes via provider SDK | Stripe Elements, Braintree Hosted Fields |
| `Widget` (`20`) | Embedded widget or express wallet | Apple Pay, Google Pay, PayPal Buttons, Klarna |
| `DirectForm` (`30`) | Direct form fields (invoice deferred until validation passes) | Purchase Order (checkout), Manual Payment (backoffice only) |

Methods with `IsExpressCheckout = true` skip address/shipping forms and create + capture the order in one call ([Express Checkout](express-checkout.md)).

## Guest Checkout, Post-Payment & Recovery

- **Guest vs account:** Physical orders need only an email (auto-creates a `Customer`). Digital products require an Umbraco member account, enforced server-side via `BasketHasDigitalProductsAsync` ([Checkout Authentication](checkout-authentication.md)).
- **Confirmation security:** Validates the `ConfirmationToken` cookie against `invoiceId`, sends `no-store` cache headers, and clears the `BasketId` cookie + `merchello:Basket` per-request cache before rendering or redirecting.
- **Custom redirect & downloads:** `CheckoutSettings.ConfirmationRedirectUrl` redirects to `{url}?invoiceId={id}&invoiceNumber={number}`. `DigitalDeliveryMethod.InstantDownload` displays download links immediately ([Digital Products](../products/digital-products.md)).
- **Post-purchase & recovery:** Optionally routes through `/checkout/post-purchase/{invoiceId}` before confirmation. `IAbandonedCheckoutService` is registered by default; `/checkout/recover/{token}` restores abandoned baskets ([Abandoned Cart Recovery](abandoned-cart.md)).
