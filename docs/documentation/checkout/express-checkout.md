# Express Checkout

Express checkout completes payment in one tap using a digital wallet or embedded payment button — skipping address and shipping forms. The wallet returns an authorized payment token plus customer/shipping data, and Merchello creates the order and captures payment in a single call.

Related: [Payment Providers](../payments/payment-providers.md) · [Payment System Overview](../payments/payment-system-overview.md) · [Checkout Flow](checkout-flow.md) · [Checkout Shipping](checkout-shipping.md) · [Checkout API Reference](checkout-api.md#express-checkout)

## Supported Built-In Providers

Methods declared with `IsExpressCheckout = true` in `GetAvailablePaymentMethods()`:

| Provider | Express Methods | Integration & Setup |
|----------|-----------------|---------------------|
| **Stripe** | `applepay`, `googlepay`, `link`, `amazonpay`, `paypal`, `klarna` | **Stripe Express Checkout Element** (`stripe-express-adapter.js`). Configure API keys; verify Apple Pay domain in Stripe Dashboard. |
| **PayPal** | `paypal` | **PayPal Buttons SDK** (`paypal-unified-adapter.js`). Configure Client ID & Secret (`paylater` is non-express). |
| **Braintree** | `paypal`, `applepay`, `googlepay`, `venmo` | **Braintree Web SDK** (`braintree-express-adapter.js`). Enable wallets in Braintree console (Apple Pay needs Apple developer setup; Venmo is US mobile). |
| **WorldPay** | `applepay`, `googlepay` | **WorldPay express adapter** (`worldpay-express-adapter.js`). Configure credentials + `appleMerchantId`/`googleMerchantId`; Apple Pay uses WorldPay merchant validation endpoint. |

*Standalone `amazonpay` uses `PaymentIntegrationType.Redirect` (`IsExpressCheckout = false`); enable Amazon Pay via Stripe for an express wallet button.*

## API Endpoints (`/api/merchello/checkout`)

Handled by `CheckoutPaymentsApiController`:

### `GET /express-methods` → `ExpressCheckoutMethodDto[]`

```json
[{ "providerAlias": "stripe", "methodAlias": "applepay", "displayName": "Apple Pay", "icon": "icon-apple", "methodType": "apple-pay", "sortOrder": 0 }]
```

### `GET /express-config` → `ExpressCheckoutConfigDto`

`MerchelloCheckoutController` pre-builds this into `CheckoutViewModel.ExpressCheckoutConfig` (client falls back to this endpoint on failure):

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

### `POST /express-payment-intent` → Stripe PaymentIntent

`ExpressPaymentIntentRequestDto` (`amount` and `currency` are optional overrides defaulting to basket values):

```json
{ "providerAlias": "stripe", "methodAlias": "applepay", "amount": null, "currency": null }
```

### `POST /express` → Single-Shot Order & Capture

```json
// Request (ExpressCheckoutRequestDto)
{
  "providerAlias": "stripe", "methodAlias": "applepay", "paymentToken": "pi_...",
  "customerData": {
    "email": "customer@example.com", "phone": "+447700900000", "fullName": "Jane Smith",
    "shippingAddress": { "line1": "123 High Street", "line2": "", "city": "London", "region": "", "postalCode": "SW1A 1AA", "countryCode": "GB" },
    "billingAddress": null
  },
  "providerData": null
}

// 200 OK (ExpressCheckoutResponseDto)
{ "success": true, "invoiceId": "...", "paymentId": "...", "transactionId": "...", "redirectUrl": "/checkout/confirmation/...", "status": "completed", "errorMessage": null, "errorCode": null, "correlationId": null }
```

`ExpressCheckoutAddressDto` maps JSON `line1`/`line2`/`city`/`region` to C# `AddressOne`/`AddressTwo`/`TownCity`/`CountyState` for external SDK compatibility. When `billingAddress` is `null`, billing mirrors shipping.

### Widget & Merchant Validation

| Method | Endpoint | Purpose |
|--------|----------|---------|
| `POST` | `/{providerAlias}/create-order` | Creates external widget order (e.g., PayPal Buttons) and returns provider order ID |
| `POST` | `/{providerAlias}/capture-order` | Captures approved widget order and creates Merchello order |
| `POST` | `/worldpay/apple-pay-validate` | Proxies Apple Pay `onvalidatemerchant` (`{ "validationUrl", "displayName"? }`) server-side for WorldPay |

## Express Adapter Scripts

Registered on `window.MerchelloExpressAdapters` from stable, unhashed paths sourced from `src/Merchello/Client/public/js/checkout/adapters/` ([Asset Pipeline](../advanced/checkout-asset-pipeline.md)):

- `/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/braintree-express-adapter.js`
- `/App_Plugins/Merchello/js/checkout/adapters/worldpay-express-adapter.js`

Adapters load provider SDKs, auto-detect browser/device capability (Apple Pay on Safari, Google Pay on Chrome, Venmo on US mobile, PayPal on any browser), handle the wallet sheet, and submit tokens to `/api/merchello/checkout`.
