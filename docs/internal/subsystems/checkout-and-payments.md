# Checkout & Payments Engineering Reference

Code-verified reference for Checkout routing, Light-DOM Lit frontend, Express Checkout, all 17 Payment Providers, Webhooks, Refunds, Payment Links, and Vaulted Payment Methods.
See [architecture.md](../architecture.md), [services-and-apis.md](../services-and-apis.md) (authoritative route tables), [events-jobs-caching.md](../events-jobs-caching.md), and [multi-store-pricing-and-commerce.md](multi-store-pricing-and-commerce.md) (Gift Cards, Subscriptions, Draft Orders).

## 1. Checkout Routing, Rendering, Session & Persistence

- **Routing & RCL Views:** `CheckoutContentFinder` intercepts `/checkout/*` → virtual `MerchelloCheckoutPage(step, invoiceId)` (`"MerchelloCheckout"`), hijacked by `MerchelloCheckoutController` rendering `"Checkout/*"`. Host views in `~/Views/Checkout/` override RCL defaults (`src/Merchello/App_Plugins/Merchello/Views/Checkout/`: `SinglePage`, `Confirmation`, `Return`, `Cancel`, `PostPurchase`, `ResetPassword`, `RecoveryStatus`, `RecoveryUnsubscribe`, `Terms`, `Privacy`, `_Layout`, `_OrderSummary`, `_ViewImports`).
- **Routes:**
  - `/checkout`, `/checkout/{information,shipping,payment}` → `SinglePage`.
  - `/checkout/confirmation/{invoiceId}` & `/checkout/post-purchase/{invoiceId}` (alias `/checkout/postpurchase/{invoiceId}`): require Data Protection-signed `Merchello.ConfirmationToken` (`ct1:...`, 24h, `HttpOnly`, `SameSite=Strict`) bound to `invoiceId`, `Cache-Control: no-store`; confirmation clears `MerchBasketId` & optional `ConfirmationRedirectUrl?invoiceId=&invoiceNumber=`.
  - `/checkout/return` (polls `GET /api/merchello/checkout/return` every 3s, 10 retries), `/checkout/cancel`, `/checkout/recover/{token}`, `/checkout/draft/{token}` (`DraftOrderCheckoutController`).
- **Cookies & Session:** All cookie mutations go through `StorefrontCookieHelper` (`Merchello:Cookies`: `SameSite`, `Domain`, `Path`; enforces `Secure = true` on `SameSite = None`). `PostConfigure<SessionOptions>` aligns `IdleTimeout >= SessionSlidingTimeoutMinutes` (30m; absolute 240m) and session cookie flags. `CheckoutSession` (`"MerchelloCheckout_{basketId}"`) stores `SelectedShippingOptions`, `QuotedShippingCosts`, `SelectedDeliveryDates`, `InvoiceId`, `AcceptsMarketing`, `UpsellImpressions`, `RemovedAutoAddUpsells`, applied gift cards, and fixed price list metadata.
- **Settings:** Store identity & policy URLs live in DB-backed `IMerchelloStoreSettingsService` (`Policies` ↔ `Ucp` synced). `CheckoutSettings` defaults: `BillingPhoneRequired = true`, `OrderTerms.ShowCheckbox/CheckboxRequired = false`, `UnpaidInvoiceExpirationHours = 24`. `CheckoutPasswordResetController` returns `404` when `Merchello:EnableCheckout == false`.
- **Calculation, Concurrency & Security Invariants:**
  - Per-request basket cache in `HttpContext.Items["merchello:Basket"]`. Shipping priority: `ShippingAmountOverride ?? (basket.Shipping > 0 ? basket.Shipping : cheapest quote sum)`.
  - `SaveShippingSelectionsAsync` ignores client prices and uses `Math.Min(liveCost, session.QuotedShippingCosts)`.
  - `InitializeCheckoutAsync` and `SaveShippingSelectionsAsync` use 3-phase scoping (read scope → logic outside scope → write scope) to avoid nested `EFCoreScope` errors; basket mutations retry up to **3x** on `Basket.ConcurrencyStamp` conflicts.
  - Security: `POST check-email` always returns `false` (anti-enumeration); `POST credit-check` requires matching authenticated member; `POST sign-out` deletes `ConfirmationToken`; `GET terms/{key}` blocks arbitrary view names; `CheckoutLogApiController` enforces 32KB max / 20 req/min / 25 entries/batch (`204`).

