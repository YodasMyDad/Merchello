---
description: Complete Merchello Checkout API walkthrough and endpoint reference covering cookies, headless sequencing, addresses, shipping, discounts, gift cards, accounts, payments, express checkout, and post-purchase upsells.
---

# Checkout API Reference

End-to-end JSON API for custom and headless checkouts: state snapshots, basket totals, addresses, address lookup, shipping groups, discounts, gift cards, member accounts, abandoned recovery, draft-order checkout, payments, express checkout, client logging, and post-purchase upsells.

**Base URL:** `/api/merchello/checkout` · **Auth:** Anonymous unless noted.

!!! warning "Money & multi-currency invariant"
    Never compute totals, tax, discounts, or FX client-side. Basket amounts stay in **store currency**; render DTO `display*` / `formattedDisplay*` fields and let the server compute the authoritative invoice charge.

## Cookies, Credentials & Headless Flow

Send `Content-Type: application/json` on `POST` calls and `credentials: "include"` (`withCredentials: true`) on every request:

- **Cookies:** `MerchBasketId` (`HttpOnly`, guest basket, merged on sign-in), ASP.NET Core session cookie (`CheckoutSession`: shipping selections, 30-min server-quoted rates, applied gift cards, active `InvoiceId`), `Merchello.ShippingCountry` / `ShippingRegion` / `Currency`, `Merchello.ConfirmationToken` (`HttpOnly`, `SameSite=Strict`, Data Protection-signed receipt/post-purchase token).
- **Cross-origin SPAs:** set `"Merchello:Cookies": { "SameSite": "None" }` (enforces `Secure = true` & aligns `SessionOptions.Cookie`) and CORS with explicit origins + `.AllowCredentials()` ([Headless & SPA Guide](../getting-started/headless-spa-guide.md)).

```text
1. Bootstrap:   GET /state  OR  POST /initialize (country/region/postal, warehouse grouping, optional auto-select shipping)
2. Details:     POST /addresses  ->  POST /shipping  ->  POST /discount/apply  ->  POST /gift-cards/apply
3. Pay:         GET /payment-options  ->  POST /complete-free-order (if balance due == 0)
                OR POST /pay (creates invoice; retry via POST /{invoiceId}/pay) -> PaymentSessionResultDto
4. Branch on integrationType:
     0  Redirect     -> navigate redirectUrl; return calls GET /return (poll ~3s if webhook pending) or GET /cancel
     10 HostedFields -> mount javaScriptSdkUrl + adapterUrl -> tokenize -> POST /process-payment
     20 Widget       -> SDK + adapter -> POST /{providerAlias}/create-order & /capture-order (or /process-payment)
     30 DirectForm   -> POST /pay returns formFields (invoice NOT created yet) -> POST /process-direct-payment
     Saved method    -> member auth: POST /process-saved-payment (invoiceId optional; auto-creates/reuses invoice)
5. Post-pay:    if hasPostPurchaseOffers -> /post-purchase/{invoiceId}/*; then GET /confirmation/{invoiceId}
```

---

## State, Basket, Countries & Addresses

