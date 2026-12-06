# Checkout API Reference

End-to-end JSON API for checkout: basket state, addresses, address lookup, shipping groups, discounts, member accounts, abandoned checkout recovery, payments, express checkout, client logging, and post-purchase upsells.

**Base URL:** `/api/merchello/checkout`  
**Authentication:** Anonymous unless noted.

---

## Basket

### GET `/basket`

Current basket with store-currency and display-currency totals (`CheckoutBasketDto`). When empty, returns `isEmpty: true` with currency context fields only.

```json
{
  "id": "...",
  "isEmpty": false,
  "lineItems": [],
  "subTotal": 89.97,
  "discount": 0,
  "adjustedSubTotal": 89.97,
  "tax": 18.00,
  "shipping": 5.99,
  "total": 113.96,
  "currency": "GBP",
  "currencySymbol": "£",
  "displayTotal": 113.96,
  "formattedDisplayTotal": "£113.96",
  "displayCurrencyCode": "GBP",
  "displayCurrencySymbol": "£",
  "exchangeRate": 1.0,
  "displayPricesIncTax": false,
  "billingAddress": null,
  "shippingAddress": null,
  "appliedDiscounts": [],
  "errors": []
}
```

---

## Countries & Regions

| Method | Route | Response | Notes |
| --- | --- | --- | --- |
| `GET` | `/shipping/countries` | `CountryDto[]` (`code`, `name`) | Filtered by warehouse service regions |
| `GET` | `/shipping/regions/{countryCode}` | `RegionDto[]` (`regionCode`, `name`) | Filtered by warehouse service regions |
| `GET` | `/billing/countries` | `CountryDto[]` | All countries (unrestricted) |
| `GET` | `/billing/regions/{countryCode}` | `RegionDto[]` | All regions for country |

---

## Addresses

### POST `/addresses`

Validate and save billing/shipping addresses (`SaveAddressesRequestDto`). When `shippingSameAsBilling` is `true`, billing is copied to shipping. Supply `password` to create and link an Umbraco member account during checkout.

```json
{
  "email": "customer@example.com",
  "billingAddress": {
    "name": "Jane Doe",
    "company": null,
    "addressOne": "123 High Street",
    "addressTwo": null,
    "townCity": "London",
    "countyState": "Greater London",
    "regionCode": null,
    "postalCode": "EC1A 1BB",
    "country": "United Kingdom",
    "countryCode": "GB",
    "phone": "+44 20 7946 0958"
  },
  "shippingAddress": null,
  "shippingSameAsBilling": true,
  "acceptsMarketing": false,
  "password": null
}
```

**Responses:**
- `200`: `{ "success": true, "message": "Addresses saved successfully.", "basket": { /* CheckoutBasketDto */ } }`
- `400`: `{ "success": false, "message": "...", "errors": { "billing.name": "Name is required." } }` (missing basket or validation errors; required address fields: `name`, `addressOne`, `townCity`, `countryCode`, `postalCode`, plus `phone` on billing if `BillingPhoneRequired` is enabled).

---

## Address Lookup

Powers checkout address autocomplete (built-in `GetAddressLookupProvider` for getAddress.io, or any custom `IAddressLookupProvider`).

| Method | Route | Rate limit | Request / Response |
| --- | --- | --- | --- |
| `GET` | `/address-lookup/config` | None | Returns `AddressLookupClientConfigDto` (`isEnabled`, `providerAlias`, `providerName`, `supportedCountries`, `minQueryLength`, `maxSuggestions`) |
| `POST` | `/address-lookup/suggestions` | 30 req/min/IP (`429`) | Req: `{ "query", "countryCode", "limit", "sessionId" }` → Res: `{ "success", "errorMessage", "suggestions": [{ "id", "label", "description" }] }` |
| `POST` | `/address-lookup/resolve` | 20 req/min/IP (`429`) | Req: `{ "id", "countryCode", "sessionId" }` → Res: `{ "success", "errorMessage", "address": { "company", "addressOne", "addressTwo", "townCity", "countyState", "regionCode", "postalCode", "country", "countryCode" } }` |

---

## Checkout Initialization & Shipping

### POST `/initialize`

Recommended entry point for single-page and express checkouts. Sets shipping country/state, syncs basket display currency, groups items by warehouse/grouping strategy, and optionally auto-selects shipping.

**Request (`InitializeCheckoutRequestDto`):**