## 2. Light-DOM Lit Checkout Frontend & Adapter Architecture

Source `src/Merchello/Client/src/checkout/*` compiles via `npm run build:checkout` to unhashed `/App_Plugins/Merchello/js/checkout/checkout-app.js`, 10 IIFE `adapters/*.js`, and `css/checkout.css` (zero CDN). Static scripts (`analytics.js`, `confirmation.js`, `post-purchase.js`) copy from `Client/public/`.

- **Boot & State Machine:** `SinglePage.cshtml` embeds canonical `CheckoutStateDto` in `<script id="checkout-initial-data" type="application/json">` and mounts `<merchello-checkout data-script-id="checkout-initial-data">` with named Razor slots (`data-checkout-slot="before-contact | after-delivery | after-shipping | after-payment | summary-footer"`). Light-DOM Lit components (`createRenderRoot() { return this; }`) preserve Tailwind styling, SDK iframes, and autofill. `CheckoutEngine` manages `idle | updatingShipping | initializingPayment | submitting | redirecting`, `AbortController` + monotonic request IDs, and `window.MerchelloCheckout.engine`.
- **PaymentHost & Security:** `window.MerchelloPayment` maps `IntegrationType` (`Redirect=0`, `HostedFields=10`, `Widget=20`, `DirectForm=30`), renders `DirectForm` via XSS-safe DOM APIs, resolves adapters `{provider}:{method}` → `{provider}`, enforces `safeRedirect(url, { allowExternal })`, and sanitizes rich HTML/icons via DOMPurify.
- **Analytics & Confirmation:** `window.MerchelloCheckout` emits `checkout:{begin,shipping_selected,coupon_applied,purchase,error}` (hook via `CustomScriptUrl`). `confirmation.js` guards back-nav (`replaceState`/`popstate`) and clears `merchello_checkout_*` from `sessionStorage`.

| Adapter (`Client/src/checkout/adapters/`) | Registry Keys | Notes |
| --- | --- | --- |
| `stripe-payment-adapter.ts` / `stripe-card-elements-adapter.ts` | `MerchelloPaymentAdapters['stripe']` | Payment Element (`cards-elements`) / Card Elements (`cards-hosted`), AVS billing, `invoiceId` on `return_url` |
| `stripe-express-adapter.ts` | `MerchelloExpressAdapters['stripe', 'stripe:{applepay,googlepay,link,amazonpay,paypal,klarna}']` | Live quotes via `POST /express/quote` |
| `braintree-payment-adapter.ts` | `MerchelloPaymentAdapters['braintree']` | Hosted Fields + 3DS 2.0 + data-collector |
| `braintree-express-adapter.ts` | `MerchelloExpressAdapters['braintree', 'braintree:{paypal,applepay,googlepay,venmo}']` | Flat `ApplePayPaymentContact` + live quotes + Venmo fallback |
| `braintree-local-payment-adapter.ts` | `MerchelloPaymentAdapters['braintree:{ideal,bancontact,eps,p24,sepa}']` | EU local redirect widgets |
| `paypal-unified-adapter.ts` | `PaymentAdapters['paypal']` & `ExpressAdapters['paypal', 'paypal:{paypal,paylater}']` | Single SDK load, `fundingSource`, live quotes |
| `worldpay-payment-adapter.ts` | `MerchelloPaymentAdapters['worldpay']` | Access Checkout SDK v2 + 3DS challenge iframe (`/worldpay/3ds-return`) |
| `worldpay-express-adapter.ts` | `MerchelloExpressAdapters['worldpay', 'worldpay:{applepay,googlepay}']` | Express-only + live `/express/quote` |
| `shoppay-payment-adapter.ts` | `MerchelloPaymentAdapters['shoppay:shoppay', 'shoppay']` | Shopify Shop Pay Component (`create-order`/`capture-order`) |

