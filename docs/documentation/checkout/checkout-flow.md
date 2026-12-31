---
description: Choose between Merchello's built-in /checkout flow and headless Checkout API, manage HttpContext.Session state and fingerprinted shipping quotes, and handle guest/member authentication and password resets.
---

# Checkout Flow, Session & Authentication

Merchello runs both its built-in `/checkout` UI and headless `/api/merchello/checkout/*` endpoints through the same server-side pricing, tax, shipping, discount, and payment engine.

=== "Path 1: Built-In Checkout (Recommended)"

    Link your cart button to `/checkout`. Merchello ships a single-page checkout in its Razor Class Library powered by a self-hosted Light-DOM Lit + TypeScript app with **zero external CDN dependencies**.

    - Works automatically with every enabled payment, shipping, tax, and address-lookup provider.
    - Supports multi-currency, tax-inclusive display, express wallets (Apple Pay, Google Pay, PayPal), saved payment methods, discounts, upsells, and abandoned-cart recovery.
    - Customize branding, colors, fonts, and policies in **Merchello → Configuration → Store Settings** (**General & Policies** and **Checkout**), or inject Razor markup via named slots without forking the app ([Customizing Views](./checkout-razor.md)).

=== "Path 2: Headless / Custom Checkout API"

    1. Set `"Merchello:EnableCheckout": false` in `appsettings.json` so `/checkout/*` and `/checkout/reset-password` are not intercepted (configure `"Merchello:Cookies": { "SameSite": "None" }` and optional `"Domain"` for split-origin SPAs; Merchello automatically aligns `SessionOptions.Cookie` with `Secure = CookieSecurePolicy.Always`).
    2. Drive `GET /api/merchello/checkout/state` or `POST /api/merchello/checkout/initialize`, save addresses and shipping selections, complete payments (branching on `hasPostPurchaseOffers`), and render receipts from `GET /api/merchello/checkout/confirmation/{invoiceId}`.
    3. See [Headless & SPA Guide](../getting-started/headless-spa-guide.md) and [Checkout API Reference](../api/checkout-api.md).

## Shopper Lifecycle

```mermaid
flowchart TB
    S1["1. Shopping & Basket\nStored in store currency; stock checked, NOT reserved yet"]
    S2["2. Checkout Page (/checkout or POST /initialize)\nAddresses saved → items grouped by warehouse → live/flat rates quoted"]
    S3["3. Payment Initiated (POST /pay, /express, or /process-direct-payment)\nStock re-validated → Invoice & Orders created → Exchange rate locked\nInventory RESERVED (ReservedStock += qty) · Notifications DEFERRED"]
    S4["4. Payment Confirmed (Card / Wallet / Webhook / DirectForm)\nPayment recorded → Deferred emails, webhooks & downloads fire\nSigned ConfirmationToken set → Basket & Session CLEARED"]
    S5["5. Post-Purchase Offer (Optional) → Confirmation (/checkout/confirmation/{id})\nConfirmationToken verified → Receipt & instant digital downloads shown"]

    S1 --> S2 --> S3 --> S4 --> S5
```

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Built-In Single-Page Checkout](../assets/screenshots/checkout-single-page.png){ loading=lazy }

<figcaption><strong>Built-In Single-Page Checkout:</strong> Self-hosted Light-DOM Lit app with live shipping methods, automatic discounts, inline order bumps, and all payment integration modes.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout/confirmation/inv-0113</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Order Confirmation Receipt](../assets/screenshots/checkout-confirmation.png){ loading=lazy }

<figcaption><strong>Signed Order Confirmation:</strong> Time-bound Data Protection confirmation cookie with order details, shipping method, and savings summary.</figcaption>
</figure>
</div>

### Lifecycle Guarantees