```json
{
  "countryCode": "GB",
  "stateCode": null,
  "autoSelectShipping": true,
  "email": "customer@example.com",
  "previousShippingSelections": {}
}
```

**Response (`200` — `InitializeCheckoutResponseDto`):**

```json
{
  "success": true,
  "basket": { /* CheckoutBasketDto */ },
  "shippingGroups": [
    {
      "groupId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
      "groupName": "Main Warehouse",
      "warehouseId": "...",
      "lineItems": [],
      "shippingOptions": [
        {
          "id": "11111111-1111-1111-1111-111111111111",
          "selectionKey": "so:11111111-1111-1111-1111-111111111111",
          "name": "Standard Delivery",
          "cost": 5.99,
          "formattedCost": "£5.99",
          "providerKey": "flat-rate",
          "serviceCode": null,
          "isFallbackRate": false
        }
      ],
      "selectedShippingOptionId": "so:11111111-1111-1111-1111-111111111111",
      "hasFallbackRates": false
    }
  ],
  "combinedShippingTotal": 5.99,
  "formattedCombinedShippingTotal": "£5.99",
  "shippingAutoSelected": true,
  "currencyDecimalPlaces": 2
}
```

Returns `400` if `countryCode` is missing or the basket is empty; `422` when items cannot ship to the destination (with item-level `basket.errors`).

### GET `/shipping-groups`

Get current shipping groups and options (`SelectShippingResponseDto`: `success`, `basket`, `shippingGroups`). Returns `400` if no basket exists or `422` if grouping fails.

### POST `/shipping`

Save shipping selections per group (`SelectShippingRequestDto`). All dictionaries are keyed by `groupId` (Guid). Selection values follow the stable contract: `so:{guid}` (flat-rate) or `dyn:{provider}:{serviceCode}` (dynamic carrier).

```json
{
  "selections": {
    "3fa85f64-5717-4562-b3fc-2c963f66afa6": "so:11111111-1111-1111-1111-111111111111",
    "7c9e6679-7425-40de-944b-e07fc1f90ae7": "dyn:ups:03"
  },
  "quotedCosts": {
    "7c9e6679-7425-40de-944b-e07fc1f90ae7": 12.50
  },
  "deliveryDates": {
    "3fa85f64-5717-4562-b3fc-2c963f66afa6": "2026-04-02"
  }
}
```

Returns `200` with updated `basket` and `shippingGroups`, `400` if no basket exists, or `422` if any group lacks a valid selection.

---

## Discounts

### POST `/discount/apply`

Apply a promotional code.

**Request:** `{ "code": "SUMMER20" }`  
**Response (`200` — `ApplyDiscountResponseDto`):**

```json
{
  "success": true,
  "message": "Discount applied successfully.",
  "basket": { /* CheckoutBasketDto */ },
  "discountDelta": 17.99
}
```

`discountDelta` is the absolute change in `displayDiscount` (display currency) for analytics. Returns `400` for invalid/expired codes or unmet rules.

### DELETE `/discount/{discountId}`

Remove a promotional discount (`discountId`: Guid). Returns `200` (`ApplyDiscountResponseDto`) or `400`.

---

## Terms & Policies

### GET `/terms/{key}`

Render policy HTML (keys are sanitized to letters only):

- `terms` / `privacy` — rendered from DB-backed store policy settings
- Any other key — resolves logical view `Checkout/{Key}` (PascalCase), checking `~/Views/Checkout/{Key}.cshtml` first before falling back to `~/App_Plugins/Merchello/Views/Checkout/{Key}.cshtml`

**Response (`200`):** `{ "success": true, "html": "<p>...</p>" }` (or `{ "success": false, "message": "..." }`).

---

## Member Accounts

