---
description: Complete Merchello Checkout API reference covering headless checkout sequencing, addresses, shipping selection, discounts, rate limits, payments, and post-purchase upsells.
---

# Checkout API Reference

End-to-end JSON API for checkout: canonical state snapshots, basket totals, addresses, address lookup, shipping groups, discounts, member accounts, abandoned checkout recovery, payments, express checkout, client logging, and post-purchase upsells.

**Base URL:** `/api/merchello/checkout`  
**Authentication:** Anonymous unless noted.

!!! tip "Looking for a step-by-step tutorial?"
    This page is the complete endpoint contract reference. For a guided narrative walkthrough with frontend examples, see [Checkout API Walkthrough](../checkout/checkout-api.md).

## Complete Headless Checkout Sequence

Every custom or headless checkout follows the same sequence (pass `credentials: "include"` on every request so `MerchBasketId` and `Merchello.ConfirmationToken` cookies persist):

```text
1. Bootstrap state
     GET  /state                (canonical snapshot: basket, shippingGroups, paymentOptions, upsells)
     OR
     POST /initialize           (set country/region/postal, group items, optionally auto-select shipping)

2. Capture & save customer details
     POST /addresses            (saves billing + shipping addresses, optional member account creation)
     POST /shipping             (saves per-group selections: "so:{guid}" or "dyn:{provider}:{code}")
     POST /discount/apply       (optional promo code; 5 attempts/min/basket)

3. Load payment options & create payment session
     GET  /payment-options      (standard methods + signed-in customer's saved methods)
     POST /pay                  (creates invoice from basket + returns PaymentSessionResultDto)

4. Branch on PaymentSessionResultDto.integrationType:
     0  (Redirect)     -> Navigate browser to session.redirectUrl; provider returns to /checkout/return
                          (or /checkout/cancel), which calls GET /return (or GET /cancel).
     10 (HostedFields) -> Load javaScriptSdkUrl + adapterUrl, mount card iframes, tokenize,
                          and submit via POST /process-payment.
     20 (Widget)       -> Load javaScriptSdkUrl + adapterUrl, render provider widget/button
                          (may call POST /{providerAlias}/create-order & capture-order or /process-payment).
     30 (DirectForm)   -> Render session.formFields inline and submit via POST /process-direct-payment.
     (Saved method)    -> Call POST /process-saved-payment directly (member auth; invoiceId is optional —
                          Merchello creates or reuses the unpaid invoice automatically).

5. Post-purchase & order confirmation
     If response.hasPostPurchaseOffers is true:
       GET/POST /post-purchase/{invoiceId}/* (optional one-click upsells)
     GET /confirmation/{invoiceId} (receipt, display totals, downloads, confirmation upsells)
```

---

## Checkout State & Basket

### GET `/state`

Returns the canonical, versioned checkout snapshot (`CheckoutStateDto`: basket, shipping groups, addresses, payment methods, saved methods, express config, address lookup config, and checkout upsells) in a single call.