- **Inventory reservation:** Adding to basket or opening `/checkout` does **not** lock stock. Tracked inventory is validated and reserved (`ReservedStock += qty`) when payment starts and the unpaid `Invoice` is created. `UnpaidInvoiceExpirationJob` cancels unpaid invoices after `UnpaidInvoiceExpirationHours` (default **24 hours**) and releases reservations.
- **Invoice creation:** `POST /pay` (or `POST /express`) creates the `Invoice` and one `Order` per shipping group, locking the presentment-to-store exchange rate. Retrying payment reuses the matching unpaid invoice rather than creating duplicates. `DirectForm` methods (e.g. Purchase Order) defer invoice creation until validation passes in `POST /process-direct-payment`, unless the method opts into `RequiresInvoiceBeforeSession = true` (which creates/reuses the invoice up front so `CreatePaymentSessionAsync` receives the real `InvoiceId`, balance due, and currency).
- **Changes after the payment form loads:** Checkout saves the shopper's latest changes and checks that the payment still matches the order before it charges. If the total changed, it shows the new total and asks the shopper to press Pay again. Changing the email, address or delivery option can reload the card form, so the card is typed again.
- **Payments that arrive late:** If a gateway confirms a payment after checkout cancelled the invoice, Merchello records it, reopens the invoice and puts its orders **On Hold** with a note for staff. If a person cancelled the invoice, it stays cancelled and the note asks staff to refund it. If one basket is paid twice, both invoices get a note. Nothing ships until staff [release it](../orders/order-holds.md).
- **Payments still being confirmed:** While a gateway is still confirming a payment, the shopper can't start another one for the same basket. This lasts at most 14 days. It ends sooner if the payment fails or staff cancel the invoice.
- **Basket & session clearing:** On payment confirmation, Merchello deletes the `MerchBasketId` cookie and clears `CheckoutSession`. Rendering `/checkout/confirmation/{invoiceId}` defensively clears both cookie and per-request cache before rendering or redirecting to `ConfirmationRedirectUrl`.
- **Confirmation security & post-purchase:** `/checkout/confirmation/{invoiceId}` and `/checkout/post-purchase/{invoiceId}` require a Data Protection-signed, time-bound `Merchello.ConfirmationToken` cookie bound to `invoiceId` and emit `Cache-Control: no-store`. Set **Confirmation Redirect URL** in **Merchello → Store Settings → Checkout → Flow & Recovery** to redirect to `{url}?invoiceId={id}&invoiceNumber={number}`. Products with `DigitalDeliveryMethod.InstantDownload` show download links directly on confirmation ([Digital Products](../products/digital-products.md)). Eligible logged-in shoppers with a vaulted payment method see one-click offers at `/checkout/post-purchase/{invoiceId}`.

!!! warning "Single source of truth invariant"
    Controllers never access `DbContext` or calculate money. All basket subtotals, discounts, tax, and shipping totals come from `ICheckoutService.CalculateBasketAsync()`. Never charge gateways from display-currency estimates; invoicing always uses the locked rate conversion path.

## Virtual Routes (Built-In Checkout & Customer Journeys)

When `EnableCheckout` is `true` (default), `CheckoutContentFinder` runs after Umbraco's URL finder so real content nodes always win. All routes below also automatically support multi-store path prefixes (e.g. `/uk/checkout/...`, `/uk/account/activate`):

