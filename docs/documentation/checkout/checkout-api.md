---
description: Step-by-step client integration guide for Merchello's Checkout API — covering initialization, addresses, shipping selection, discounts, authentication, payment flows, cookies, and rate limits.
---

# Checkout API Walkthrough

Use this guide when building a custom or headless checkout on top of Merchello's public JSON API at `/api/merchello/checkout`.

!!! info "Looking for full JSON schemas?"
    This walkthrough explains **how the endpoints fit together in order**, along with cookies, headers, and rate limits. For every endpoint's complete request and response payloads, see the [Checkout API Reference](../api/checkout-api.md).

!!! warning "Money & multi-currency invariant"
    Never compute totals, tax, discounts, or currency conversions in your frontend. Basket amounts always stay in **store currency**; render DTO-provided `display*` / `formattedDisplay*` fields in your UI and let the server calculate the authoritative invoice charge.

## Prerequisites: Cookies, Credentials & Headers

Merchello's checkout API is anonymous by default and relies on HTTP cookies + ASP.NET Core session state:

- **Headers:** Send `Content-Type: application/json` on `POST` requests.
- **Cookies sent automatically (same-origin) or via `credentials: 'include'` (cross-origin SPA):**
  - `MerchBasketId` (`HttpOnly`) — identifies the shopper's basket.
  - ASP.NET Core session cookie — holds `CheckoutSession` (shipping selections, server-quoted rates, active `InvoiceId`).
  - `Merchello.ShippingCountry` / `Merchello.ShippingRegion` / `Merchello.Currency` — storefront location and display currency preferences.
  - `Merchello.ConfirmationToken` (`HttpOnly`, `SameSite=Strict` by default) — Data Protection-signed token issued after payment to authorize confirmation and post-purchase endpoints.
  - For split-origin SPAs (frontend and Umbraco on different origins), configure `"Merchello:Cookies": { "SameSite": "None" }` in `appsettings.json` — Merchello automatically enforces `Secure = true` and aligns ASP.NET Core `SessionOptions.Cookie`. See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md).

## Step-by-Step Client Flow

### Step 1: Hydrate State & Initialize Checkout

Start by fetching the canonical snapshot or initializing shipping for the shopper's destination:

- **`GET /api/merchello/checkout/state`** — single-call snapshot (`CheckoutStateDto`) returning the basket, shipping groups, addresses, payment options, saved methods, express config, address lookup config, and checkout upsells.
- **`POST /api/merchello/checkout/initialize`** — updates shipping country/region/postal code, syncs display currency, groups items by warehouse, restores `previousShippingSelections`, and optionally auto-selects shipping (`autoSelectShipping: true`):

```javascript
const init = await fetch('/api/merchello/checkout/initialize', {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
        countryCode: 'GB',
        stateCode: null,
        autoSelectShipping: true
    })
}).then(r => r.json());
// HTTP 422 if items cannot ship to this destination (inspect init.basket.errors)
```

Need country/region dropdowns? Call `GET /shipping/countries` & `/shipping/regions/{countryCode}` (filtered to warehouse service regions) and `GET /billing/countries` & `/billing/regions/{countryCode}` (all countries).

---

### Step 2: Capture & Save Contact + Addresses

- **Early abandoned-cart capture (optional):** Call `POST /capture-email` on email blur and `POST /capture-address` for partial auto-saves without recalculating totals.
- **Address autocomplete (optional):** Check `GET /address-lookup/config`, then call `POST /address-lookup/suggestions` and `POST /address-lookup/resolve`.
- **Full save:** Call `POST /addresses` with `billingAddress`, `shippingAddress` (or `shippingSameAsBilling: true`), `email`, `acceptsMarketing`, and optional `password` (to register/link an Umbraco member inline). Validation failures return `400` with field-keyed `errors`.

*(Digital products require an authenticated member — see [Checkout Authentication](./checkout-authentication.md) for `/sign-in`, `/validate-password`, `/forgot-password`, and `/reset-password`.)*

---

### Step 3: Display & Save Shipping Selections

Each group returned in `shippingGroups` needs one selection key in `POST /shipping`:

- Flat-rate option: `so:{shippingOptionGuid}`
- Dynamic live carrier option: `dyn:{providerKey}:{serviceCode}` (e.g., `dyn:fedex:FEDEX_GROUND`)

```javascript
const shipping = await fetch('/api/merchello/checkout/shipping', {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
        selections: { [groupId]: selectedOption.selectionKey },
        deliveryDates: null
    })
}).then(r => r.json());
```

Server-stored quotes in `CheckoutSession` are authoritative (`Math.Min(liveCost, quotedCost)` within the 30-minute quote window). Missing or invalid selections return `422 Unprocessable Entity`. See [Checkout Shipping Selection](./checkout-shipping.md).