| Method | Route | Request | Behavior / Response |
| --- | --- | --- | --- |
| `POST` | `/check-email` | `{ "email" }` | Always returns `200` `{ "hasExistingAccount": false }` (prevents user enumeration) |
| `POST` | `/credit-check` | `{ "email" }` | Checks Purchase Order credit limit. Returns `{ "hasCreditLimit", "creditLimitExceeded" }`; returns both `false` when anonymous or email does not match signed-in member |
| `POST` | `/validate-password` | `{ "password" }` | Validates against Umbraco password policy → `{ "isValid", "errors": [] }` |
| `POST` | `/sign-in` | `{ "email", "password" }` | Signs in member and links customer record → `SignInResultDto` |
| `POST` | `/sign-out` | — | Signs out current member → `{ "success": true }` |
| `POST` | `/forgot-password` | `{ "email", "resetBaseUrl"? }` | Rate-limited (5 req / 15 min / IP); always returns `200` to prevent email enumeration |
| `POST` | `/validate-reset-token` | `{ "email", "token" }` | Validates reset token → `{ "isValid", "errorMessage" }` |
| `POST` | `/reset-password` | `{ "email", "token", "newPassword" }` | Completes reset (`400` if any field is empty) → `ResetPasswordResultDto` |

---

## Abandoned Checkout Recovery

| Method | Route | Rate limit | Behavior |
| --- | --- | --- | --- |
| `POST` | `/capture-email` | None | Saves `{ "email" }` to session/basket and starts abandoned checkout tracking (`400` if invalid email or empty basket) |
| `POST` | `/capture-address` | None | Partial save of `SaveAddressesRequestDto` (`isPartial: true`) without recalculation |
| `GET` | `/recover/{token}` | 10 req/min/IP (`429`) | Restores basket, sets `MerchBasketId` cookie for guests, checks stock/shipping availability → `{ "success", "message", "basket", "hasUnavailableItems", "unavailableItems" }`. Returns `404` if invalid or `503` if recovery service is unavailable |
| `GET` | `/recover/{token}/validate` | 10 req/min/IP (`429`) | Validates token without restoring → `{ "valid": true, "basketTotal", "formattedTotal", "itemCount", "customerEmail" }` or `{ "valid": false, "message" }` |

---

## Payments

### GET `/payment-methods`

Available checkout payment methods (`PaymentMethodDto[]`):

```json
[
  {
    "providerAlias": "stripe",
    "methodAlias": "cards",
    "displayName": "Credit/Debit Card",
    "iconHtml": "<svg>...</svg>",
    "checkoutIconHtml": "<svg>...</svg>",
    "integrationType": 10,
    "supportsVaulting": true,
    "isExpressCheckout": false,
    "methodType": "cards"
  }
]
```

`integrationType` (`PaymentIntegrationType`) values: `0` (`Redirect`), `10` (`HostedFields`), `20` (`Widget`), `30` (`DirectForm`).

### GET `/payment-options`

Returns standard checkout methods (`providers`), the signed-in customer's `savedPaymentMethods`, `hasSavedPaymentMethods`, and `canSavePaymentMethods` (`CheckoutPaymentOptionsDto`). For express methods, use `GET /express-methods` or `GET /express-config`.

### POST `/pay` and POST `/{invoiceId}/pay`

Create a payment session. `POST /pay` creates the invoice from the basket first; `POST /{invoiceId}/pay` creates a session for an existing invoice (e.g., retry).

**Request (`InitiatePaymentDto`):**

```json
{
  "providerAlias": "stripe",
  "methodAlias": "cards",
  "returnUrl": "https://example.com/checkout/confirmation",
  "cancelUrl": "https://example.com/checkout/payment",
  "savePaymentMethod": false
}
```

**Response (`200` — `PaymentSessionResultDto`):**

```json
{
  "success": true,
  "invoiceId": "...",
  "sessionId": "...",
  "integrationType": 10,
  "redirectUrl": null,
  "clientToken": null,
  "clientSecret": "pi_..._secret_...",
  "javaScriptSdkUrl": "https://js.stripe.com/clover/stripe.js",
  "sdkConfiguration": {},
  "adapterUrl": "/App_Plugins/Merchello/js/checkout/adapters/stripe-payment-adapter.js",
  "providerAlias": "stripe",
  "methodAlias": "cards",
  "formFields": null
}
```

Returns `400` on validation/stock failure (includes `correlationId` and optional `unavailableItems`) or `404` on `/{invoiceId}/pay` when the invoice is missing.

### POST `/process-payment`

Complete a client-tokenized payment (e.g., Stripe Elements, Braintree Drop-in).

**Request (`ProcessPaymentDto`):**

```json
{
  "invoiceId": "...",
  "providerAlias": "stripe",
  "methodAlias": "cards",
  "paymentMethodToken": "pm_...",
  "formData": {},
  "savePaymentMethod": false,
  "setAsDefaultMethod": false
}
```

**Response (`200` — `ProcessPaymentResultDto`):**