| Method | Route | Contract & Notes |
| --- | --- | --- |
| `GET` | `/state` | Single-call `CheckoutStateDto` (basket, shippingGroups, addresses, payment/saved methods, express & lookup config, upsells). Query: `countryCode`, `regionCode`, `postalCode`, `includePaymentOptions=true`, `includeUpsells=true`. |
| `GET` | `/basket` | `CheckoutBasketDto`: `id`, `isEmpty`, `lineItems[]`, store totals (`subTotal`, `discount`, `adjustedSubTotal`, `tax`, `shipping`, `total`, `currency`, `currencySymbol`), display totals (`displayTotal`, `formattedDisplayTotal`, `displayCurrencyCode`, `displayCurrencySymbol`, `exchangeRate`, `displayPricesIncTax`), `billingAddress`, `shippingAddress`, `appliedDiscounts[]`, `errors[]`. |
| `GET` | `/shipping/countries`, `/shipping/regions/{countryCode}` | `CountryDto[]` (`code`, `name`) / `RegionDto[]` (`countryCode`, `regionCode`, `name`) filtered by warehouse service regions. |
| `GET` | `/billing/countries`, `/billing/regions/{countryCode}` | Unrestricted `CountryDto[]` / `RegionDto[]`. |
| `GET` | `/saved-addresses` | `CustomerAddressDto[]` for signed-in member's customer (empty array for guests). |
| `POST` | `/addresses` | `SaveAddressesRequestDto`: `{ email, billingAddress, shippingAddress, shippingSameAsBilling, acceptsMarketing, password? }` (`password` creates/links Umbraco member). Address fields: `name`, `company`, `addressOne`, `addressTwo`, `townCity`, `countyState`, `regionCode`, `postalCode`, `country`, `countryCode`, `phone` (required: `name`, `addressOne`, `townCity`, `countryCode`, `postalCode` unless destination is a postal-code-optional country such as `HK`/`IE`/`AE`, `regionCode`/`countyState` when the country defines regions, + billing `phone` if `BillingPhoneRequired`). `200` `{ success, message, basket }`; `400` `{ success: false, message, errors }`. *(Digital & subscription items require member auth; see [Checkout Flow](../checkout/checkout-flow.md).)* |
| `GET` | `/address-lookup/config` | `AddressLookupClientConfigDto` (`isEnabled`, `providerAlias`, `providerName`, `supportedCountries`, `minQueryLength`, `maxSuggestions`). |
| `POST` | `/address-lookup/suggestions` | Req: `{ query, countryCode, limit, sessionId }` → `{ success, errorMessage, suggestions: [{ id, label, description }] }`. |
| `POST` | `/address-lookup/resolve` | Req: `{ id, countryCode, sessionId }` → `{ success, errorMessage, address: { company, addressOne, addressTwo, townCity, countyState, regionCode, postalCode, country, countryCode } }`. |

---

## Initialization & Shipping

| Method | Route | Contract & Notes |
| --- | --- | --- |
| `POST` | `/initialize` | Sets country/state, syncs currency, groups by warehouse, restores `previousShippingSelections`, optionally auto-selects shipping. Req (`InitializeCheckoutRequestDto`): `{ countryCode, stateCode?, autoSelectShipping, email?, previousShippingSelections? }`. Res (`InitializeCheckoutResponseDto`): `{ success, basket, shippingGroups: [{ groupId, groupName, warehouseId, lineItems, shippingOptions: [{ id, selectionKey, name, cost, formattedCost, providerKey, serviceCode, isFallbackRate }], selectedShippingOptionId, hasFallbackRates }], combinedShippingTotal, formattedCombinedShippingTotal, shippingAutoSelected, currencyDecimalPlaces }`. `400` missing country/empty basket; `422` unshippable (`basket.errors`). |
| `GET` | `/shipping-groups` | `SelectShippingResponseDto` (`success`, `basket`, `shippingGroups`; `400` no basket, `422` grouping failure). |
| `POST` | `/shipping` | `SelectShippingRequestDto`: `{ selections: { [groupId]: "so:{guid}" \| "dyn:{provider}:{serviceCode}" }, deliveryDates?: { [groupId]: "YYYY-MM-DD" } }`. Validates requested delivery dates against UTC `minDeliveryDate`/`maxDeliveryDate`/`NextDayCutOffTime` and allowed weekdays. Returns `200` updated `basket` & `shippingGroups`, `400` no basket, `422` invalid/missing selection or delivery date. |

```javascript
// Initialize & save shipping selections
const init = await fetch('/api/merchello/checkout/initialize', {
  method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ countryCode: 'GB', stateCode: null, autoSelectShipping: true })
}).then(r => r.json());

await fetch('/api/merchello/checkout/shipping', {
  method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ selections: { [groupId]: selectedOption.selectionKey }, deliveryDates: null })
});
```

!!! note "Server-authoritative shipping quotes"
    Client-supplied `quotedCosts` is never trusted. `CheckoutService.SaveShippingSelectionsAsync()` recalculates server-side and honors only unexpired (30-min) server-stored `CheckoutSession.QuotedShippingCosts` matching `selectionKey` and the basket/address fingerprint, charging `Math.Min(liveCost, serverQuotedCost)`.

---

## Discounts, Gift Cards & Policies

