# Checkout API Reference

Public (anonymous) JSON REST API under `/api/merchello/checkout`, split across three controllers:

- [`CheckoutApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs) — basket, locations, addresses, init, shipping, discounts, auth, credit check, address lookup, terms, recovery.
- [`CheckoutPaymentsApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPaymentsApiController.cs) — payment methods/options, sessions, processing, redirect callbacks, express checkout, widget orders.
- [`CheckoutLogApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutLogApiController.cs) — batched client-side logging.

!!! warning "Invariants"
    Controllers contain no business logic — basket totals come from `CheckoutService.CalculateBasketAsync()`. Basket amounts stay in **store currency**; display amounts multiply by `exchangeRate`; invoicing divides by the locked rate (never charge `displayTotal`). See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Basket & Initialization

### `GET /basket` → `200 OK` [`CheckoutBasketDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Dtos/CheckoutBasketDto.cs)

Carries store-currency amounts, display-currency amounts, pre-formatted strings, and tax-inclusive fields (`isEmpty: true` when empty):

```json
{
  "id": "8b0a...", "isEmpty": false, "lineItems": [],
  "subTotal": 99.99, "discount": 0, "adjustedSubTotal": 99.99, "tax": 17.50, "shipping": 5.00, "total": 122.49,
  "isTaxEstimated": false, "taxEstimationReason": null, "currency": "GBP", "currencySymbol": "£", "formattedTotal": "£122.49",
  "displaySubTotal": 122.49, "displayDiscount": 0, "displayTax": 21.46, "displayShipping": 6.13, "displayTotal": 150.08,
  "displayCurrencyCode": "USD", "displayCurrencySymbol": "$", "formattedDisplayTotal": "$150.08", "exchangeRate": 1.2253,
  "displayPricesIncTax": false, "taxInclusiveDisplaySubTotal": 0, "taxInclusiveDisplayDiscount": 0, "taxIncludedMessage": null,
  "billingAddress": null, "shippingAddress": null, "appliedDiscounts": [], "errors": []
}
```

### `POST /initialize` → `200 OK` `InitializeCheckoutResponseDto` (`422` if items cannot ship)

Sets shipping location, syncs currency, groups items, restores valid `previousShippingSelections`, and optionally auto-selects shipping (`autoSelectShipping` defaults to `true`):

```json
// Request (InitializeCheckoutRequestDto)
{ "countryCode": "US", "stateCode": "CA", "autoSelectShipping": true, "email": null, "previousShippingSelections": null }

// Response (InitializeCheckoutResponseDto)
{
  "success": true, "basket": { ... },
  "shippingGroups": [{
    "groupId": "...", "groupName": "Shipment from Warehouse 1", "warehouseId": "...", "lineItems": [...],
    "shippingOptions": [{ "id": "...", "name": "Standard", "daysFrom": 3, "daysTo": 5, "isNextDay": false, "cost": 5.99, "formattedCost": "$5.99", "selectionKey": "so:abc123...", "providerKey": "flat-rate" }],
    "selectedShippingOptionId": "so:abc123...", "hasFallbackRates": false
  }],
  "combinedShippingTotal": 5.99, "formattedCombinedShippingTotal": "$5.99", "shippingAutoSelected": true, "currencyDecimalPlaces": 2
}
```

## Locations, Addresses & Shipping

| Method | Endpoint | Notes |
|--------|----------|-------|
| `GET` | `/shipping/countries`, `/shipping/regions/{countryCode}` | `CountryDto[]` / `RegionDto[]` restricted to warehouse service regions |
| `GET` | `/billing/countries`, `/billing/regions/{countryCode}` | `CountryDto[]` / `RegionDto[]` (all countries/regions) |
| `POST` | `/addresses` | `SaveAddressesRequestDto` → `200` `SaveAddressesResponseDto` (`400` validation errors). Optional `password` creates/links member ([Checkout Addresses](checkout-addresses.md), [Checkout Authentication](checkout-authentication.md)). |
| `POST` | `/capture-email` | `{ "email" }` → early email save + abandoned-cart tracking |
| `POST` | `/capture-address` | `SaveAddressesRequestDto` → partial save (`IsPartial = true`, no recalculation) |
| `GET` | `/shipping-groups` | `SelectShippingResponseDto` (`basket` + `shippingGroups`; `422` on grouping failure) |
| `POST` | `/shipping` | `SelectShippingRequestDto` → validates & saves selections (`so:{guid}` or `dyn:{provider}:{serviceCode}`), recalculates basket (`422` on error). Server-stored quotes (`Math.Min(liveCost, quotedCost)`) are authoritative ([Checkout Shipping](checkout-shipping.md)). |

**`POST /shipping` request (`SelectShippingRequestDto`):**

```json
{ "selections": { "group-1": "so:option-guid", "group-2": "dyn:fedex:FEDEX_GROUND" }, "quotedCosts": { "group-2": 12.50 }, "deliveryDates": null }
```

## Discounts, Auth & Utilities