## 3. Payment Orchestration, Express Checkout & Deduplication

- **Decomposed services (`CheckoutPaymentsApiController`):** `CheckoutPaymentsOrchestrationService` (sessions/process/return/cancel), `CheckoutPaymentGuardService` (`ResolveAuthorizedStorefrontMethod`: `IsEnabled && ShowInCheckout`, locks `"manual"` to backoffice, ownership, confirmation cookies, post-purchase routing), `CheckoutExpressPaymentService` (`express/quote`, intent/capture, WorldPay Apple Pay `.apple.com` validation, widget `create-order`/`capture-order`), `CheckoutSavedPaymentService`.
- **Ghost-order prevention:** `InitiatePaymentAsync`, `ProcessExpressCheckoutAsync`, and `CreateWidgetOrderAsync` reuse unpaid invoices (`GetUnpaidInvoiceForBasketAsync`) created with `suppressNotifications: true`; `PublishDeferredInvoiceNotificationsAsync` fires only after payment succeeds. `DirectForm` defers invoice creation until validation passes; `purchaseorder` sets `SkipPaymentRecording = true`. `UnpaidInvoiceExpirationJob` releases abandoned stock reservations.
- **Ownership & limits:** `ValidateInvoiceCheckoutOwnershipAsync` checks `session.InvoiceId == invoiceId || invoice.BasketId == basket.Id || invoice.CustomerId == loggedInCustomerId` (`ValidateReturnOwnershipAsync` allows logged-in owner after redirect even if basket cookie is missing). Session creation rate-limited to **10/min/invoice**.
- **Express & method dedup:** Lowest `SortOrder` enabled provider with enabled express methods wins ALL express slots; express uses `ConvertToPresentmentCurrency` (never display amounts) and validates shipping on a transient session; deterministic fallback Tx ID `express_{sha256[..16]}`. Standard non-redirect methods deduplicate by `MethodType` (lowest `SortOrder` wins; `MethodType == null` and `Redirect` never deduplicate). `PaymentMethodSetting` supports per-method toggle, display name, media icon, checkout style colors, and sort order.
- **Zero-value & split-tender checkout:** `POST /complete-free-order` uses `ZeroPaymentProvider` when total is `0` (e.g. 100% discount or full gift card coverage). Split-tender gift card checkout (`CheckoutGiftCardsApiController`) debits gift cards before primary gateway capture and compensates (reverses/refunds debited cards) if the primary gateway fails. Payment fees add `LineItemType.PaymentFee` (see [multi-store-pricing-and-commerce.md](multi-store-pricing-and-commerce.md)).

## 4. Built-In Payment Providers (17 Providers)

All inherit `PaymentProviderBase` (`ExtensionManager`). Companion `ISubscriptionPaymentProvider` is implemented by **Stripe**, **PayPal**, and **Braintree**.

