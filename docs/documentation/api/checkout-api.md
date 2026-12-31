---
description: Complete Merchello Checkout API walkthrough and endpoint reference covering cookies, headless sequencing, addresses, shipping, discounts, gift cards, accounts, payments, express checkout, and post-purchase upsells.
---

# Checkout API Reference

End-to-end JSON API for custom and headless checkouts: state snapshots, basket totals, addresses, address lookup, shipping groups, discounts, gift cards, member accounts, abandoned recovery, draft-order checkout, payments, express checkout, client logging, and post-purchase upsells.

**Base URL:** `/api/merchello/checkout` · **Auth:** Anonymous unless noted.

!!! warning "Money & multi-currency invariant"
    Never compute totals, tax, discounts, or FX client-side. Basket amounts stay in **store currency**; render DTO `display*` / `formattedDisplay*` fields and let the server compute the authoritative invoice charge.

!!! note "CSRF protection (`StorefrontCsrfValidator`) on 11 checkout endpoints"
    Because member authentication and checkout confirmation rely on cookies, the following **11** mutating endpoints under `/api/merchello/checkout` enforce `StorefrontCsrfValidator` and return **`403 Forbidden`** unless the caller sends `X-Requested-With: XMLHttpRequest` (or `fetch`) or `X-Merchello-Csrf: 1` from a trusted `Origin`/`Referer` (the API host, the store's **Website URL** origin, or an origin allowed by your CORS policy with `.AllowCredentials()`):

    - `POST /sign-out`
    - `POST /gift-cards/apply-store-credit` and `DELETE /gift-cards/store-credit`
    - `POST /process-saved-payment`
    - `POST /complete-free-order`
    - `POST /payment-session/check`
    - `POST /payment-session/start`
    - `POST /payment-session/hold/release`
    - `POST /payment-session/vault`
    - `POST /post-purchase/{invoiceId}/preview`, `POST /post-purchase/{invoiceId}/add`, and `POST /post-purchase/{invoiceId}/skip`

    Merchello's built-in checkout app and adapters attach this header automatically; custom/headless frontends must include it on those routes.

## Cookies, Credentials & Headless Flow

Send `Content-Type: application/json` on `POST` calls and `credentials: "include"` (`withCredentials: true`) on every request:

- **Cookies:** `MerchBasketId` (`HttpOnly`, guest basket, merged on sign-in), `MerchOwnBasketId` (`HttpOnly`, the guest's own basket while they pay a draft order or the checkout of an AI agent), `MerchAgentCheckout` (`HttpOnly`, the open checkout of an AI agent), `Merchello.SetAsideBaskets` (`HttpOnly`, the guest's other baskets after a recovery link), ASP.NET Core session cookie (`CheckoutSession`: shipping selections, 30-min server-quoted rates, applied gift cards, active `InvoiceId`), `Merchello.ShippingCountry` / `ShippingRegion` / `Currency`, `Merchello.ConfirmationToken` (`HttpOnly`, `SameSite=Strict`, Data Protection-signed receipt/post-purchase token).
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
| `GET` | `/basket` | `CheckoutBasketDto`: `id`, `isEmpty`, `lineItems[]`, store totals (`subTotal`, `discount`, `adjustedSubTotal`, `tax`, `shipping`, `total`, `currency`, `currencySymbol`), display totals (`displayTotal`, `formattedDisplayTotal`, `displayCurrencyCode`, `displayCurrencySymbol`, `exchangeRate`, `displayPricesIncTax`), `billingAddress`, `shippingAddress`, `appliedDiscounts[]`, `errors[]`. `formattedChangedQuoteTax` is only set for a [quote](../orders/draft-orders-and-quotes.md) that goes to another country or region than quoted: the new tax, to tell the buyer about before they pay. |
| `GET` | `/shipping/countries`, `/shipping/regions/{countryCode}` | `CountryDto[]` (`code`, `name`) / `RegionDto[]` (`countryCode`, `regionCode`, `name`) filtered by warehouse service regions. |
| `GET` | `/billing/countries`, `/billing/regions/{countryCode}` | Unrestricted `CountryDto[]` / `RegionDto[]`. |
| `GET` | `/saved-addresses` | `CustomerAddressDto[]` for signed-in member's customer (empty array for guests). |
| `POST` | `/addresses` | `SaveAddressesRequestDto`: `{ email, billingAddress, shippingAddress, shippingSameAsBilling, acceptsMarketing, hasExplicitMarketingPreference?, isPartial?, isLocalPickup?, password? }` (`password` creates/links Umbraco member; `isLocalPickup` skips shopper shipping address requirements in Click & Collect pickup mode and auto-activates when the session is already in pickup mode; `isPartial` is used by `/capture-address`; `hasExplicitMarketingPreference: false` says that the shopper did not touch the marketing box, so a subscription stays as it is, and without it `acceptsMarketing` counts as their choice). Address fields: `name`, `company`, `addressOne`, `addressTwo`, `townCity`, `countyState`, `regionCode`, `postalCode`, `country`, `countryCode`, `phone` (required: `name`, `addressOne`, `townCity`, `countryCode`, `postalCode` unless destination is a postal-code-optional country such as `HK`/`IE`/`AE`, `regionCode`/`countyState` when the country defines regions, + billing `phone` if `BillingPhoneRequired`). `200` `{ success, message, basket, warnings }`; `400` `{ success: false, message, errors }`; `429` above `60/min/IP`. *(Digital & subscription items require member auth; see [Checkout Flow](../checkout/checkout-flow.md).)* |
| `POST` | `/notes` | `SaveOrderNotesRequestDto`: `{ customerNote?, deliveryInstructions?, isGift, giftMessage? }`. Persists shopper notes and gift options on the active basket. Returns `200` `{ success, customerNote, deliveryInstructions, isGift, giftMessage }`, `400` if basket is empty/invalid, `429` above `60/min/IP`. |
| `GET` | `/address-lookup/config` | `AddressLookupClientConfigDto` (`isEnabled`, `providerAlias`, `providerName`, `supportedCountries`, `minQueryLength`, `maxSuggestions`). |
| `POST` | `/address-lookup/suggestions` | Req: `{ query, countryCode, limit, sessionId }` → `{ success, errorMessage, suggestions: [{ id, label, description }] }`. |
| `POST` | `/address-lookup/resolve` | Req: `{ id, countryCode, sessionId }` → `{ success, errorMessage, address: { company, addressOne, addressTwo, townCity, countyState, regionCode, postalCode, country, countryCode } }`. |

---

## Initialization & Shipping

| Method | Route | Contract & Notes |
| --- | --- | --- |
| `POST` | `/initialize` | Sets country/state, syncs currency, groups by warehouse, restores `previousShippingSelections`, optionally auto-selects shipping. Req (`InitializeCheckoutRequestDto`): `{ countryCode, stateCode?, autoSelectShipping, email?, previousShippingSelections? }`. Res (`InitializeCheckoutResponseDto`): `{ success, basket, shippingGroups: [{ groupId, groupName, warehouseId, lineItems, shippingOptions: [{ id, selectionKey, name, cost, formattedCost, providerKey, serviceCode, isFallbackRate }], selectedShippingOptionId, hasFallbackRates }], combinedShippingTotal, formattedCombinedShippingTotal, shippingAutoSelected, currencyDecimalPlaces, fulfillmentMode, hasPickupLocations, selectedPickupWarehouseId, pickupLocations }`. `400` missing country/empty basket; `422` unshippable (`basket.errors`); `429` above `60/min/IP`. |
| `POST` | `/fulfillment-mode` | Switches checkout between parcel shipping (`"ship"`) and Click & Collect local pickup (`"pickup"`). Req (`SetFulfillmentModeRequestDto`): `{ fulfillmentMode: "ship" \| "pickup", pickupWarehouseId?: Guid }`. Syncs shipping-country cookie to the pickup warehouse jurisdiction or restored shipping address and recalculates tax/shipping. Returns `InitializeCheckoutResponseDto` (`400` if basket empty or draft-locked; `422` if unshippable/invalid pickup location; `429` above `60/min/IP`). |
| `GET` | `/shipping-groups` | `SelectShippingResponseDto` (`success`, `basket`, `shippingGroups`; `400` no basket, `422` grouping failure, `429` above `60/min/IP`). |
| `POST` | `/shipping` | `SelectShippingRequestDto`: `{ selections: { [groupId]: "so:{guid}" \| "dyn:{provider}:{serviceCode}" }, deliveryDates?: { [groupId]: "YYYY-MM-DD" } }`. Validates requested delivery dates against UTC `minDeliveryDate`/`maxDeliveryDate`/`NextDayCutOffTime` and allowed weekdays. Returns `200` updated `basket` & `shippingGroups`, `400` no basket, `422` invalid/missing selection or delivery date, `429` above `60/min/IP`. |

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
| `POST` | `/discount/apply` | Req: `{ code }` → `ApplyDiscountResponseDto` (`success`, `message`, `basket`, `discountDelta` = display-currency change for analytics). `400` invalid/expired/unmet; `429` above `15/min/IP` or `5/min/basket`. |
| `POST` | `/promo-code/apply` | Unified single-input promo endpoint accepting either a promotional discount code or a gift card code (with optional `pin`), respecting `HideGiftCardInputWhenUnused` and draft-locked baskets. Req (`ApplyPromoCodeRequestDto`): `{ code, pin? }` → `ApplyPromoCodeResponseDto` (`success`, `appliedType` [`"discount"` \| `"giftCard"`], `message`, `basket`, `discountDelta`, `giftCardResult`, `warnings`). `429` above `15/min/IP` (plus `5/min/basket` for discounts or `10/min/IP` for gift cards). |
| `DELETE` | `/discount/{discountId}` | Removes promotional discount `discountId` (Guid) → `ApplyDiscountResponseDto` (`400` on error). |
| `GET` | `/gift-cards` | Applied split-tender gift cards and authenticated member `availableStoreCredit` (`GiftCardCheckoutResultDto`: `success`, `appliedGiftCards[]`, `giftCardTotal`, `formattedGiftCardTotal`, `remainingBalanceDue`, `formattedRemainingBalanceDue`, `isFullyCoveredByGiftCards`, `availableStoreCredit`). Auto-prunes cards on currency change or member sign-out/switch. |
| `POST` | `/gift-cards/check-balance` | Req (`CheckGiftCardBalanceDto`): `{ code, pin? }` → `CheckGiftCardBalanceResultDto` (`isValid`, `maskedCode`, `currentBalance`, `currencyCode`, `expirationDate`, `errorMessage`). |
| `POST` | `/gift-cards/apply` | Req (`ApplyGiftCardDto`): `{ code, pin?, amount? }` → `GiftCardCheckoutResultDto` (`400` if empty basket, invalid, or buying gift cards with a gift card). If `isFullyCoveredByGiftCards`, finish via `POST /complete-free-order`. |
| `POST` | `/gift-cards/apply-store-credit` | Member-only (`401` if guest, `403` without `StorefrontCsrfValidator` header/origin). 1-click FIFO application of the signed-in customer's active PIN-free `GiftCardType.StoreCredit` balance without exposing raw codes. Optional req (`ApplyStoreCreditDto`): `{ amount? }` → `GiftCardCheckoutResultDto` (`400` if empty basket, buying gift cards, or no store credit in checkout currency; `429` above `10/min/IP`). |
| `DELETE` | `/gift-cards/store-credit` | Removes all account-applied store credit cards from the checkout session in 1 click (`403` without `StorefrontCsrfValidator` header/origin) → `GiftCardCheckoutResultDto`. |
| `DELETE` | `/gift-cards/{giftCardId}` | Removes applied gift card `giftCardId` (Guid) → `GiftCardCheckoutResultDto`. |
| `GET` | `/terms/{key}` | Accepts letters, digits, hyphens, and underscores (must include at least one letter). Resolves Store Settings → **Policies & Legal** rich text first for `terms`, `privacy`, `refund` / `refundpolicy` / `returnpolicy` / `returns`, and `shipping` / `shippingpolicy`; if unconfigured or for other keys, converts to PascalCase and resolves `~/Views/Checkout/{ViewName}.cshtml` then `~/App_Plugins/Merchello/Views/Checkout/{ViewName}.cshtml` (internal checkout flow views blocked). Res: `{ success, html }` or `{ success: false, message }`. |

---

## Member Accounts, Recovery & Draft Orders

| Method | Route | Request | Behavior / Response |
| --- | --- | --- | --- |
| `POST` | `/check-email` | `{ email }` | Always `200` `{ hasExistingAccount: false }` (anti-enumeration) |
| `POST` | `/credit-check` | `{ email }` | PO credit limit → `{ hasCreditLimit, creditLimitExceeded }` (both `false` if anonymous, if email ≠ member, or if the member has not [confirmed the address](../storefront/drop-in-widgets.md#orders-placed-without-signing-in)) |
| `POST` | `/validate-password` | `{ password }` | Umbraco password policy → `{ isValid, errors[] }` |
| `POST` | `/sign-in` | `{ email, password, areDetailsTypedHere? }` | Signs in member, links customer, merges guest basket → `SignInResultDto`. Send `areDetailsTypedHere: true` when the shopper typed the address on this page: it then stays, whatever email address they gave before. When `areDetailsRemoved` is `true` in the answer, the basket had details of somebody else: clear your form |
| `POST` | `/sign-out` | — *(requires `StorefrontCsrfValidator` header/origin)* | Signs out member, prunes account store credit, clears `Merchello.ConfirmationToken` → `{ success: true }` (`403` on CSRF failure) |
| `POST` | `/forgot-password` | `{ email, resetBaseUrl? }` | Always `200` (anti-enumeration) |
| `POST` | `/validate-reset-token` | `{ email, token }` | `{ isValid, errorMessage }` |
| `POST` | `/reset-password` | `{ email, token, newPassword }` | Completes reset (`400` if empty) → `ResetPasswordResultDto` |
| `POST` | `/capture-email` / `/capture-address` | `{ email }` / `SaveAddressesRequestDto` | Early abandoned-cart capture (`capture-address` saves `isPartial: true` without recalculation) |
| `POST` | `/recover/{token}` | — | Restores basket, keeps the items the visitor already had (in a separate basket, with a warning, while one of the two is being paid), sets `MerchBasketId`, checks stock/shipping → `{ success, message, basket, hasUnavailableItems, unavailableItems, warnings }` (`403` without the CSRF header, `404`/`503`). Fails with a message for a quote that was cancelled, expired or paid |
| `GET` | `/recover/{token}` | — | **Obsolete, use `POST`.** Still restores and answers like the `POST` for a script or server of your shop. A page visit, picture, frame, prefetch or link preview changes nothing and is redirected to `/checkout/recover/{token}` (`403` for a script of an origin that is not trusted, unless it sends the CSRF header; `404`/`503`) |
| `GET` | `/recover/{token}/validate` | — | Validates without restoring → `{ valid, basketTotal, formattedTotal, itemCount, customerEmail }`. `valid` is `false` for a quote that was cancelled, expired or paid |
| `POST` | `/recover/unsubscribe` | `RecoveryUnsubscribeRequestDto` | Unsubscribes customer from recovery emails using signed token |
| `GET` / `POST` | `/draft/{token}`, `/draft/{token}/start` | — | Preview draft-order quote / hydrate basket & session to start checkout. `410` with `{ error, errorKey }` while an earlier payment is being confirmed, for example `checkout.paymentInFlight`. In a browser that did not make that payment: `410` with only `error`, until the payment is settled (`DraftOrderCheckoutController`; hosted page `GET /checkout/draft/{token}`) |

---

## Payments, Express Checkout & Confirmation

!!! note "Charge the total that your page shows"
    Send `orderTotalShown` (`basket.displayTotal`, before gift cards) and `orderCurrencyShown` (`basket.displayCurrencyCode`) with `/pay`, `/process-direct-payment`, `/process-saved-payment`, `/{providerAlias}/create-order` and `/payment-session/check`. The order can cost something else than the page shows, for example when the shop raised a delivery price more than 30 minutes after the shopper chose it. The payment is then refused before anything is charged: `400` (`create-order`: `200` with `success: false`) with `errorMessageKey: "checkout.totalChangedPayAgain"`, `orderTotal`, `orderCurrency` and `formattedTotal`. `/payment-session/check` answers `isCurrent: false`. Get `/state`, show the new total, and let the shopper pay again with it. If the basket's total is still not `orderTotal`, show and send `orderTotal`. Both fields are optional: without `orderTotalShown` nothing is compared.

!!! note "A quote whose total changed"
    `/pay`, `/process-direct-payment`, `/process-saved-payment` and `/complete-free-order` answer `400` with `errorMessageKey: "checkout.totalChangedPayAgain"` when the total of a [quote](../orders/draft-orders-and-quotes.md) is not the one this session was shown last, or when the session ended and nobody knows what was shown. Nothing was charged. Get `/state`, show the new total, and let the buyer pay again. Send `quoteTotalShown` (optional) with the first three: the `basket.quoteTotal` that your page shows. The quote is then only paid when its total is still that one, also when another tab of the same browser saw a newer total. `/express` answers `200` with `success: false`, the same `errorMessageKey`, and `formattedTotal` for the address in the wallet.

| Method | Route | Contract & Notes |
| --- | --- | --- |
| `GET` | `/payment-methods` | `PaymentMethodDto[]` (`providerAlias`, `methodAlias`, `displayName`, `iconHtml`, `checkoutIconHtml`, `integrationType` [`0` Redirect, `10` HostedFields, `20` Widget, `30` DirectForm], `requiresInvoiceBeforeSession`, `supportsVaulting`, `isExpressCheckout`, `methodType`). *(Stripe exposes `cards-elements`, `cards-hosted`, and `cards` — always pass the returned `methodAlias`.)* |
| `GET` | `/payment-options` | `CheckoutPaymentOptionsDto`: `providers`, `savedPaymentMethods`, `hasSavedPaymentMethods`, `canSavePaymentMethods`. |
| `POST` | `/payment-method` | Saves selected method (`SelectPaymentMethodDto`) on session → `CheckoutBasketDto` (`400` if invalid). |
| `POST` | `/pay` & `/{invoiceId}/pay` | Creates invoice from basket (`/pay`) or reuses unpaid invoice (`/{invoiceId}/pay`). Req (`InitiatePaymentDto`): `{ providerAlias, methodAlias, returnUrl, cancelUrl, savePaymentMethod, orderTotalShown, orderCurrencyShown }`. Res (`PaymentSessionResultDto`): `{ success, invoiceId, sessionId, integrationType, redirectUrl, clientToken, clientSecret, javaScriptSdkUrl, sdkConfiguration, adapterUrl, providerAlias, methodAlias, formFields }`. `400` includes `correlationId` & `unavailableItems`; `404` if invoice missing. |
| `POST` | `/payment-session/check` | Checks that the payment session on screen still matches the basket, addresses, delivery, discounts and total. Call it just before you confirm the payment. Req (`CheckPaymentSessionDto`): `{ invoiceId, sessionId, providerAlias, methodAlias, orderTotalShown, orderCurrencyShown }` → `CheckPaymentSessionResultDto` (`isCurrent`, `errorMessage`, `errorMessageKey`). When `isCurrent` is `false`, don't confirm: call `/pay` again and show the new total. When `errorMessage` is set, show it and don't charge this basket. `errorMessageKey` is its key in the checkout translations, if it has one. A session from `/pay` has `supportsSessionCheck: true` when this endpoint is available. `429` above 30 req / 1 min / IP. |
| `POST` | `/payment-session/start` | Only for the checkout of an [AI agent](../ucp/ucp-overview.md#steps-for-the-buyer-requires_escalation) (`isAgentCheckout: true` in `GET /state`). Call it when the buyer presses Pay, before `/pay`: from then on the agent cannot pay, and a signed-in buyer gets their own prices and tax → `StartCheckoutPaymentResultDto` (`success`, `isTotalChanged`, `errorMessage`, `errorMessageKey`). When `isTotalChanged` is `true`, read the basket again and show the new total before you go on. A client that doesn't call it gets the same answer with `400` once from the call that would charge, and nothing is charged. `success` is `false` while the agent is paying: show `errorMessage` and don't charge. `429` above 30 req / 1 min / IP. |
| `GET` | `/payment-session/hold?invoiceId=` | Tells whether an earlier payment stops this basket from being paid → `PaymentHoldDto` (`isHeld`, `message`, `messageKey`, `canPayAnotherWay`, `openPaymentKeys`). Call it when a payment is refused. `canPayAnotherWay` becomes `true` 15 minutes after a payment that was never confirmed. It stays `false` when staff must settle that payment first (`messageKey: "checkout.paymentNeedsCheck"`). `openPaymentKeys` lists the idempotency keys you must still use for a retry: forget all others. It is `null` when the server can't tell. Add `invoiceId` when you pay with `/{invoiceId}/pay`. |
| `POST` | `/payment-session/hold/release?invoiceId=` | Lets the shopper pay another way → `PaymentHoldDto`. Call it only when `canPayAnotherWay` is `true` and the shopper has accepted that both payments could go through. Forget the keys that are not in `openPaymentKeys`, then call `/pay` again. The store gets a note on the invoice. `429` above 30 req / 1 min / IP. |
| `POST` | `/payment-session/vault` | Changes "save payment method" on the payment session already on screen, so a typed card is kept (`UpdatePaymentSessionVaultDto`: `{ providerAlias, methodAlias, sessionId, savePaymentMethod }`) → `UpdatePaymentSessionVaultResultDto` (`success`, `errorMessage`, `savePaymentMethod` as applied — `false` for guests or when vaulting is off). `400` when the provider cannot update a session in place (only Stripe PaymentIntent sessions can): call `/pay` again for a new session instead. `429` above 30 req / 1 min / IP. |
| `POST` | `/process-payment` | `HostedFields`/tokenized completion (`ProcessPaymentDto`: `{ invoiceId, providerAlias, methodAlias, paymentMethodToken, formData, savePaymentMethod, setAsDefaultMethod }`) → `ProcessPaymentResultDto` (`success`, `invoiceId`, `paymentId`, `transactionId`, `redirectUrl`, `hasPostPurchaseOffers`, `paymentMethodSaved`). |
| `POST` | `/process-direct-payment` | `DirectForm` completion (e.g., PO; `ProcessDirectPaymentDto`: `{ invoiceId?, providerAlias, methodAlias, formData }`) → `ProcessPaymentResultDto`. |
| `POST` | `/process-saved-payment` | Member-only (`401`/`404`). `ProcessSavedPaymentMethodDto`: `{ invoiceId?, savedPaymentMethodId, idempotencyKey, confirmedPaymentIntentId? }` (omit `invoiceId` to auto-create/reuse unpaid invoice) → `ProcessPaymentResultDto`. If `status` is `"RequiresAction"`, complete the 3DS challenge using `actionRequired.clientSecret` (or `redirectUrl`) and resubmit with `confirmedPaymentIntentId`. If `status` is `"pending"`, send the shopper to `redirectUrl`, which waits for the bank. |
| `POST` | `/complete-free-order` | Completes checkout when net balance due is `0` (100% discount, free items, or full gift-card coverage; **subscription baskets are rejected** because recurring billing requires a subscription payment provider). Optional `CompleteZeroTotalCheckoutDto` → `ProcessPaymentResultDto` (`400` if balance > 0 or basket contains subscriptions). |
| `GET` | `/return` & `/cancel` | Redirect callback (`PaymentReturnQueryDto`: `invoiceId`, `transactionId`, `sessionId`, `provider`, `source`) → `PaymentReturnResultDto` (`success`, `message`, `invoiceId`, `paymentId`, `redirectUrl`, `hasPostPurchaseOffers`, `isUnknownVisitor`). When `isUnknownVisitor` is `true`, this browser could not be matched with the order, for example after a payment link. The payment may have gone through: show a neutral text, stop polling and do not offer to pay again. |
| `GET` | `/confirmation/{invoiceId}` | `OrderConfirmationDto` (display totals, `currencyDecimalPlaces`, inc-tax fields, shipping groups, instant digital `downloads`, `confirmationUpsells`, every payment in `payments`, what is still due in `amountDue`, and `purchaseOrder`). `Cache-Control: no-store`. Authorized via `Merchello.ConfirmationToken` **or** matching member (`403` if a different member is signed in, even with cookie). Deletes `MerchBasketId` only when matching `invoice.BasketId`. `200`/`403`/`404`. |
| `GET` | `/order-status/{token}` | Persistent HMAC-signed guest order-status receipt (`OrderStatusViewDto`) for headless storefronts — works after the 24-hour confirmation cookie expires without requiring a member session. Sets `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. `200`/`404`/`429` (`60/min/IP`). |
| `POST` | `/order-lookup` | Guest order lookup by order number and email (`OrderLookupRequestDto`: `{ orderNumber, email }` → `OrderLookupResponseDto`: `{ found, orderStatusUrl, order, message }`). Returns identical non-found responses for unknown orders and mismatched emails (no existence oracle). Sets `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. `200`/`400`/`429` (`15/15min/IP` & `5/15min/IP+order`). |
| `GET` | `/express-methods`, `/express-config` | Enabled express methods (`ExpressCheckoutMethodDto[]`) / SDK init config (`ExpressCheckoutConfigDto`). |
| `POST` | `/express/quote`, `/express`, `/express-payment-intent` | Quote shipping on wallet address change (`ExpressQuoteRequestDto` → `ExpressQuoteResponseDto`); process express checkout (send `approvedTotal` + `approvedCurrency`; `ExpressCheckoutResponseDto` incl. `hasPostPurchaseOffers`); create the payment for a wallet that charges in the browser (with `customerData` the order is made first and `invoiceId` returned). See [Express Checkout](../checkout/express-checkout.md). |
| `POST` | `/{providerAlias}/create-order`, `/{providerAlias}/capture-order`, `/paypal/patch-order`, `/worldpay/apple-pay-validate` | Widget order create (`orderId` + `invoiceId`, optional `returnUrl`/`cancelUrl`) & capture (`invoiceId` optional, supports `idempotencyKey`, returns `hasPostPurchaseOffers`, `isPending`, `requiresAction`); session-bound server-side PayPal Express order amount/shipping patch; WorldPay Apple Pay mTLS merchant validation (allowlisted HTTPS Apple Pay hosts). |
| `GET` / `POST` | `/worldpay/3ds-return`, `/opayo/3ds-return` | Internal 3DSv2 ACS iframe HTML return relays (`[ApiExplorerSettings(IgnoreApi = true)]`, `Produces("text/html")`) that accept ACS `GET` or `POST` callbacks (`cres`/`cRes`) and `postMessage` completion to same-origin and configured `Store.WebsiteUrl` origins. |
| `POST` | `/log` | Batched client logs (`CheckoutLogBatchDto`: `level`, `message` ≤500 chars, `category`, `errorCode`, `checkoutStep`, `url`, `sessionId`, `timestamp`, `userAgent`). Always returns `204 No Content`. |

!!! warning "Handle the `unconfirmed` status separately from a decline"
    `/process-payment`, `/process-direct-payment`, `/process-saved-payment`, and `/{providerAlias}/capture-order` return `success: false` with `status: "unconfirmed"` when the gateway never confirmed the outcome (`/express` returns `errorCode: "PAYMENT_UNCONFIRMED"`). The customer may have been charged, so show `errorMessage` and don't retry automatically. Treat a `500`, a timeout and a lost connection the same way. When the shopper chooses to pay again for the same order, send the **same** `idempotencyKey`: Merchello and the gateway then find the first payment. Use a new key only when `isPaymentAttemptOver` is `true`, when `openPaymentKeys` no longer lists the old one, or when the order changed. An error message alone is not enough: after an unclear answer, a retry can fail for another reason, such as too many requests. `status: "notCharged"` means this request charged nothing, but an earlier one may have: keep the key. See [Unconfirmed payments](../payments/payment-system-overview.md#unconfirmed-payments).

---

## Post-Purchase Upsells (`/api/merchello/checkout/post-purchase`)

Requires valid `Merchello.ConfirmationToken` matching `invoiceId` (and matching member if signed in). **`POST /{invoiceId}/add` additionally requires an authenticated Umbraco member owning the invoice** (`403` for guests).

| Method | Route | Contract |
| --- | --- | --- |
| `GET` | `/{invoiceId}` | `PostPurchaseUpsellsDto` (`invoiceId`, `invoiceNumber`, `suggestions[]`, `savedPaymentMethod`, `timeRemainingSeconds`, `windowExpired`; `403`/`404`) |
| `POST` | `/{invoiceId}/preview` | Preview price/tax/shipping without charging (`{ productId, quantity, addons[] }` → `PostPurchasePreviewDto`; `403`/`404`). `isAvailable: false` with `canRetry: true` means the tax can't be worked out right now, because the tax provider doesn't answer: show `unavailableReason` and let the shopper try the preview again. `/add` charges nothing until then. |
| `POST` | `/{invoiceId}/add` | Charge saved method (`{ productId, quantity, upsellRuleId, savedPaymentMethodId, idempotencyKey, addons[], shownTotal }` → `PostPurchaseResultDto`; `400`/`403`). Send the preview's `total` as `shownTotal`: when the item costs more by now, nothing is charged and `400` tells the shopper. Then preview again and show the new total. `409` with `isPending: true` means the payment is still processing: show `errorMessage`, don't retry, and stop offering items ([details](../upsells/upsells-overview.md#payments-that-are-still-processing)). **Always pass a unique `idempotencyKey` per click.** |
| `POST` | `/{invoiceId}/skip` | Skip offers and immediately release the post-purchase hold; other holds on the order stay (`204 No Content`; `400`/`403`). |

---

## Rate Limits Summary

| Endpoint | Limit | Exceeded Status |
| --- | --- | --- |
| `POST /addresses`, `/initialize`, `/fulfillment-mode`, `/shipping`, `/notes`, `GET /shipping-groups` | 60 req / 1 min / IP per bucket (`checkout-flow:{bucket}:{ip}`) | `429` |
| `POST /discount/apply`, `/promo-code/apply` | 15 req / 1 min / IP (`discount-code-ip:{ip}`) & 5 req / 1 min / basket (plus `10/min/IP` gift-card bucket on `/promo-code/apply` fallback) | `429` |
| `POST /gift-cards/check-balance`, `/gift-cards/apply`, `/gift-cards/apply-store-credit` | 10 req / 1 min / IP (shared `giftcard:{ip}` bucket) | `429` |
| `GET /order-status/{token}` | 60 req / 1 min / IP (`order-status:{ip}`) | `429` |
| `POST /order-lookup` | 15 req / 15 min / IP & 5 req / 15 min / IP+order | `429` (`OrderLookupResponseDto`) |
| `POST /sign-in` | 30 req / 5 min / IP & 10 req / 5 min / IP+email (+ Umbraco lockout) | `429` (`SignInResultDto`) |
| `POST /forgot-password` | 5 req / 15 min / IP | `200` (anti-enumeration) |
| `POST /validate-reset-token`, `/reset-password` | 10 req / 1 min / IP | `429` |
| `POST /capture-email`, `/capture-address` | 30 req / 1 min / IP (`checkout-capture:{ip}`) | `429` |
| `POST /address-lookup/suggestions` / `/resolve` | 30 / 20 req / 1 min / IP | `429` |
| `POST /recover/{token}`, `GET /recover/{token}`, `/validate`, `POST /recover/unsubscribe` | 10 req / 1 min / IP | `429` |
| `GET /draft/{token}`, `POST /draft/{token}/start` | 20 req / 1 min / IP per bucket (`draft-link:{bucket}:{ip}`) | `429` |
| `POST /pay`, `/{invoiceId}/pay`, `/process-*`, `/complete-free-order`, `/payment-method`, `/payment-session/check`, `/payment-session/start`, `/payment-session/hold/release`, `/payment-session/vault`, `/express*`, `GET /express-config`, `/{providerAlias}/create-order`, `/{providerAlias}/capture-order`, `/worldpay/apple-pay-validate`, `/paypal/patch-order` | 30 req / 1 min / IP per bucket (`checkout-pay:{bucket}:{ip}`); `/pay` & `/{invoiceId}/pay` also enforce 10 sessions / 1 min / invoice | `429` (`400` on per-invoice cap) |
| `GET /post-purchase/{invoiceId}`, `POST /preview`, `/add`, `/skip` | Dual IP + per-invoice limits per 1 min: `get` 60/IP & 30/invoice, `preview` 60/IP & 20/invoice, `add` & `skip` 30/IP & 10/invoice | `429` |
| `POST /log` | 20 req / 1 min / IP (≤25 entries, 32 KB) | `204` (silent) |

## Related Guides

- [Checkout Flow & Sessions](../checkout/checkout-flow.md) · [Checkout Steps](../checkout/checkout-steps.md) · [Express Checkout](../checkout/express-checkout.md) · [Storefront API](storefront-api.md) · [Rate Limiting](../advanced/rate-limiting.md)