| Method | Endpoint | Rate Limit | Request / Response |
|--------|----------|------------|--------------------|
| `POST` | `/discount/apply` | 5/min/basket | `{ "code" }` → `ApplyDiscountResponseDto` (`success`, `message`, `basket`, `discountDelta`) |
| `DELETE` | `/discount/{discountId:guid}` | — | Removes promotional discount → `ApplyDiscountResponseDto` |
| `POST` | `/check-email` | — | `{ "email" }` → always `200` `{ "hasExistingAccount": false }` |
| `POST` | `/validate-password` | — | `{ "password" }` → `{ "isValid", "errors" }` |
| `POST` | `/sign-in` | Lockout | `{ "email", "password" }` → `SignInResultDto` |
| `POST` | `/sign-out` | — | Signs out member → `{ "success": true }` |
| `POST` | `/forgot-password` | 5/15m/IP (`200`) | `{ "email", "resetBaseUrl"? }` → always `200` `ForgotPasswordResultDto` |
| `POST` | `/validate-reset-token` | — | `{ "email", "token" }` → `ValidateResetTokenResultDto` |
| `POST` | `/reset-password` | — | `{ "email", "token", "newPassword" }` → `ResetPasswordResultDto` |
| `POST` | `/credit-check` | — | `{ "email" }` → `CreditCheckResultDto` (requires signed-in member matching `email`; else `{ false, false }`) |
| `GET` | `/address-lookup/config` | — | `AddressLookupClientConfigDto` |
| `POST` | `/address-lookup/suggestions` | 30/min/IP (`429`) | `{ "query", "countryCode", "limit", "sessionId"? }` → `{ "success", "suggestions" }` |
| `POST` | `/address-lookup/resolve` | 20/min/IP (`429`) | `{ "id", "countryCode", "sessionId"? }` → `{ "success", "address" }` |
| `GET` | `/terms/{key}` | — | DB store policy for `terms`/`privacy`, else RCL view `{Key}.cshtml` → `{ "success", "html" }` |
| `GET` | `/recover/{token}` | 10/min/IP (`429`) | Restores basket + checks availability → `{ "success", "message", "basket", "hasUnavailableItems", "unavailableItems" }` ([Abandoned Cart Recovery](abandoned-cart.md)) |
| `GET` | `/recover/{token}/validate` | 10/min/IP (`429`) | Validates token without restoring → `{ "valid", "basketTotal", "formattedTotal", "itemCount", "customerEmail" }` |
| `POST` | `/log` | 20/min/IP (`204`) | `CheckoutLogBatchDto` (max 25 entries, 32 KB) → always `204 No Content` |

## Payment Endpoints

Handled by `CheckoutPaymentsApiController` ([Payment System Overview](../payments/payment-system-overview.md)):

| Method | Endpoint | Request / Purpose |
|--------|----------|-------------------|
| `GET` | `/payment-methods` | `PaymentMethodDto[]` (`ShowInCheckout = true`) |
| `GET` | `/payment-options` | `CheckoutPaymentOptionsDto` (methods, saved methods, express options) |
| `POST` | `/pay` | `InitiatePaymentDto` → creates/reuses unpaid invoice (deferred for `DirectForm`) + `PaymentSessionResultDto` |
| `POST` | `/{invoiceId:guid}/pay` | `InitiatePaymentDto` → payment session for existing invoice (validates session ownership) |
| `POST` | `/process-payment` | `ProcessPaymentDto` → client-tokenized payment (`HostedFields` / SDK) |
| `POST` | `/process-direct-payment` | `ProcessDirectPaymentDto` → validates direct form (e.g., Purchase Order), creates invoice, records payment |
| `POST` | `/process-saved-payment` | `ProcessSavedPaymentMethodDto` → charges saved method (`401` if anonymous) |
| `GET` | `/return`, `/cancel` | `PaymentReturnQueryDto` query params → handles redirect gateway return (completes Amazon Pay or checks webhook payment) / cancellation |

**`InitiatePaymentDto`** (`providerAlias`, `returnUrl`, `cancelUrl` are required):

```json
{ "providerAlias": "stripe", "methodAlias": "cards-elements", "returnUrl": "https://shop.example.com/checkout/return", "cancelUrl": "https://shop.example.com/checkout/cancel", "savePaymentMethod": false }
```

## Express Checkout

Handled by `CheckoutPaymentsApiController` — see [Express Checkout](express-checkout.md) for DTO schemas and adapters:

| Method | Endpoint | Purpose |
|--------|----------|---------|
| `GET` | `/express-methods` | `ExpressCheckoutMethodDto[]` |
| `GET` | `/express-config` | `ExpressCheckoutConfigDto` (totals + per-method SDK/adapter config) |
| `POST` | `/express-payment-intent` | `ExpressPaymentIntentRequestDto` → Stripe PaymentIntent |
| `POST` | `/express` | `ExpressCheckoutRequestDto` → single-call order creation + express capture |
| `POST` | `/{providerAlias}/create-order`, `/{providerAlias}/capture-order` | External widget order creation & capture (e.g., PayPal Buttons) |
| `POST` | `/worldpay/apple-pay-validate` | `ApplePayValidationRequestDto` → server-side Apple Pay merchant validation for WorldPay |
