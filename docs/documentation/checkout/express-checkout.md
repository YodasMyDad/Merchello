---
description: Enable Apple Pay, Google Pay, PayPal, Link, and Venmo express checkout in Merchello in 3 steps with zero frontend code, or integrate express endpoints into a headless storefront.
---

# Express Checkout

Express checkout lets shoppers complete an order in one tap using Apple Pay, Google Pay, PayPal, Link, or Venmo — skipping address and shipping forms. The wallet supplies the shopper's contact details, shipping address, and authorized payment token, while Merchello quotes live shipping and tax inside the wallet sheet and creates + captures the order in a single call.

## How to Enable Express Checkout (3 Steps — No Frontend Code Needed)

If you use Merchello's built-in `/checkout`, express buttons work out of the box with **zero JavaScript or Razor changes**:

1. **Configure a supported provider:** Open **Merchello → Settings → Payment Providers** and configure **Stripe**, **PayPal**, **Braintree**, or **WorldPay** with your API credentials.
2. **Enable wallet methods & verify your domain:** Toggle on the express methods you want (e.g., Apple Pay, Google Pay, PayPal) under the provider's methods tab. For **Apple Pay**, complete domain verification in your payment provider's dashboard (Stripe Dashboard, Braintree Control Panel, or WorldPay merchant setup) and serve your site over HTTPS.
3. **Visit `/checkout`:** Merchello automatically embeds `ExpressCheckoutConfig` on the page, loads the matching adapter script, detects device/browser support (Apple Pay on Safari, Google Pay on Chrome, Venmo on US mobile, PayPal everywhere), and renders the express wallet bar above the Contact form.

!!! note "Single-provider winner rule"
    When multiple enabled payment providers offer express methods (for example, both Stripe and PayPal), **only the provider with the lowest `SortOrder`** renders express wallet buttons in checkout so duplicate Apple Pay / PayPal buttons never collide. Drag providers in **Settings → Payment Providers** to control priority.

### Supported Built-In Providers

Methods declared with `IsExpressCheckout = true` in `GetAvailablePaymentMethods()`:

| Provider | Express Methods | Integration & Setup |
|----------|-----------------|---------------------|
| **Stripe** | `applepay`, `googlepay`, `link`, `amazonpay`, `paypal`, `klarna` | **Stripe Express Checkout Element** (`stripe-express-adapter.js`). Configure API keys; verify your Apple Pay domain in Stripe Dashboard. |
| **PayPal** | `paypal` | **PayPal Buttons SDK** (`paypal-unified-adapter.js`). Configure Client ID & Secret (`paylater` is non-express). |
| **Braintree** | `paypal`, `applepay`, `googlepay`, `venmo` | **Braintree Web SDK** (`braintree-express-adapter.js`). Enable wallets in Braintree Control Panel (Apple Pay requires Apple developer setup; Venmo is US mobile). |
| **WorldPay** | `applepay`, `googlepay` | **WorldPay express adapter** (`worldpay-express-adapter.js`). Configure credentials + `appleMerchantId` / `googleMerchantId`; Apple Pay uses WorldPay's server-side merchant validation endpoint. |

*Note: Standalone `amazonpay` uses `PaymentIntegrationType.Redirect` (`IsExpressCheckout = false`). Enable Amazon Pay via **Stripe** if you want an express wallet button.*

---

## Headless & Custom Storefront Integration

Building a custom or headless checkout? Drive the express endpoints on `CheckoutPaymentsApiController` under `/api/merchello/checkout`:

### 1. Discover Methods & SDK Config

- **`GET /express-methods`** → `ExpressCheckoutMethodDto[]` (enabled express methods for the winning provider).
- **`GET /express-config`** → `ExpressCheckoutConfigDto` (presentment totals, currency, country code, and per-method `sdkUrl`, `adapterUrl`, and `sdkConfig`). Built-in `/checkout` pre-embeds this in `CheckoutViewModel.ExpressCheckoutConfig` and uses this endpoint as a refresh fallback.

```json
{
  "currency": "GBP", "amount": 99.99, "subTotal": 94.99, "shipping": 5.00, "tax": 0.00,
  "decimalPlaces": 2, "countryCode": "GB",
  "methods": [{
    "providerAlias": "stripe", "methodAlias": "applepay", "displayName": "Apple Pay", "methodType": "apple-pay",
    "sdkUrl": "https://js.stripe.com/clover/stripe.js",
    "adapterUrl": "/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js",
    "sdkConfig": { "publishableKey": "pk_...", "mode": "payment", "amount": 9999, "currency": "gbp", "walletType": "applePay" }
  }]
}
```