| URL | Purpose / Controller | View |
|-----|----------------------|------|
| `/checkout`, `/checkout/information`, `/checkout/shipping`, `/checkout/payment` | `Information`, `Shipping`, `Payment` (`CheckoutContentFinder` / `MerchelloCheckoutController`) | `SinglePage.cshtml` |
| `/checkout/post-purchase/{invoiceId}` *(or `/checkout/postpurchase/{invoiceId}`)* | `PostPurchase` | `PostPurchase.cshtml` |
| `/checkout/confirmation/{invoiceId}` | `Confirmation` (includes persistent bookmarkable `/checkout/order-status/{token}` link) | `Confirmation.cshtml` |
| `/checkout/draft/{token}` | Draft order checkout handoff (`DraftOrderCheckoutController`; loads locked draft basket into checkout; API: `GET`/`POST /api/merchello/checkout/draft/{token}[/start]`) | Redirects to `/checkout` |
| `/checkout/order-status/{token}` | Guest Order Status (`OrderStatusController`; store-bound HMAC-signed persistent URL with masked customer PII; returns `404` on invalid/revoked tokens or when `EnableCheckout: false`) | `OrderStatus.cshtml` |
| `/checkout/order-lookup` | Guest Order Lookup (`OrderStatusController`; rate-limited Order # + Email form; `404` when `EnableCheckout: false`) | `OrderLookup.cshtml` |
| `/discount/{code}` *(or `?discount=CODE`)* | Shareable Discount Link (`DiscountLinkController` & `DiscountLinkMiddleware`; persists signed pending cookie and redirects safely) | Redirects to safe local path |
| `/checkout/return` | `PaymentReturn` | `Return.cshtml` |
| `/checkout/cancel` | `PaymentCancelled` | `Cancel.cshtml` |
| `/checkout/recover/{token}` | Abandoned-cart restore | `RecoveryContinue.cshtml`; its button restores the basket and redirects to `/checkout/information` (`RecoveryStatus.cshtml` on error) |
| `/checkout/recovery/unsubscribe` | Abandoned-cart email opt-out (`CheckoutRecoveryUnsubscribeController`) | `RecoveryUnsubscribe.cshtml` |
| `/checkout/reset-password` | Password reset (`CheckoutPasswordResetController`; `404` when `EnableCheckout: false`) | `ResetPassword.cshtml` |
| `/checkout/refund-policy`, `/checkout/shipping-policy` | Store Refund & Shipping policies (`CheckoutPoliciesController`; renders DB rich text or view override; `404` when `EnableCheckout: false`) | `PolicyPage.cshtml` (`RefundPolicy.cshtml` / `ShippingPolicy.cshtml` fallback) |
| `/account/activate` | Migrated customer account activation invite (`CustomerAccountActivationController`) | `ActivateAccount.cshtml` |
| `/marketing/confirm` | GDPR marketing double opt-in confirmation (`CustomerMarketingConsentController`) | `MarketingConsentConfirm.cshtml` |
| `/reviews/submit/{token}` | Signed post-purchase email review submission form (`ReviewSubmissionController`; [Product Reviews](../products/product-reviews.md)) | `Views/Reviews/Submit.cshtml` |
| `/reviews/unsubscribe` | Review request email opt-out (`ReviewSubmissionController`) | `Views/Reviews/Unsubscribe.cshtml` |
| `/waitlist/unsubscribe` | Back-in-stock waitlist alert opt-out (`BackInStockUnsubscribeController`) | `Views/Waitlist/Unsubscribe.cshtml` |

## Payment Provider Integration Types

Checkout is provider-agnostic via `IPaymentProvider`. Each enabled method declares a `PaymentIntegrationType`:

| `PaymentIntegrationType` | Behaviour | Built-In Examples |
|--------------------------|-----------|-------------------|
| `Redirect` (`0`) | Redirects to an external hosted payment page, then returns to `/checkout/return` | Stripe Checkout, Amazon Pay, Mollie, Quickpay, Revolut, Buckaroo, Nets Easy, Kustom, Klarna, TrueLayer |
| `HostedFields` (`10`) | Embeds PCI-compliant card iframes inline via provider SDK | Stripe Elements / Card Elements, Braintree Hosted Fields, WorldPay Access Checkout, Opayo |
| `Widget` (`20`) | Renders an embedded wallet button or local payment widget | Apple Pay, Google Pay, PayPal Buttons, Shop Pay, Braintree EU local methods |
| `DirectForm` (`30`) | Renders server-defined form fields (invoice deferred until validation passes by default, or created up front when `RequiresInvoiceBeforeSession = true`) | Purchase Order (checkout), Gift Card, Zero-Value, Manual Payment (backoffice only) |

Methods with `IsExpressCheckout = true` render at the top of checkout, skip address/shipping forms, and create + capture in one call ([Express Checkout](./express-checkout.md)).

!!! note "Custom checkouts"
    If your own front end keeps a payment form on screen while the shopper can still edit the order, call `POST /api/merchello/checkout/payment-session/check` with `invoiceId`, `sessionId`, `providerAlias` and `methodAlias` just before you confirm the payment. If `isCurrent` is `false`, don't confirm it. Call `POST /pay` again and show the new total.

    If a payment is refused, call `GET /api/merchello/checkout/payment-session/hold`. When `canPayAnotherWay` is `true`, an earlier payment was never confirmed. Warn the shopper that both payments could go through, and if they agree, call `POST /api/merchello/checkout/payment-session/hold/release` before `POST /pay`.

## Checkout Session

Transient per-basket state is stored in `HttpContext.Session` (not the database) as camelCase JSON under `MerchelloCheckout_{basketId}`. While `Basket` persists line items, totals, and latest addresses in the database, `CheckoutSession` tracks in-flight selections, server quotes, upsell attribution, applied gift cards, and the active `InvoiceId`.

Sources: [CheckoutSession.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/CheckoutSession.cs) · [QuotedShippingCost.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/QuotedShippingCost.cs) · [CheckoutSessionService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/CheckoutSessionService.cs)

| Property | Type | Default / Purpose |
|----------|------|-------------------|
| `BasketId` | `Guid` | Basket owning this checkout session |
| `BillingAddress`, `ShippingAddress` | `Address` | Captured checkout addresses |
| `ShippingSameAsBilling` | `bool` | Defaults to **`true`**; whether shipping mirrors billing |
| `SelectedShippingOptions` | `Dictionary<Guid, string>` | GroupId (or WarehouseId) → selection key (`so:{guid}`, `dyn:{provider}:{serviceCode}`, or `pickup:{warehouseId}`) |
| `FulfillmentMode`, `SelectedPickupWarehouseId` | `string` / `Guid?` | `"ship"` (default) or `"pickup"` for Click & Collect local pickup and selected pickup warehouse |
| `StashedShippingAddress`, `StashedShippingSameAsBilling` | `Address?` / `bool?` | Preserves the shopper's typed delivery address and `ShippingSameAsBilling` flag when switching `Ship → Pickup → Ship` |
| `QuotedShippingCosts` | `Dictionary<Guid, QuotedShippingCost>` | GroupId → server-recorded quote (`Cost`, `QuotedAt`, `SelectionKey`, `BasketFingerprint`, `RatesIncludeTax`) |
| `SelectedDeliveryDates` | `Dictionary<Guid, DateTime>` | Optional per-group requested delivery dates |
| `CurrentStep` | `CheckoutStep` | Current progress (default `CheckoutStep.Information`) |
| `AcceptsMarketing`, `HasExplicitMarketingPreference`, `MarketingConsentSource` | `bool` / `bool?` / `string?` | Marketing opt-in flag, whether consent was explicitly collected in this session, and audit source (`"checkout"`, `"express_checkout"`) |
| `CustomerNote`, `DeliveryInstructions`, `IsGift`, `GiftMessage` | `string?` / `bool` | Optional order note, courier instructions, and gift mode (saved via **`POST /api/merchello/checkout/notes`** when enabled in **Store Settings → Checkout → Flow & Recovery**) |
| `SelectedPaymentProviderAlias`, `SelectedPaymentMethodAlias` | `string?` | Selected payment method used for payment method fee calculation |
| `AppliedGiftCards` | `List<AppliedGiftCardSessionItem>` | Gift cards and 1-click store credit applied for full or split-tender payment (`GetAppliedGiftCardsTotal()` sums applied amounts) |
| `ActiveExpressOrderId`, `ActiveExpressOrderProvider` | `string?` | Active express provider order ID (e.g. PayPal Express order ID) bound to this session for server-side patch ownership checks |
| `CreatedAt`, `LastActivityAt` | `DateTime` | Sliding and absolute timeout timestamps (UTC) |
| `InvoiceId` | `Guid?` | Active invoice ID used for payment ownership checks |
| `UpsellImpressions`, `RemovedAutoAddUpsells` | `List<...>` | Upsell conversion attribution and auto-add suppression |

### Quoted Shipping Costs & Session Timeouts

- **30-minute fingerprinted quotes:** `QuotedShippingCost(decimal Cost, DateTime QuotedAt, string? SelectionKey = null, string? BasketFingerprint = null, bool RatesIncludeTax = false)` expires after `DefaultQuoteLifetime` (**30 minutes**). `IsValidFor` validates expiry, exact `SelectionKey`, and `BasketFingerprint` (SHA-256 of destination country/region/postal code + items + quantities) so cart/address edits discard stale quotes. When valid, `CheckoutService.SaveShippingSelectionsAsync` applies `Math.Min(liveCost, quotedCost)`, and so does the order, for flat prices as well as carrier rates. Reloading the page or asking for the delivery options again keeps the lower price until its 30 minutes are over. After that the new price counts, and the shopper sees the new total before anything is charged.
- **Timeouts (`Merchello:Checkout`):** `SessionSlidingTimeoutMinutes` (**`30`**, `0` disables, refreshed on every `GetSessionAsync`), `SessionAbsoluteTimeoutMinutes` (**`240`**, `0` disables), `LogSessionExpirations` (**`true`**). Merchello raises `SessionOptions.IdleTimeout` to at least `SessionSlidingTimeoutMinutes` so ASP.NET Core's 20-minute default cannot truncate checkout. Expired/missing sessions return a fresh `CheckoutSession` at `CheckoutStep.Information` (`ShippingSameAsBilling = true`). See [Configuration Reference](../getting-started/configuration-reference.md#checkout-abandoned-cart-cache-exchange-rates).

### `ICheckoutSessionService`

Prefer `ICheckoutService.SaveAddressesAsync()` and `SaveShippingSelectionsAsync()` for mutations—they wrap session saves with basket recalculation, discount refresh, notifications, and DB persistence. Call `ICheckoutSessionService` directly only when reading or managing session state explicitly:

| Method | Behaviour |
|--------|-----------|
| `GetSessionAsync(basketId, ct)` | Loads session, checks sliding/absolute expiry, refreshes `LastActivityAt`, or returns a fresh session |
| `SaveAddressesAsync(params, ct)` | Saves addresses and `AcceptsMarketing`; **clears `SelectedShippingOptions` and `SelectedDeliveryDates` when shipping country changes** |
| `SaveEmailAsync(basketId, email, ct)` | Updates `BillingAddress.Email` only (preserves shipping selections) |
| `SetCurrentStepAsync(basketId, step, ct)` | Updates `CurrentStep` |
| `SaveShippingSelectionsAsync(params, ct)` | Saves `Selections`, optional `DeliveryDates`, and server `QuotedCosts` |
| `SaveFulfillmentModeAsync(basketId, mode, warehouseId, effectiveAddress?, ct)` | Persists `"ship"` / `"pickup"` mode, pickup warehouse, and stashed shipping address |
| `SaveOrderNotesAsync(basketId, note, deliveryInstructions, isGift, giftMessage, ct)` | Persists customer order note, delivery instructions, and gift options |
| `SaveSelectedPaymentMethodAsync(basketId, providerAlias, methodAlias, ct)` | Saves selected payment method for payment method fee calculation |
| `SaveAppliedGiftCardsAsync(basketId, appliedGiftCards, ct)` | Persists applied gift cards / store credit items in session |
| `SaveActiveExpressOrderAsync(basketId, orderId, providerAlias, ct)` | Binds or clears the active express checkout provider order ID on the session |
| `SetInvoiceIdAsync(basketId, invoiceId, ct)` / `ClearInvoiceIdAsync(basketId, ct)` | Binds or clears the active unpaid invoice ID for `ValidateInvoiceCheckoutOwnershipAsync` |
| `AddUpsellImpressionsAsync(params, ct)` / `TrackRemovedAutoAddAsync(basketId, record, ct)` | Tracks upsell impressions and shopper-removed auto-add items |
| `CacheBasket(basket)` / `GetCachedBasket()` | Per-request basket cache in `HttpContext.Items["merchello:Basket"]` |
| `ClearSessionAsync(basketId, ct)` | Removes the session entry after order completion |

```csharp
await checkoutSessionService.SaveEmailAsync(basketId, "customer@example.com", ct);

await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
{
    BasketId = basketId, Billing = billing, Shipping = shipping,
    SameAsBilling = true, AcceptsMarketing = false
}, ct);

var fingerprint = QuotedShippingCost.ComputeBasketFingerprint(basket);
await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
{
    BasketId = basketId,
    Selections = new() { [group1Id] = "so:flat-rate-guid", [group2Id] = "dyn:fedex:FEDEX_GROUND" },
    QuotedCosts = new()
    {
        [group1Id] = new QuotedShippingCost(5.99m, DateTime.UtcNow, "so:flat-rate-guid", fingerprint),
        [group2Id] = new QuotedShippingCost(12.50m, DateTime.UtcNow, "dyn:fedex:FEDEX_GROUND", fingerprint)
    }
}, ct);

await checkoutSessionService.SetInvoiceIdAsync(basketId, invoiceId, ct);
await checkoutSessionService.ClearSessionAsync(basketId, ct);
```

## Checkout Authentication

Merchello wraps Umbraco's member system (`IMemberManager`, `IMemberSignInManager`) via `ICheckoutMemberService` ([ICheckoutMemberService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutMemberService.cs) · [CheckoutMemberService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Services/CheckoutMemberService.cs) · [CheckoutPasswordResetController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPasswordResetController.cs)).

- **Guest:** Email only; a `Customer` record is auto-created at invoice creation without an Umbraco member.
- **Sign in:** `POST /api/merchello/checkout/sign-in` authenticates an existing Umbraco member, links `MemberKey` onto `Customer` (refusing to auto-link an unlinked guest customer with existing history via `ICustomerService.HasCustomerHistoryAsync`), and immediately merges any anonymous cookie basket into the customer's basket. What the guest typed (addresses, notes, gift message, gift cards) goes with the items only when the email address is the customer's own, or when there is no email address or street yet. Otherwise it is taken out, because somebody else can have used the computer. A page can send `areDetailsTypedHere: true` when the shopper typed the address there, and must clear its form when the answer has `areDetailsRemoved: true`. Read `GET /state` after a sign-in.
- **Inline sign up:** Including `password` in `POST /api/merchello/checkout/addresses` creates (or password-verifies) an Umbraco member (`DefaultMemberTypeAlias`), assigns `DefaultMemberGroup`, signs them in, and links `MemberKey` onto `Customer`. To protect historical guest accounts from unverified takeover while still allowing a shopper to create an account mid-checkout, `CheckoutMemberService.CreateMemberAsync` checks **`ICustomerService.HasCustomerHistoryOutsideCheckoutAsync(customerId, checkoutBasketId)`**, which ignores *only* the current checkout basket's own unpaid, payment-free invoice and blocks auto-linking if any other history exists. When no new account can be made, Merchello emails the address a link instead: an account activation for a customer with earlier guest orders, a password reset for an existing account (`3/hour` per address, `10/hour` per IP). The shopper sees the same message for every address. Enable the **Customer Account Activation** and **Password Reset** emails for this, or returning guests cannot buy digital products or subscriptions.
- **Guest Checkout Policy (`Merchello → Store Settings → Checkout → Flow & Recovery`):** Choose **`AllowGuest`** (default — shoppers can check out as guests or optionally sign in / create an account), **`RequireAccount`** (server-enforced across all payment paths), or **`GuestOnly`** (hides sign-in and account-creation prompts, blocks checkout sign-in/sign-out/account-creation/password-reset/card-vaulting server-side, and decouples standard orders from any active Umbraco Member session—ideal for sites with an existing Umbraco Members area). Digital products and recurring subscriptions still require an authenticated account regardless of policy.

!!! warning "Digital products & subscriptions require an account"
    When a basket contains any digital product, also as a component of a bundle (`CheckoutViewModel.HasDigitalProducts = true`), or recurring subscription item, guest checkout is disabled. Enforced server-side via `ICheckoutService.BasketHasDigitalProductsAsync()` and `ICheckoutPaymentGuardService` across checkout initialization and all payment paths.

### Authentication Endpoints (`/api/merchello/checkout`)

| Method | Endpoint | Rate Limit | Request & Behaviour |
|--------|----------|------------|---------------------|
| `POST` | `/check-email` | None (no DB lookup) | `{ "email" }` → unconditionally returns `200 OK` `{ "hasExistingAccount": false }` (anti-enumeration) |
| `POST` | `/validate-password` | — | `{ "password" }` → validates against Umbraco Identity rules → `{ "isValid", "errors" }` |
| `POST` | `/sign-in` | **30 / 5 min / IP** & **10 / 5 min / IP+email** (`429`) + lockout | `{ "email", "password", "areDetailsTypedHere"? }` → signs in (`lockoutOnFailure: true`), links `MemberKey`, merges guest basket, returns `SignInResultDto` (`failedAttempts`, `showForgotPassword` once `>= 3`, `areDetailsRemoved`) |
| `POST` | `/sign-out` | — *(CSRF-protected)* | Requires `StorefrontCsrfValidator` header (`X-Requested-With: fetch` or `X-Merchello-Csrf`); signs out member, prunes account store credit, deletes `Merchello.ConfirmationToken` and `MerchBasketId` cookies → `{ "success": true }` |
| `POST` | `/addresses` | — | `SaveAddressesRequestDto` with optional `password` → ensures `DefaultMemberGroup`, creates/verifies member, signs in, links `MemberKey` |
| `POST` | `/forgot-password` | **5 / 15 min / IP** (returns `200`) | `{ "email", "resetBaseUrl"? }` → always returns `200 OK` (`ForgotPasswordResultDto`) to prevent enumeration; publishes `CustomerPasswordResetRequestedNotification` when member exists |
| `POST` | `/validate-reset-token` | **10 / 1 min / IP** (`429`) | `{ "email", "token" }` → verifies Umbraco Identity reset token → `{ "isValid", "email", "errorMessage" }` |
| `POST` | `/reset-password` | **10 / 1 min / IP** (`429`) | `{ "email", "token", "newPassword" }` → re-validates password rules and resets password → `ResetPasswordResultDto` |

!!! warning "CSRF protection on mutating checkout endpoints (`StorefrontCsrfValidator`)"
    In addition to `POST /api/merchello/checkout/sign-out`, Merchello enforces `StorefrontCsrfValidator` (`X-Requested-With: fetch` or `X-Merchello-Csrf` plus trusted `Origin` / `Referer`) on mutating checkout payment, store credit, and post-purchase routes: `POST /api/merchello/checkout/process-saved-payment`, `POST /api/merchello/checkout/complete-free-order`, `POST /api/merchello/checkout/payment-session/check`, `POST /api/merchello/checkout/payment-session/start`, `POST /api/merchello/checkout/payment-session/hold/release`, `POST /api/merchello/checkout/payment-session/vault`, `POST /api/merchello/checkout/gift-cards/apply-store-credit`, `DELETE /api/merchello/checkout/gift-cards/store-credit`, and `POST /api/merchello/checkout/post-purchase/{invoiceId}/{add,skip}`. Built-in checkout scripts include `X-Requested-With: fetch` automatically; headless SPAs calling these endpoints directly must attach the header.

### Password Reset View & Security Rules

- **View resolution:** `GET /checkout/reset-password?email=...&token=...` validates the token on load and renders logical view `"Checkout/ResetPassword"` with `PasswordResetViewModel` (`Email`, `Token`, `TokenValid`, `ErrorMessage`). ASP.NET Core checks **`~/Views/Checkout/ResetPassword.cshtml`**, then legacy `~/App_Plugins/Merchello/Views/Checkout/ResetPassword.cshtml`, then the embedded RCL view. Returns `404` when `EnableCheckout: false` so SPAs handle resets via `/validate-reset-token` and `/reset-password`.
- **`resetBaseUrl` validation:** Defaults to `{MerchelloSettings.Store.WebsiteUrl}/checkout/reset-password` (configured in **Merchello → Store Settings → General & Policies → Store & Currency**). Custom values must be absolute HTTP/HTTPS URLs matching `Store.WebsiteUrl`'s scheme, host, and port; otherwise Merchello falls back to the default to prevent token leakage.
- **Email confirmation:** A successful reset sets Umbraco's `EmailConfirmed` on the member, because only somebody who reads the mail of that address has the link. The member's approval, groups and other details do not change.
- **Canonical email enforcement:** `MerchelloCheckoutController` sets `CheckoutViewModel.IsLoggedIn` and `MemberEmail` and clears stale basket emails; `CheckoutApiController` enforces the signed-in member's canonical email on address and capture endpoints.
- **Rate limits:** All auth rate limits run through `IRateLimiter` ([Rate Limiting](../advanced/rate-limiting.md)).

### `ICheckoutMemberService`

| Method | Purpose |
|--------|---------|
| `CheckEmailAsync(email, ct)` | Service-level member existence check (HTTP `/check-email` always returns `false`) |
| `ValidatePasswordAsync(password, ct)` | Validates against Umbraco Identity password policy |
| `SignInAsync(email, password, ct)` | Password sign-in with lockout and session failed-attempt tracking |
| `CreateMemberAsync(parameters, ct)` | Creates (or password-verifies) member, checks `HasCustomerHistoryOutsideCheckoutAsync`, assigns `DefaultMemberGroup`, signs in |
| `GetOrEnsureMemberGroupAsync(ct)` / `GetMemberKeyByEmailAsync(email, ct)` | Group management and email lookup |
| `GetCurrentMemberKeyAsync(ct)` / `GetCurrentMemberGroupsAsync(ct)` | Resolves authenticated member's `Key` and Umbraco Member Group keys/names (used for Member Group Price Lists & Segments) |
| `ChangePasswordAsync(parameters, ct)` | Changes password for the currently signed-in member after verifying their current password |
| `InitiatePasswordResetAsync(email, resetBaseUrl?, ct)` | Generates reset token and publishes `CustomerPasswordResetRequestedNotification` |
| `ValidateResetTokenAsync(email, token, ct)` / `ResetPasswordAsync(parameters, ct)` | Verifies token and updates password |
| `SignOutAsync(ct)` | Signs out current member |

??? info "Reference: Internal Controllers & Services"
    | Layer | Role | Source |
    |-------|------|--------|
    | `CheckoutContentFinder` | Maps `/checkout/*` to virtual `MerchelloCheckoutPage` | [CheckoutContentFinder.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/CheckoutContentFinder.cs) |
    | `MerchelloCheckoutController` | Umbraco `RenderController` building `CheckoutViewModel` and rendering RCL views | [MerchelloCheckoutController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/MerchelloCheckoutController.cs) |
    | `CheckoutApiController` | Public JSON API at `/api/merchello/checkout` | [CheckoutApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs) |
    | `CheckoutPaymentsApiController` | Payment, express checkout, and widget routes on `/api/merchello/checkout` | [CheckoutPaymentsApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPaymentsApiController.cs) |
    | `CheckoutPaymentSessionApiController` | Checks a payment session before it is charged (`POST /api/merchello/checkout/payment-session/check`), and lets a shopper pay another way after a payment that was never confirmed (`/payment-session/hold`) | [CheckoutPaymentSessionApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPaymentSessionApiController.cs) |
    | `CheckoutLogApiController` | Client-side checkout log ingestion (`POST /api/merchello/checkout/log`) | [CheckoutLogApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutLogApiController.cs) |
    | `ICheckoutService` | Basket math, order grouping, addresses, shipping, initialization, confirmation | [ICheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) |
    | `ICheckoutSessionService` | Per-basket `HttpContext.Session` state | [ICheckoutSessionService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutSessionService.cs) |

## Next Steps

- [Addresses, Shipping & Discounts](./checkout-steps.md): address lookup, shipping selection keys, delivery dates, and discount codes
- [Customizing Views](./checkout-razor.md): branding, analytics hooks, named Razor slots, and view overrides
- [Express Checkout](./express-checkout.md): enable Apple Pay, Google Pay, and PayPal in 3 steps
- [Abandoned Cart Recovery](./abandoned-cart.md): recovery links (`/checkout/recover/{token}`) and automated reminders
- [Payment Providers](../payments/payment-providers.md): all 18 built-in payment providers
- [Shipping Overview](../shipping/shipping-overview.md): flat-rate rules, order grouping, and live carrier rates