| Method | Route | Contract & Notes |
| --- | --- | --- |
| `POST` | `/discount/apply` | Req: `{ code }` → `ApplyDiscountResponseDto` (`success`, `message`, `basket`, `discountDelta` = display-currency change for analytics). `400` invalid/expired/unmet. |
| `DELETE` | `/discount/{discountId}` | Removes promotional discount `discountId` (Guid) → `ApplyDiscountResponseDto` (`400` on error). |
| `GET` | `/gift-cards` | Applied split-tender gift cards (`GiftCardCheckoutResultDto`: `success`, `appliedGiftCards[]`, `giftCardTotal`, `formattedGiftCardTotal`, `remainingBalanceDue`, `formattedRemainingBalanceDue`, `isFullyCoveredByGiftCards`). Auto-prunes cards on currency change. |
| `POST` | `/gift-cards/check-balance` | Req (`CheckGiftCardBalanceDto`): `{ code, pin? }` → `CheckGiftCardBalanceResultDto` (`isValid`, `maskedCode`, `currentBalance`, `currencyCode`, `expirationDate`, `errorMessage`). |
| `POST` | `/gift-cards/apply` | Req (`ApplyGiftCardDto`): `{ code, pin?, amount? }` → `GiftCardCheckoutResultDto` (`400` if empty basket, invalid, or buying gift cards with a gift card). If `isFullyCoveredByGiftCards`, finish via `POST /complete-free-order`. |
| `DELETE` | `/gift-cards/{giftCardId}` | Removes applied gift card `giftCardId` (Guid) → `GiftCardCheckoutResultDto`. |
| `GET` | `/terms/{key}` | Letters-only key: `terms`/`privacy` render DB policy settings; others resolve `~/Views/Checkout/{Key}.cshtml` then `~/App_Plugins/Merchello/Views/Checkout/{Key}.cshtml` (internal flow views blocked). Res: `{ success, html }` or `{ success: false, message }`. |

---

## Member Accounts, Recovery & Draft Orders

| Method | Route | Request | Behavior / Response |
| --- | --- | --- | --- |
| `POST` | `/check-email` | `{ email }` | Always `200` `{ hasExistingAccount: false }` (anti-enumeration) |
| `POST` | `/credit-check` | `{ email }` | PO credit limit → `{ hasCreditLimit, creditLimitExceeded }` (both `false` if anonymous or email ≠ member) |
| `POST` | `/validate-password` | `{ password }` | Umbraco password policy → `{ isValid, errors[] }` |
| `POST` | `/sign-in` | `{ email, password }` | Signs in member, links customer, merges guest basket → `SignInResultDto` |
| `POST` | `/sign-out` | — | Signs out member, clears `Merchello.ConfirmationToken` → `{ success: true }` |
| `POST` | `/forgot-password` | `{ email, resetBaseUrl? }` | Always `200` (anti-enumeration) |
| `POST` | `/validate-reset-token` | `{ email, token }` | `{ isValid, errorMessage }` |
| `POST` | `/reset-password` | `{ email, token, newPassword }` | Completes reset (`400` if empty) → `ResetPasswordResultDto` |
| `POST` | `/capture-email` / `/capture-address` | `{ email }` / `SaveAddressesRequestDto` | Early abandoned-cart capture (`capture-address` saves `isPartial: true` without recalculation) |
| `GET` | `/recover/{token}` | — | Restores basket, sets `MerchBasketId`, checks stock/shipping → `{ success, message, basket, hasUnavailableItems, unavailableItems }` (`404`/`503`) |
| `GET` | `/recover/{token}/validate` | — | Validates without restoring → `{ valid, basketTotal, formattedTotal, itemCount, customerEmail }` |
| `POST` | `/recover/unsubscribe` | `RecoveryUnsubscribeRequestDto` | Unsubscribes customer from recovery emails using signed token |
| `GET` / `POST` | `/draft/{token}`, `/draft/{token}/start` | — | Preview draft-order quote / hydrate basket & session to start checkout (`DraftOrderCheckoutController`; hosted page `GET /checkout/draft/{token}`) |

---

## Payments, Express Checkout & Confirmation