---

### Step 4: Apply or Remove Promo Codes (Optional)

- **`POST /discount/apply`** with `{ "code": "SAVE10" }` — validates the code, recalculates totals + automatic discounts, and returns `{ success, message, basket, discountDelta }`. Returns `400` for invalid/unmet codes or **`429 Too Many Requests`** after 5 attempts/min per basket.
- **`DELETE /discount/{discountId}`** — removes a promotional discount and recalculates.

---

### Step 5: Discover Payment Options & Pay

Fetch available methods via `GET /payment-options` (returns standard methods plus a signed-in member's saved payment methods) or `GET /payment-methods`. Then branch based on the chosen method's `integrationType`:

| `integrationType` | Client Flow |
|-------------------|-------------|
| `Redirect` (`0`) | Call `POST /pay` with `{ providerAlias, methodAlias, returnUrl, cancelUrl }` → redirect browser to `response.redirectUrl` → handle return at `GET /return` (or cancel at `GET /cancel`). |
| `HostedFields` (`10`) | Call `POST /pay` → mount provider SDK using `clientSecret` / `clientToken` / `sdkConfiguration` → tokenize card → submit token to `POST /process-payment`. |
| `Widget` (`20`) | Use `POST /{providerAlias}/create-order` (accepts optional SPA `returnUrl`/`cancelUrl` and returns `orderId` + `invoiceId`) + `POST /{providerAlias}/capture-order` (`invoiceId` optional — resolves from active session) or the [Express Checkout](./express-checkout.md) flow (`POST /express`). |
| `DirectForm` (`30`) | Call `POST /pay` to retrieve `formFields` (invoice is **not** created yet) → render fields → submit values to `POST /process-direct-payment`. |
| *Saved method* | Authenticated members only: call `POST /process-saved-payment` directly with `savedPaymentMethodId` and a unique `idempotencyKey` (`invoiceId` is optional — Merchello validates basket/session and creates or reuses the unpaid invoice automatically). |

On retry for an existing unpaid invoice, call `POST /{invoiceId}/pay` instead of `POST /pay` (requires matching session/basket/customer ownership).

---

### Step 6: Handle Redirect Returns, Post-Purchase & Order Confirmation

- After a `Redirect` gateway returns to your `returnUrl`, call `GET /api/merchello/checkout/return` with the gateway query parameters (`invoiceId`, `transactionId`, `sessionId`, `provider`). If a webhook hasn't arrived yet, poll every ~3 seconds until payment is recorded.
- Every completion response (`ProcessPaymentResultDto`, `PaymentReturnResultDto`, `ExpressCheckoutResponseDto`, `CaptureWidgetOrderResultDto`) includes `hasPostPurchaseOffers`. In a headless SPA, branch on `hasPostPurchaseOffers === true` to show your post-purchase route (`/api/merchello/checkout/post-purchase/{invoiceId}`), otherwise navigate to your order confirmation route.
- On your confirmation page, fetch **`GET /api/merchello/checkout/confirmation/{invoiceId}`** (with `credentials: 'include'`) to retrieve the full receipt (`OrderConfirmationDto`), including display-currency totals, `currencyDecimalPlaces`, shipping groups, instant digital `downloads`, and `confirmationUpsells`.

## Rate Limits Summary

Plan your client error handling around these built-in rate limits (see [Rate Limiting](../advanced/rate-limiting.md)):

| Endpoint | Limit | Status on Exceed |
|----------|-------|------------------|
| `POST /discount/apply` | 5 req / 1 min per basket | `429` (`ApplyDiscountResponseDto`) |
| `POST /sign-in` | 30 req / 5 min per IP; 10 req / 5 min per IP+email (+ Umbraco lockout) | `429` (`SignInResultDto`) |
| `POST /forgot-password` | 5 req / 15 min per IP | `200` (anti-enumeration) |
| `POST /validate-reset-token`, `POST /reset-password` | 10 req / 1 min per IP | `429` |
| `POST /address-lookup/suggestions` / `/resolve` | 30 / 20 req / 1 min per IP | `429` |
| `GET /recover/{token}` & `/validate` | 10 req / 1 min per IP | `429` |
| `POST /pay` & `/{invoiceId}/pay` | 10 sessions / 1 min per invoice | `400` / error |
| `POST /log` | 20 req / 1 min per IP (max 25 entries, 32 KB) | `204` (silent) |

## Next Steps

- [Checkout API Reference](../api/checkout-api.md) — complete DTO schemas for every checkout endpoint
- [Session Management](./checkout-session.md) — how `CheckoutSession` stores in-flight state and quoted shipping
- [Shipping Selection](./checkout-shipping.md) — order grouping and selection keys
- [Express Checkout](./express-checkout.md) — Apple Pay, Google Pay, PayPal, and adapter scripts