### 2. Quote Live Shipping Inside the Wallet Sheet

- **`POST /express/quote`** — non-mutating multi-warehouse shipping and tax quote called when the shopper picks or changes a shipping address inside Apple Pay, Google Pay, or PayPal before authorizing payment.

### 3. Create Payment Intent (Stripe) or Widget Orders

- **`POST /express-payment-intent`** — creates a Stripe or PayPal express intent (`{ "providerAlias", "methodAlias", "amount": null, "currency": null, "returnUrl": null, "cancelUrl": null }`; optional `amount`/`currency` default to basket values, and optional absolute `returnUrl`/`cancelUrl` override the default built-in checkout return paths for headless SPAs).
- **`POST /{providerAlias}/create-order`** — creates an external widget order (e.g., PayPal Buttons or Shop Pay), honors optional SPA `returnUrl`/`cancelUrl`, and returns both `orderId` and `invoiceId`.
- **`POST /{providerAlias}/capture-order`** — captures an approved widget order (`invoiceId` is optional and resolves from the active checkout session when omitted) and returns `CaptureWidgetOrderResultDto` including `hasPostPurchaseOffers`.
- **`POST /worldpay/apple-pay-validate`** — proxies Apple Pay `onvalidatemerchant` (`{ "validationUrl", "displayName"? }`) server-side for WorldPay (rejects any URL host not ending in `.apple.com`).

### 4. Complete Order & Capture (`POST /express`)

Submit the authorized wallet token and customer/address data to create the invoice, reserve stock, and capture payment in one call:

```json
// Request (ExpressCheckoutRequestDto)
{
  "providerAlias": "stripe",
  "methodAlias": "applepay",
  "paymentToken": "pi_...",
  "customerData": {
    "email": "customer@example.com",
    "phone": "+447700900000",
    "fullName": "Jane Smith",
    "shippingAddress": {
      "line1": "123 High Street", "line2": "", "city": "London",
      "region": "", "postalCode": "SW1A 1AA", "countryCode": "GB"
    },
    "billingAddress": null
  },
  "providerData": null
}

// 200 OK (ExpressCheckoutResponseDto)
{
  "success": true, "invoiceId": "...", "paymentId": "...", "transactionId": "...",
  "redirectUrl": "/checkout/confirmation/...", "hasPostPurchaseOffers": false,
  "status": "completed", "errorMessage": null, "errorCode": null, "correlationId": null
}
```

`ExpressCheckoutAddressDto` maps JSON `line1` / `line2` / `city` / `region` to C# `AddressOne` / `AddressTwo` / `TownCity` / `CountyState` for external wallet SDK compatibility. When `billingAddress` is `null`, billing mirrors shipping.

### Express Adapter Scripts

Express adapters are written in TypeScript under **`src/Merchello/Client/src/checkout/adapters/`** and compiled via `npm run build:checkout` into standalone IIFE bundles at `wwwroot/App_Plugins/Merchello/js/checkout/adapters/` (see [Checkout Asset Pipeline](../advanced/checkout-asset-pipeline.md)). They register onto `window.MerchelloExpressAdapters` from stable, unhashed runtime URLs:

- `/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/braintree-express-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/worldpay-express-adapter.js`

Each adapter lazily loads its provider SDK, detects device/wallet capability, queries `POST /api/merchello/checkout/express/quote` when shipping addresses change, and submits the authorized token to `/api/merchello/checkout/express` (or `/{provider}/capture-order`). When reusing these adapters in a split-origin SPA, set `window.MerchelloPayment = { apiBaseUrl: "https://api.example.com", ... }` — all adapter `fetch()` calls include `credentials: "include"` and prefix relative `/api/merchello/*` paths with `apiBaseUrl`.

## Next Steps

- [Payment Providers](../payments/payment-providers.md) — API keys, webhooks, and per-provider setup details
- [Checkout Flow Overview](./checkout-flow.md) — standard vs. express checkout lifecycle
- [Checkout Shipping Selection](./checkout-shipping.md) — warehouse grouping and live carrier rates
- [Checkout API Reference](../api/checkout-api.md) — full endpoint and DTO reference