| Alias | SDK / API | Config Keys | Methods & Integration | Capabilities (A&C / Refund / Links / Vault / Subs / Webhook) |
| --- | --- | --- | --- | --- |
| `manual` | Built-in (auto-enabled) | None | `manual` (`DirectForm`, backoffice), `purchaseorder` (`DirectForm`) | No / Local / No / No / No / No |
| `giftcard` | Built-in | None | `giftcard` (`DirectForm`, split-tender `SupportsPartialPayments=true`) | No / Full+Partial / No / No / No / No |
| `zero` | Built-in | None | `zero` (`DirectForm`, `$0` orders) | No / No / No / No / No / No |
| `stripe` | `Stripe.net 52.4.2` | `secretKey`, `publishableKey`, `webhookSecret` | `cards` (`Redirect`), `cards-elements`/`cards-hosted` (`HostedFields`), express `Widget`: `applepay/googlepay/link/amazonpay/paypal/klarna` | Yes / Full+Partial / Yes / Yes / **Yes** / Yes |
| `braintree` | `Braintree 5.42.0` | `merchantId`, `publicKey`, `privateKey`, `merchantAccountId?` | `cards` (`HostedFields`+3DS), express `Widget` (`paypal/applepay/googlepay/venmo`), EU `Widget` (`ideal/bancontact/sepa/eps/p24`) | Yes / Full+Partial* / No / Yes / **Yes** / Yes |
| `paypal` | `PayPalServerSDK 2.4.0` + REST | `clientId`, `clientSecret`, `webhookId`, `brandName?` | `paypal` (`Widget`, express), `paylater` (`Widget`) | Yes / Full+Partial / Yes / Yes / **Yes** / Yes |
| `worldpay` | Access Worldpay REST (`2025-01-01`) | `serviceKey`, `clientKey`, `merchantEntity`, `merchantId`, `narrativeLine1?`, `apple/googleMerchantId?`, `defaultCurrency` | `cards` (`HostedFields`+3DS), express `Widget` (`applepay/googlepay`) | Yes / Full+Partial / No / No / No / Yes |
| `amazonpay` | `Amazon.Pay.API.SDK 2.8.0` | `publicKeyId`, `privateKey` (PEM), `storeId`, `region` | `amazonpay` (`Redirect`) | No / No / No / No / No / No |
| `mollie` | Mollie Payments API v2 | `apiKey`, `profileId?`, `webhookSigningSecret?`, `captureMode` | `mollie` + optional `creditcard/ideal/bancontact/klarna/banktransfer/eps/przelewy24` (`Redirect`) | Yes / Full+Partial / Yes / No / No / Yes |
| `quickpay` | Quickpay API v10 | `apiKey`, `privateKey`, `autoCapture`, `language`, `paymentMethods?` | `quickpay` + optional `creditcard/mobilepay/klarna/viabill` (`Redirect`) | Yes / Full+Partial / Yes / No / No / Yes |
| `revolut` | Revolut Merchant API (`2025-12-04`) | `secretKey`, `webhookSigningSecret?`, `captureMode`, `apiVersion` | `revolut` (`Redirect`) | Yes / Full+Partial / Yes / No / No / Yes |
| `shoppay` | Shopify Commerce Components | `shopDomain`, `shopId`, `clientId`, `storefrontAccessToken`, `adminAccessToken?`, `webhookSecret?`, `apiVersion` | `shoppay` (`Widget`) | No / Full+Partial* / No / No / No / Yes |
| `buckaroo` | Buckaroo JSON API | `websiteKey`, `secretKey`, `culture` | `buckaroo`, `ideal`, `bancontact`, `sepadirectdebit`, `afterpay`, cards (`Redirect`) | Yes / Full+Partial / No / No / No / Yes |
| `nets-easy` | Nets Easy (Nexi) v1 REST | `secretKey`, `checkoutKey`, `webhookSecret`, `termsUrl`, `autoCharge` | `nets-easy`, `dankort`, `vipps`, `mobilepay` (`Redirect`) | Yes / Full+Partial / No / No / No / Yes |
| `opayo` | Opayo (Elavon) v1 REST | `vendorName`, `integrationKey`, `integrationPassword`, `webhookSecret` | `opayo`, `applepay`, `paypal` (`Redirect`) | Yes / Full+Partial / No / No / No / Yes |
| `kustom` | Kustom (Klarna Checkout) REST | `username`, `password`, `region`, `webhookSecret`, `termsUrl` | `kustom-checkout`, `pay-now`, `pay-later`, `slice-it` (`Redirect`) | Yes / Full+Partial / No / No / No / Yes |
| `klarna` | Klarna Payments Direct REST | `username`, `password`, `region`, `webhookSecret` | `klarna-pay-later`, `klarna-pay-now`, `klarna-pay-in-3`, `klarna-financing` (`Redirect`) | Yes / Full+Partial / No / No / No / Yes |