| Query parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `countryCode` | string | null | Optional destination country override |
| `regionCode` | string | null | Optional destination region override |
| `postalCode` | string | null | Optional postal code for live carrier estimates |
| `includePaymentOptions` | bool | `true` | Include available payment and saved methods |
| `includeUpsells` | bool | `true` | Include checkout upsell suggestions |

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
| `GET` | `/shipping/regions/{countryCode}` | `RegionDto[]` (`countryCode`, `regionCode`, `name`) | Filtered by warehouse service regions |
| `GET` | `/billing/countries` | `CountryDto[]` | All countries (unrestricted) |
| `GET` | `/billing/regions/{countryCode}` | `RegionDto[]` (`countryCode`, `regionCode`, `name`) | All regions for country |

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
  "deliveryDates": {
    "3fa85f64-5717-4562-b3fc-2c963f66afa6": "2026-04-02"
  }
}
```

!!! note "`quotedCosts` Is Server-Authoritative"
    `SelectShippingRequestDto` retains an optional `quotedCosts` property for compatibility, but **shipping prices are always server-authoritative**. `CheckoutService.SaveShippingSelectionsAsync()` recalculates shipping options server-side and honors only server-stored session quotes (`CheckoutSession.QuotedShippingCosts`) that match the exact `selectionKey`, are unexpired, and match the current basket/address fingerprint (charging `Math.Min(liveCost, serverQuotedCost)` so shoppers are protected against sudden mid-checkout carrier spikes without ever trusting client-supplied prices).

Returns `200` with updated `basket` and `shippingGroups`, `400` if no basket exists, or `422` if any group lacks a valid selection.

---

## Discounts

### POST `/discount/apply`

Apply a promotional code. Rate-limited to **5 attempts/minute per basket** (`429 Too Many Requests`).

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

`discountDelta` is the absolute change in `displayDiscount` (display currency) for analytics. Returns `400` for invalid/expired codes or unmet rules, and `429` when rate-limited.

### DELETE `/discount/{discountId}`

Remove a promotional discount (`discountId`: Guid). Returns `200` (`ApplyDiscountResponseDto`) or `400`.

---

## Terms & Policies

### GET `/terms/{key}`

Render policy HTML (keys are sanitized to letters only):

- `terms` / `privacy` — rendered from DB-backed store policy settings
- Any other key — resolves logical view `Checkout/{Key}` (PascalCase), checking `~/Views/Checkout/{Key}.cshtml` first before falling back to `~/App_Plugins/Merchello/Views/Checkout/{Key}.cshtml` (internal checkout flow views such as `Singlepage`, `Confirmation`, `Layout`, etc. are blocked)

**Response (`200`):** `{ "success": true, "html": "<p>...</p>" }` (or `{ "success": false, "message": "..." }`).

---

## Member Accounts

| Method | Route | Request | Rate limit | Behavior / Response |
| --- | --- | --- | --- | --- |
| `POST` | `/check-email` | `{ "email" }` | None | Always returns `200` `{ "hasExistingAccount": false }` (prevents user enumeration) |
| `POST` | `/credit-check` | `{ "email" }` | None | Checks Purchase Order credit limit. Returns `{ "hasCreditLimit", "creditLimitExceeded" }`; returns both `false` when anonymous or email does not match signed-in member |
| `POST` | `/validate-password` | `{ "password" }` | None | Validates against Umbraco password policy → `{ "isValid", "errors": [] }` |
| `POST` | `/sign-in` | `{ "email", "password" }` | 30 req / 5 min / IP **and** 10 req / 5 min / IP+email (`429`) | Signs in member, links customer record, and merges guest basket → `SignInResultDto` |
| `POST` | `/sign-out` | — | None | Signs out current member and clears `Merchello.ConfirmationToken` → `{ "success": true }` |
| `POST` | `/forgot-password` | `{ "email", "resetBaseUrl"? }` | 5 req / 15 min / IP | Always returns `200` (even when rate-limited) to prevent email enumeration |
| `POST` | `/validate-reset-token` | `{ "email", "token" }` | 10 req / min / IP (`429`) | Validates reset token → `{ "isValid", "errorMessage" }` |
| `POST` | `/reset-password` | `{ "email", "token", "newPassword" }` | 10 req / min / IP (`429`) | Completes reset (`400` if any field is empty) → `ResetPasswordResultDto` |

---

## Abandoned Checkout Recovery

| Method | Route | Rate limit | Behavior |
| --- | --- | --- | --- |
| `POST` | `/capture-email` | None | Saves `{ "email" }` to session/basket and starts abandoned checkout tracking (`400` if invalid email or empty basket) |
| `POST` | `/capture-address` | None | Partial save of `SaveAddressesRequestDto` (`isPartial: true`) without recalculation |
| `GET` | `/recover/{token}` | 10 req/min/IP (`429`) | Restores basket, sets `MerchBasketId` cookie, checks stock/shipping availability → `{ "success", "message", "basket", "hasUnavailableItems", "unavailableItems" }`. Returns `404` if invalid or `503` if recovery service is unavailable |
| `GET` | `/recover/{token}/validate` | 10 req/min/IP (`429`) | Validates token without restoring → `{ "valid": true, "basketTotal", "formattedTotal", "itemCount", "customerEmail" }` or `{ "valid": false, "message" }` |

---

## Payments

### GET `/payment-methods`

Available checkout payment methods (`PaymentMethodDto[]`):

```json
[
  {
    "providerAlias": "stripe",
    "methodAlias": "cards-elements",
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

!!! note "Stripe Card `methodAlias` Values"
    Stripe exposes three card methods: `cards-elements` (`HostedFields`, unified Payment Element), `cards-hosted` (`HostedFields`, individual card number/expiry/CVC fields), and `cards` (`Redirect`, Stripe Checkout hosted page). Always pass the exact `methodAlias` returned by `GET /payment-methods` or `GET /payment-options`.

### GET `/payment-options`

Returns standard checkout methods (`providers`), the signed-in customer's `savedPaymentMethods`, `hasSavedPaymentMethods`, and `canSavePaymentMethods` (`CheckoutPaymentOptionsDto`). For express methods, use `GET /express-methods` or `GET /express-config`.

### POST `/pay` and POST `/{invoiceId}/pay`

Create a payment session. `POST /pay` creates the invoice from the basket first; `POST /{invoiceId}/pay` creates a session for an existing invoice (e.g., retry).

**Request (`InitiatePaymentDto`):**

```json
{
  "providerAlias": "stripe",
  "methodAlias": "cards-elements",
  "returnUrl": "https://example.com/checkout/return",
  "cancelUrl": "https://example.com/checkout/cancel",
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
  "methodAlias": "cards-elements",
  "formFields": null
}
```

Returns `400` on validation/stock failure (includes `correlationId` and optional `unavailableItems`) or `404` on `/{invoiceId}/pay` when the invoice is missing.

### POST `/process-payment`

Complete a client-tokenized payment (e.g., Stripe Elements `cards-elements` / `cards-hosted`, Braintree Hosted Fields).

**Request (`ProcessPaymentDto`):**

```json
{
  "invoiceId": "...",
  "providerAlias": "stripe",
  "methodAlias": "cards-elements",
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
  "hasPostPurchaseOffers": false,
  "paymentMethodSaved": false
}
```

### POST `/process-direct-payment`

Process a `DirectForm` payment (e.g., Purchase Order or manual payment) using `ProcessDirectPaymentDto` (`invoiceId` optional, `providerAlias`, `methodAlias`, `formData`). Returns `ProcessPaymentResultDto` (including `hasPostPurchaseOffers`).

### POST `/process-saved-payment`

Charge a vaulted payment method (requires Umbraco member authentication; returns `401` if unauthenticated, `404` if method/invoice not found).

`invoiceId` is **optional** — omit it (or pass `null`) to let Merchello validate the active basket, checkout session addresses/shipping, and stock, then create or reuse the unpaid invoice automatically in a single call.

**Request (`ProcessSavedPaymentMethodDto`):**

```json
{
  "invoiceId": null,
  "savedPaymentMethodId": "...",
  "idempotencyKey": "unique-key-123"
}
```

Returns `ProcessPaymentResultDto` (including `invoiceId`, `paymentId`, and `hasPostPurchaseOffers`).

### GET `/return` and GET `/cancel`

Handle provider redirect callbacks (`PaymentReturnQueryDto` query parameters: `invoiceId`, `transactionId`, `sessionId`, `provider`). Return `PaymentReturnResultDto` (`success`, `message`, `invoiceId`, `paymentId`, `redirectUrl`, `hasPostPurchaseOffers`).

### GET `/confirmation/{invoiceId}`

Returns the full order confirmation payload (`OrderConfirmationDto`) for headless/SPA receipt pages, including display-currency totals, `currencyDecimalPlaces`, tax-inclusive display fields, shipping groups, instant digital `downloads`, and `confirmationUpsells`.

- **Security:** Sets `Cache-Control: no-store`. Authorizes access via either the Data Protection-signed `Merchello.ConfirmationToken` cookie issued at payment completion **or** an authenticated Umbraco member matching `invoice.CustomerId`. If a member is signed in and does **not** own the invoice, access is denied even with a cookie (`403 Forbidden`).
- **Basket cleanup:** Defensively deletes `MerchBasketId` only when the browser's cookie matches `invoice.BasketId`.

**Responses:** `200 OK` (`OrderConfirmationDto`), `403 Forbidden`, or `404 Not Found`.

---

## Express Checkout

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/express-methods` | Enabled express checkout methods (`ExpressCheckoutMethodDto[]`, e.g., Apple Pay, Google Pay, PayPal) |
| `GET` | `/express-config` | Frontend SDK initialization config (`ExpressCheckoutConfigDto`) |
| `POST` | `/express/quote` | Quote shipping and totals for an express wallet address change (`ExpressQuoteRequestDto` → `ExpressQuoteResponseDto`) |
| `POST` | `/express` | Process express checkout (`ExpressCheckoutRequestDto` → `ExpressCheckoutResponseDto`, includes `hasPostPurchaseOffers`) |
| `POST` | `/express-payment-intent` | Create a payment intent prior to express confirmation (supports optional SPA `returnUrl` / `cancelUrl`) |
| `POST` | `/{providerAlias}/create-order` | Create a widget order (e.g., PayPal Smart Buttons / Shop Pay; supports optional `returnUrl` / `cancelUrl` and returns `orderId` + `invoiceId`) |
| `POST` | `/{providerAlias}/capture-order` | Capture an approved widget order (`invoiceId` optional — falls back to active checkout session; returns `hasPostPurchaseOffers`) |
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
**Authentication:** All endpoints require a valid `Merchello.ConfirmationToken` cookie matching `invoiceId` (and if signed in, the member must own the invoice). **`POST /{invoiceId}/add` additionally requires an authenticated Umbraco member who owns the invoice** — anonymous/guest requests return `403 Forbidden`.

### GET `/{invoiceId}`

Get post-purchase offers for an invoice (`PostPurchaseUpsellsDto`). Returns `404` if no post-purchase session exists or `403` if unauthorized.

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

Preview price, tax, and shipping impact without charging (`PreviewPostPurchaseDto` → `PostPurchasePreviewDto`, `403`, or `404`):

```json
{ "productId": "...", "quantity": 1, "addons": [] }
```

### POST `/{invoiceId}/add`

Add the item to the order and charge the saved payment method (`AddPostPurchaseUpsellDto` → `PostPurchaseResultDto`, `400`, or `403`). Requires **both** the `Merchello.ConfirmationToken` cookie **and** an authenticated Umbraco member matching `invoice.CustomerId`.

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

!!! warning "Unique `idempotencyKey` Required"
    Always generate a unique `idempotencyKey` per user action to prevent duplicate charges on retries.

### POST `/{invoiceId}/skip`

Skip post-purchase offers and immediately release the fulfillment hold. Returns `204 No Content` (or `400`/`403` on error).

---

## Related Guides

- [Checkout API Walkthrough](../checkout/checkout-api.md)
- [Storefront API Reference](storefront-api.md)
- [Rate Limiting](../advanced/rate-limiting.md)
- [Express Checkout](../checkout/express-checkout.md)