| Method | Route | Contract & Notes |
| --- | --- | --- |
| `GET` | `/payment-methods` | `PaymentMethodDto[]` (`providerAlias`, `methodAlias`, `displayName`, `iconHtml`, `checkoutIconHtml`, `integrationType` [`0` Redirect, `10` HostedFields, `20` Widget, `30` DirectForm], `requiresInvoiceBeforeSession`, `supportsVaulting`, `isExpressCheckout`, `methodType`). *(Stripe exposes `cards-elements`, `cards-hosted`, and `cards` — always pass the returned `methodAlias`.)* |
| `GET` | `/payment-options` | `CheckoutPaymentOptionsDto`: `providers`, `savedPaymentMethods`, `hasSavedPaymentMethods`, `canSavePaymentMethods`. |
| `POST` | `/payment-method` | Saves selected method (`SelectPaymentMethodDto`) on session → `CheckoutBasketDto` (`400` if invalid). |
| `POST` | `/pay` & `/{invoiceId}/pay` | Creates invoice from basket (`/pay`) or reuses unpaid invoice (`/{invoiceId}/pay`). Req (`InitiatePaymentDto`): `{ providerAlias, methodAlias, returnUrl, cancelUrl, savePaymentMethod }`. Res (`PaymentSessionResultDto`): `{ success, invoiceId, sessionId, integrationType, redirectUrl, clientToken, clientSecret, javaScriptSdkUrl, sdkConfiguration, adapterUrl, providerAlias, methodAlias, formFields }`. `400` includes `correlationId` & `unavailableItems`; `404` if invoice missing. |
| `POST` | `/payment-session/vault` | Changes "save payment method" on the payment session already on screen, so a typed card is kept (`UpdatePaymentSessionVaultDto`: `{ providerAlias, methodAlias, sessionId, savePaymentMethod }`) → `UpdatePaymentSessionVaultResultDto` (`success`, `errorMessage`, `savePaymentMethod` as applied — `false` for guests or when vaulting is off). `400` when the provider cannot update a session in place (only Stripe PaymentIntent sessions can): call `/pay` again for a new session instead. `429` above 30 req / 1 min / IP. |
| `POST` | `/process-payment` | `HostedFields`/tokenized completion (`ProcessPaymentDto`: `{ invoiceId, providerAlias, methodAlias, paymentMethodToken, formData, savePaymentMethod, setAsDefaultMethod }`) → `ProcessPaymentResultDto` (`success`, `invoiceId`, `paymentId`, `transactionId`, `redirectUrl`, `hasPostPurchaseOffers`, `paymentMethodSaved`). |
| `POST` | `/process-direct-payment` | `DirectForm` completion (e.g., PO; `ProcessDirectPaymentDto`: `{ invoiceId?, providerAlias, methodAlias, formData }`) → `ProcessPaymentResultDto`. |
| `POST` | `/process-saved-payment` | Member-only (`401`/`404`). `ProcessSavedPaymentMethodDto`: `{ invoiceId?, savedPaymentMethodId, idempotencyKey, confirmedPaymentIntentId? }` (omit `invoiceId` to auto-create/reuse unpaid invoice) → `ProcessPaymentResultDto`. If `status` is `"RequiresAction"`, complete the 3DS challenge using `actionRequired.clientSecret` (or `redirectUrl`) and resubmit with `confirmedPaymentIntentId`. |
| `POST` | `/complete-free-order` | Completes checkout when net balance due is `0` (100% discount, free items, or full gift-card coverage; **subscription baskets are rejected** because recurring billing requires a subscription payment provider). Optional `CompleteZeroTotalCheckoutDto` → `ProcessPaymentResultDto` (`400` if balance > 0 or basket contains subscriptions). |
| `GET` | `/return` & `/cancel` | Redirect callback (`PaymentReturnQueryDto`: `invoiceId`, `transactionId`, `sessionId`, `provider`) → `PaymentReturnResultDto` (`success`, `message`, `invoiceId`, `paymentId`, `redirectUrl`, `hasPostPurchaseOffers`). |
| `GET` | `/confirmation/{invoiceId}` | `OrderConfirmationDto` (display totals, `currencyDecimalPlaces`, inc-tax fields, shipping groups, instant digital `downloads`, `confirmationUpsells`). `Cache-Control: no-store`. Authorized via `Merchello.ConfirmationToken` **or** matching member (`403` if a different member is signed in, even with cookie). Deletes `MerchBasketId` only when matching `invoice.BasketId`. `200`/`403`/`404`. |
| `GET` | `/express-methods`, `/express-config` | Enabled express methods (`ExpressCheckoutMethodDto[]`) / SDK init config (`ExpressCheckoutConfigDto`). |
| `POST` | `/express/quote`, `/express`, `/express-payment-intent` | Quote shipping on wallet address change (`ExpressQuoteRequestDto` → `ExpressQuoteResponseDto`); process express checkout (`ExpressCheckoutResponseDto` incl. `hasPostPurchaseOffers`); create pre-confirmation intent (optional SPA `returnUrl`/`cancelUrl`). |
| `POST` | `/{providerAlias}/create-order`, `/{providerAlias}/capture-order`, `/paypal/patch-order`, `/worldpay/apple-pay-validate`, `/worldpay/3ds-return`, `/opayo/3ds-return` | Widget order create (`orderId` + `invoiceId`, optional `returnUrl`/`cancelUrl`) & capture (`invoiceId` optional, supports `idempotencyKey`, returns `hasPostPurchaseOffers`, `isPending`, `requiresAction`); session-bound server-side PayPal Express order amount/shipping patch; WorldPay Apple Pay mTLS merchant validation (allowlisted HTTPS Apple Pay hosts); 3DSv2 ACS iframe return relays for WorldPay and Opayo (`cres`). |
| `POST` | `/log` | Batched client logs (`CheckoutLogBatchDto`: `level`, `message` ≤500 chars, `category`, `errorCode`, `checkoutStep`, `url`, `sessionId`, `timestamp`, `userAgent`). Always returns `204 No Content`. |

