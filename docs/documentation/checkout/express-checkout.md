---
description: Enable Apple Pay, Google Pay, PayPal, Link, Amazon Pay, Klarna, and Venmo express checkout in Merchello in 3 steps with zero frontend code, or integrate express endpoints into a headless storefront.
---

# Express Checkout

Express checkout lets shoppers complete an order in one tap via Apple Pay, Google Pay, PayPal, Link, Amazon Pay, Klarna, or Venmo, skipping address and shipping forms. The wallet supplies contact details, shipping address, and an authorized payment token while Merchello quotes live shipping and tax inside the wallet sheet and creates + captures the order in one call.

## Enabling Express Checkout (Built-In `/checkout`)

Zero JavaScript or Razor changes are required:

1. **Configure a provider:** In **Merchello → Providers → Payments**, configure **Stripe**, **PayPal**, **Braintree**, or **WorldPay**.
2. **Enable wallet methods & verify domain:** Toggle express methods on the provider's methods tab. For **Apple Pay**, complete domain verification in your provider's dashboard and serve over HTTPS.
3. **Visit `/checkout`:** Merchello embeds `ExpressCheckoutConfig`, loads the matching adapter, detects device/browser support (Apple Pay on Safari, Google Pay on Chrome, Venmo on US mobile, PayPal everywhere), and renders the wallet bar above Contact.

!!! note "Single-provider winner rule"
    When multiple enabled providers offer express methods, **only the provider with the lowest `SortOrder`** renders express wallet buttons so duplicate buttons never collide. Drag providers in **Merchello → Providers → Payments** to control priority.

!!! info "Eligibility & Order Terms gating"
    Express checkout is automatically hidden and rejected server-side for:
    - **Subscription carts** (`SUBSCRIPTION_NOT_SUPPORTED` — recurring billing requires member authentication and a subscription payment provider),
    - **Click & Collect / Local Pickup sessions** (`FulfillmentMode == "pickup"`, rejected with `LOCAL_PICKUP_NOT_SUPPORTED`),
    - **Zero-balance / gift-card-covered orders**, and
    - **Unauthenticated shoppers when an account is required** (baskets containing **digital products**, or stores with `GuestCheckoutPolicy.RequireAccount` — shoppers must sign in before completing express payment).

    When **Order Terms** (`CheckboxRequired`) is enabled in **Store Settings → Checkout → Flow & Recovery**, shoppers must accept terms inline before express wallet buttons unlock (`acceptedTerms: true` is enforced server-side).

### Supported Built-In Providers (`IsExpressCheckout = true`)

| Provider | Express Methods | Integration & Setup |
|----------|-----------------|---------------------|
| **Stripe** | `applepay`, `googlepay`, `link`, `amazonpay`, `paypal`, `klarna` | Stripe Express Checkout Element (`stripe-express-adapter.js`, `js.stripe.com/endive/stripe.js`). Configure API keys; verify Apple Pay domain in Stripe Dashboard and enable the desired wallet/BNPL methods in Stripe + Merchello. |
| **PayPal** | `paypal` | PayPal Buttons SDK (`paypal-unified-adapter.js`). Configure Client ID & Secret (`paylater` is non-express; shipping/tax updates patch PayPal orders via `POST /paypal/patch-order`). |
| **Braintree** | `paypal`, `applepay`, `googlepay`, `venmo` | Braintree Web SDK `3.148.0` (`braintree-express-adapter.js`). Enable wallets in Braintree Control Panel (Apple Pay needs Apple developer setup; production Google Pay needs `googleMerchantId`; Venmo is US mobile). |
| **WorldPay** | `applepay`, `googlepay` | WorldPay express adapter (`worldpay-express-adapter.js`). Configure credentials + `appleMerchantId` + Apple Pay mTLS PEM cert/key / `googleMerchantId` + `googlePayBusinessMerchantId`. |

*Note: Standalone `amazonpay` and `klarna` providers use `PaymentIntegrationType.Redirect` (`IsExpressCheckout = false`); Stripe's Express Checkout Element exposes `amazonpay`, `paypal`, and `klarna` as express methods alongside `applepay`, `googlepay`, and `link`.*

## Headless & Custom Storefront Integration

Drive express endpoints on `CheckoutPaymentsApiController` under `/api/merchello/checkout`:

### 1. Discover Methods & SDK Config

- **`GET /express-methods`** → `ExpressCheckoutMethodDto[]` (enabled express methods for the winning provider).
- **`GET /express-config`** → `ExpressCheckoutConfigDto` (presentment totals, currency, country code, `isDigitalOnly`, `requiresShipping`, and per-method `sdkUrl`, `adapterUrl`, `sdkConfig`; pre-embedded in `CheckoutViewModel.ExpressCheckoutConfig` on `/checkout`):