### Provider Quirks
- **Stripe:** Radar risk score/level mapping; settlement FX from `BalanceTransaction`; `EventUtility.ConstructEvent(..., throwOnApiVersionMismatch: false)`; Vault uses `SetupIntent` (`OffSession=true`, `authentication_required` → `RequiresAction`). `PaymentProviderManager.SaveProviderSettingAsync` blocks Stripe (`sk_live_`/`pk_live_` vs `*_test_`) and Mollie (`live_*` vs `test_*`) key/mode mismatches.
- **Braintree:** *Refunds call `VoidAsync` (`-VOID-{ts}` Tx ID suffix; no partial void) before settlement, else `RefundAsync`; vault customer IDs `merch_{guid:N}[..32]`; webhooks arrive form-encoded (`bt_signature`/`bt_payload`, scoped strictly to `providerAlias == "braintree"` in `PaymentWebhookController`).
- **PayPal:** Payment Links use Invoicing API v2 (`send_to_recipient: false` → `payer-view`); Vault uses `/v3/vault/{setup,payment}-tokens`; webhooks verify via `/v1/notifications/verify-webhook-signature` (5 `PAYPAL-*` headers).
- **WorldPay:** `application/vnd.worldpay.payments-v7+json`; resolves `DefaultShippingCountry`/`WebsiteUrl` DB-first; HAL v3 3DS challenge; refunds try cancel then refund; IP-whitelisted webhooks.
- **Amazon Pay:** Normalizes `\n` in PEM; finalizes on return (`CompleteCheckoutSession` → `CreateCharge`).
- **Mollie:** Supports Classic form (`id=tr_*` verified via `GET /v2/payments/{id}`) and Next-Gen JSON (`X-Mollie-Signature`).
- **Quickpay:** 20-char `order_id` (`invoice_id` in `variables`), `QuickPay-Checksum-Sha256`, `qp_status_code == "20000"`.
- **Revolut:** `Revolut-Signature` + `Revolut-Request-Timestamp` (±5m window, rotated sigs) + authoritative `GET /orders/{id}`.
- **Shop Pay:** *Refunds require `adminAccessToken`; Base64 `X-Shopify-Hmac-Sha256` + `X-Shopify-Webhook-Id` dedup.
- **EU Gateways (`buckaroo`, `nets-easy`, `opayo`, `kustom`, `klarna`):** All support Redirect checkout, Auth & Capture, Full+Partial refunds, and signed webhook reconciliation (`PaymentCompleted`, `PaymentFailed`, `PaymentCancelled`, `RefundCompleted`).

## 5. Persistence, Webhooks, Idempotency, Refunds & Payment Links

- **Tables:**
  - `merchelloProviderConfigurations` (TPH, discriminator `"payment"`): **paired filtered unique indexes** `(ProviderType, ProviderKey) WHERE [StoreId] IS NULL` and `(StoreId, ProviderType, ProviderKey) WHERE [StoreId] IS NOT NULL`. `SettingsJson` encrypted via `IProviderSettingsProtector` (`dp::v1::`), masked as `********` in APIs. Defaults: `IsTestMode = true`, `IsVaultingEnabled = false`.
  - `merchelloPayments`: filtered unique indexes on `TransactionId`, `IdempotencyKey`, `WebhookEventId`. Refunds are negative `Amount` rows (`ParentPaymentId` `Restrict`, required `RefundReason`).
  - `merchelloSavedPaymentMethods`: cascade on `CustomerId`, unique `(CustomerId, ProviderAlias, ProviderMethodId)`, explicit UTC conversion, `ConsentDateUtc`/`ConsentIpAddress`.