---

## Post-Purchase Upsells (`/api/merchello/checkout/post-purchase`)

Requires valid `Merchello.ConfirmationToken` matching `invoiceId` (and matching member if signed in). **`POST /{invoiceId}/add` additionally requires an authenticated Umbraco member owning the invoice** (`403` for guests).

| Method | Route | Contract |
| --- | --- | --- |
| `GET` | `/{invoiceId}` | `PostPurchaseUpsellsDto` (`invoiceId`, `invoiceNumber`, `suggestions[]`, `savedPaymentMethod`, `timeRemainingSeconds`, `windowExpired`; `403`/`404`) |
| `POST` | `/{invoiceId}/preview` | Preview price/tax/shipping without charging (`{ productId, quantity, addons[] }` → `PostPurchasePreviewDto`; `403`/`404`) |
| `POST` | `/{invoiceId}/add` | Charge saved method (`{ productId, quantity, upsellRuleId, savedPaymentMethodId, idempotencyKey, addons[] }` → `PostPurchaseResultDto`; `400`/`403`). **Always pass a unique `idempotencyKey` per click.** |
| `POST` | `/{invoiceId}/skip` | Skip offers and immediately release fulfilment hold (`204 No Content`; `400`/`403`). |

---

## Rate Limits Summary

| Endpoint | Limit | Exceeded Status |
| --- | --- | --- |
| `POST /discount/apply` | 5 req / 1 min / basket | `429` (`ApplyDiscountResponseDto`) |
| `POST /gift-cards/check-balance`, `/gift-cards/apply` | 10 req / 1 min / IP (each) | `429` |
| `POST /sign-in` | 30 req / 5 min / IP & 10 req / 5 min / IP+email (+ Umbraco lockout) | `429` (`SignInResultDto`) |
| `POST /forgot-password` | 5 req / 15 min / IP | `200` (anti-enumeration) |
| `POST /validate-reset-token`, `/reset-password` | 10 req / 1 min / IP | `429` |
| `POST /address-lookup/suggestions` / `/resolve` | 30 / 20 req / 1 min / IP | `429` |
| `GET /recover/{token}`, `/validate`, `POST /recover/unsubscribe` | 10 req / 1 min / IP | `429` |
| `POST /pay`, `/{invoiceId}/pay` | 10 sessions / 1 min / invoice | `400` / error |
| `POST /log` | 20 req / 1 min / IP (≤25 entries, 32 KB) | `204` (silent) |

## Related Guides

- [Checkout Flow & Sessions](../checkout/checkout-flow.md) · [Checkout Steps](../checkout/checkout-steps.md) · [Express Checkout](../checkout/express-checkout.md) · [Storefront API](storefront-api.md) · [Rate Limiting](../advanced/rate-limiting.md)