```json
{
  "currency": "GBP", "amount": 99.99, "subTotal": 94.99, "shipping": 5.00, "tax": 0.00,
  "decimalPlaces": 2, "countryCode": "GB",
  "methods": [{
    "providerAlias": "stripe", "methodAlias": "applepay", "displayName": "Apple Pay", "methodType": "apple-pay",
    "sdkUrl": "https://js.stripe.com/endive/stripe.js",
    "adapterUrl": "/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js",
    "sdkConfig": { "publishableKey": "pk_...", "mode": "payment", "amount": 9999, "currency": "gbp", "walletType": "applePay" }
  }]
}
```

### 2. Quote, Create Intent / Widget Order & Validate

- **`POST /express/quote`:** Non-mutating multi-warehouse shipping and tax quote when the shopper changes shipping address inside the wallet sheet.
- **`POST /express-payment-intent`:** Creates a Stripe or PayPal express intent (`{ "providerAlias", "methodAlias", "amount": null, "currency": null, "returnUrl": null, "cancelUrl": null }`; optional `amount`/`currency` default to basket, optional absolute `returnUrl`/`cancelUrl` override defaults for SPAs).
- **`POST /{providerAlias}/create-order`:** Creates an external widget order (e.g. PayPal Buttons, Shop Pay), honours optional SPA `returnUrl`/`cancelUrl`, returns `orderId` and `invoiceId`.
- **`POST /{providerAlias}/capture-order`:** Captures an approved widget order (`invoiceId` optional—resolves from active checkout session; supports `idempotencyKey`), returns `CaptureWidgetOrderResultDto` including `hasPostPurchaseOffers`, `isPending`, `requiresAction`, and `status` (`unconfirmed` when the outcome is unknown and the customer may have been charged).
- **`POST /paypal/patch-order`:** Re-quotes shipping and tax server-side and patches the session-bound active PayPal Express v2 order during `onShippingAddressChange` / `onShippingOptionsChange` (rejects cross-session `orderId` tampering with `403`).
- **`POST /worldpay/apple-pay-validate`:** Direct Apple Pay mTLS `onvalidatemerchant` validation (`{ "validationUrl", "displayName"? }`, strictly requires HTTPS and Apple's official Apple Pay gateway host allowlist).

### 3. Complete Order & Capture (`POST /express`)

```json
// Request (ExpressCheckoutRequestDto)
{
  "providerAlias": "stripe", "methodAlias": "applepay", "paymentToken": "pi_...",
  "customerData": {
    "email": "customer@example.com", "phone": "+447700900000", "fullName": "Jane Smith",
    "shippingAddress": {
      "line1": "123 High Street", "line2": "", "city": "London",
      "region": "", "postalCode": "SW1A 1AA", "countryCode": "GB"
    },
    "billingAddress": null
  },
  "providerData": null,
  "acceptedTerms": true,
  "acceptedRecurringBilling": null,
  "acceptsMarketing": null
}

// 200 OK (ExpressCheckoutResponseDto)
{
  "success": true, "invoiceId": "...", "paymentId": "...", "transactionId": "...",
  "redirectUrl": "/checkout/confirmation/...", "hasPostPurchaseOffers": false,
  "status": "completed", "errorMessage": null, "errorCode": null, "correlationId": null
}
```

`ExpressCheckoutAddressDto` maps JSON `line1` / `line2` / `city` / `region` to C# `AddressOne` / `AddressTwo` / `TownCity` / `CountyState` for wallet SDK compatibility. When `billingAddress` is `null`, billing mirrors shipping. Pass `"acceptedTerms": true` when **Order Terms** (`CheckboxRequired`) is enabled, and `"acceptedRecurringBilling": true` when recurring billing authorization is required. Optional `acceptsMarketing` (`bool?`) preserves existing session/customer marketing consent when omitted (`null`) and applies explicit opt-in or opt-out when supplied.

### Express Adapter Scripts

Compiled from `src/Merchello/Client/src/checkout/adapters/` via `npm run build:checkout` into standalone IIFE bundles ([Checkout Asset Pipeline](../advanced/checkout-asset-pipeline.md)), registering onto `window.MerchelloExpressAdapters`:

- `/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/braintree-express-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/worldpay-express-adapter.js`

Each adapter lazily loads its provider SDK, detects wallet support, queries `POST /api/merchello/checkout/express/quote` on address changes, and submits to `/api/merchello/checkout/express` (or `/{provider}/capture-order`). In split-origin SPAs, set `window.MerchelloPayment = { apiBaseUrl: "https://api.example.com", ... }`—all adapter `fetch()` calls send `credentials: "include"` and prefix relative `/api/merchello/*` paths with `apiBaseUrl`.

## Next Steps

- [Payment Providers](../payments/payment-providers.md) · [Checkout Flow, Session & Authentication](./checkout-flow.md) · [Checkout Addresses, Shipping & Discounts](./checkout-steps.md) · [Checkout API Reference](../api/checkout-api.md)