- **Inbound Payment Webhooks (`PaymentWebhookController`):**
  - Routes: `POST /umbraco/merchello/webhooks/payments/{providerAlias}` and store-scoped `/{providerAlias}/{storeKey}` (isolates store context via `IsInvoiceInActiveStoreAsync` / `IsWebhookTargetInActiveStoreAsync`). Resolves provider with `requireEnabled: false`; strips `X-Merchello-Skip-Validation`.
  - Security (`WebhookSecurityService`): **60 req/min/provider/IP**, 5m in-flight guard keyed by `(providerAlias, webhookEventId)` where `webhookEventId = result.EventId ?? "{EventType}:{TransactionId}" ?? Guid.NewGuid()` (so refunds/disputes on the same transaction are not blocked), durable dedup on `Payment.WebhookEventId`; clears marker on error so retries proceed.
  - **Active Event Reconciliation (`HandleWebhookEventAsync`):**
    - `PaymentCompleted`: persists payment via `RecordPaymentAsync` + calls `PublishDeferredInvoiceNotificationsAsync`; if payment already exists, transitions `Authorized → Captured` or backfills missing settlement/risk data.
    - `PaymentFailed` / `PaymentCancelled`: actively reconciles via `paymentService.RecordPaymentFailureAsync(...)` (firing `PaymentFailedNotification`).
    - `RefundCompleted`: actively reconciles via `paymentService.RecordWebhookRefundAsync(...)` (recording refund payment & firing `PaymentRefundedNotification`).
    - `DisputeOpened` / `DisputeResolved`: actively reconciles via `paymentService.RecordPaymentDisputeAsync(...)` (firing `PaymentDisputeOpenedNotification` → `PaymentDisputeOrderHoldHandler` [1600] places unshipped orders `OnHold`).
    - `Subscription{Renewed,PaymentFailed,Cancelled,Paused,Resumed,Ended}`: dispatches to `ISubscriptionService.Process*WebhookAsync(...)`.
- **Payment Idempotency:** 5m in-flight marker + durable `IdempotencyKey`/`TransactionId` checks; concurrent `DbUpdateException` returns the winning row.
- **Refunds & Payment Links:** `ProcessRefundAsync` uses `requireEnabled: false`, requires `RefundReason`, checks `IRefundAuthorizationService` caps on Backoffice calls, publishes `PaymentRefunding`/`PaymentRefunded`. `PaymentLinkService` stores `PaymentLink:*` in `Invoice.ExtendedData`, rejects paid/zero invoices, deactivates prior links; `PaymentLinkLifecycleHandler` (1900) deactivates on cancel/paid-in-full.

## 6. Vaulted / Saved Payment Methods & Post-Purchase Pointer

- **Lifecycle (`SavedPaymentMethodService`):** Stores tokens/metadata only (never PAN/CVV). Opt-in gate: `SupportsVaultedPayments && IsVaultingEnabled` (checkout also requires `HostedFields || Widget`). `DeleteAsync` deletes at provider first (`requireEnabled: false`) and continues local delete if provider fails. `ChargeAsync` validates `invoice.CustomerId == savedMethod.CustomerId` + idempotency.
- **Checkout Off-Session Charging (`ProcessSavedPaymentAsync`):** Enforces authenticated member → `savedMethod.CustomerId == customer.Id` → non-expired card → `ValidateInvoiceCheckoutOwnershipAsync`. Deterministic fallback Tx ID `saved_{sha256[..16]}`.
- **Post-Purchase One-Click Upsells:** Full hold-window, fail-closed charge/record/edit ordering, and `ConfirmationToken` + member security rules live in [discounts-upsells-abandoned.md](discounts-upsells-abandoned.md#25-post-purchase-one-click-flow-postpurchaseupsellservice).