```json
{
  "success": true,
  "invoiceId": "...",
  "paymentId": "...",
  "transactionId": "pi_...",
  "redirectUrl": "/checkout/confirmation/...",
  "paymentMethodSaved": false
}
```

### POST `/process-direct-payment`

Process a `DirectForm` payment (e.g., Purchase Order or manual payment) using `ProcessDirectPaymentDto` (`invoiceId` optional, `providerAlias`, `methodAlias`, `formData`). Returns `ProcessPaymentResultDto`.

### POST `/process-saved-payment`

Charge a vaulted payment method (requires Umbraco member authentication; returns `401` if unauthenticated, `404` if method/invoice not found).

**Request (`ProcessSavedPaymentMethodDto`):**

```json
{
  "invoiceId": "...",
  "savedPaymentMethodId": "...",
  "idempotencyKey": "unique-key-123"
}
```

Returns `ProcessPaymentResultDto`.

### GET `/return` and GET `/cancel`

Handle provider redirect callbacks (`PaymentReturnQueryDto` query parameters: `invoiceId`, `transactionId`, `sessionId`, `provider`). Return `PaymentReturnResultDto` (`success`, `message`, `invoiceId`, `paymentId`).

---

## Express Checkout

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/express-methods` | Enabled express checkout methods (`ExpressCheckoutMethodDto[]`, e.g., Apple Pay, Google Pay, PayPal) |
| `GET` | `/express-config` | Frontend SDK initialization config (`ExpressCheckoutConfigDto`) |
| `POST` | `/express` | Process express checkout (`ExpressCheckoutRequestDto` → `ExpressCheckoutResponseDto`) |
| `POST` | `/express-payment-intent` | Create a payment intent prior to express confirmation |
| `POST` | `/{providerAlias}/create-order` | Create a widget order (e.g., PayPal Smart Buttons) |
| `POST` | `/{providerAlias}/capture-order` | Capture an approved widget order |
| `POST` | `/worldpay/apple-pay-validate` | Validate a Worldpay Apple Pay merchant session |

---

## Client Logging

### POST `/log`

Ingests batched client-side checkout log entries (`CheckoutLogBatchDto`) into server `ILogger`.

- **Limits:** max 25 entries/batch, 32 KB request body, 20 requests/min/IP (rate-limited silently).
- **Entry fields:** `level` (`debug`/`info`/`warning`/`error`/`critical`), `message` (max 500 chars), `category` (`payment`/`shipping`/`address`/`validation`/`api`/`adapter`/`init`/`general`), `errorCode`, `checkoutStep`, `url`, `sessionId`, `timestamp`, `userAgent`.
- **Response:** Always `204 No Content`.

---

## Post-Purchase Upsells

**Base URL:** `/api/merchello/checkout/post-purchase`  
**Authentication:** Requires the `Merchello.ConfirmationToken` cookie matching `invoiceId` (returns `403 Forbidden` otherwise).

### GET `/{invoiceId}`

Get post-purchase offers for an invoice (`PostPurchaseUpsellsDto`). Returns `404` if no post-purchase session exists.

```json
{
  "invoiceId": "...",
  "invoiceNumber": "INV-0042",
  "suggestions": [{ "upsellRuleId": "...", "heading": "Add this to your order", "products": [] }],
  "savedPaymentMethod": { "id": "...", "displayLabel": "Visa ending in 4242" },
  "timeRemainingSeconds": 285,
  "windowExpired": false
}
```

### POST `/{invoiceId}/preview`

Preview price, tax, and shipping impact without charging (`PreviewPostPurchaseDto` → `PostPurchasePreviewDto` or `404`):

```json
{ "productId": "...", "quantity": 1, "addons": [] }
```

### POST `/{invoiceId}/add`

Add the item to the order and charge the saved payment method (`AddPostPurchaseUpsellDto` → `PostPurchaseResultDto` or `400`).

```json
{
  "productId": "...",
  "quantity": 1,
  "upsellRuleId": "...",
  "savedPaymentMethodId": "...",
  "idempotencyKey": "unique-key-123",
  "addons": []
}
```

> **Warning:** Always generate a unique `idempotencyKey` per user action to prevent duplicate charges on retries.

### POST `/{invoiceId}/skip`

Skip post-purchase offers and immediately release the fulfillment hold. Returns `204 No Content` (or `400` on error).
