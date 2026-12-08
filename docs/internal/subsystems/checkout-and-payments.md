# Checkout & Payments Engineering Reference

Internal code-verified reference for Checkout, compiled TypeScript + Light-DOM Lit checkout frontend, Express Checkout, Payment Providers, Webhooks, Refunds, Payment Links, and Vaulted/Saved Payment Methods.
See also: [Architecture](../architecture.md), [Services & APIs](../services-and-apis.md), [Events, Jobs & Caching](../events-jobs-caching.md).

---

## 1. Checkout Routing, Rendering, Session & Persistence

### Routing & RCL Views
- `CheckoutContentFinder` (`src/Merchello/Routing/CheckoutContentFinder.cs`) runs after Umbraco's `ContentFinderByUrl`, intercepts `/checkout/*`, and assigns a virtual `MerchelloCheckoutPage(step, invoiceId)` with ContentType alias `"MerchelloCheckout"`.
- `MerchelloCheckoutController` (`RenderController`, `src/Merchello/Controllers/MerchelloCheckoutController.cs`) hijacks `"MerchelloCheckout"` and renders logical `"Checkout/*"` view names (`"Checkout/SinglePage"`, `"Checkout/_Layout"`, `"Checkout/_OrderSummary"`, etc.). `Startup.cs` registers `"/Views/{0}.cshtml"` ahead of `"/App_Plugins/Merchello/Views/{0}.cshtml"` so host overrides in `~/Views/Checkout/` (or legacy `~/App_Plugins/Merchello/Views/Checkout/`) take precedence over the RCL defaults without colliding with `/Views/Shared/_Layout.cshtml`.

| Route | `CheckoutStep` | View / Behavior |
| --- | --- | --- |
| `/checkout`, `/checkout/information`, `/checkout/shipping`, `/checkout/payment` | `Information=0`, `Shipping=1`, `Payment=2` | Renders `Checkout/SinglePage` (all steps live in one view). |
| `/checkout/confirmation/{invoiceId}` | `Confirmation=3` | Requires Data Protection-signed `Merchello.ConfirmationToken` cookie (`ct1:...`, validated via `ConfirmationTokenHelper`) bound to `invoiceId`; sets `Cache-Control: no-store`; clears `MerchBasketId` cookie & `HttpContext.Items["merchello:Basket"]`; optionally redirects to `ConfirmationRedirectUrl?invoiceId=&invoiceNumber=`. |
| `/checkout/post-purchase/{invoiceId}` (alias `/checkout/postpurchase/{invoiceId}`) | `PostPurchase=6` | Requires Data Protection-signed `Merchello.ConfirmationToken` cookie bound to `invoiceId`; renders `Checkout/PostPurchase` or redirects to confirmation if window invalid. |
| `/checkout/return` | `PaymentReturn=4` | Renders `Checkout/Return` (polls `GET /api/merchello/checkout/return` every 3s, up to 10 retries). |
| `/checkout/cancel` | `PaymentCancelled=5` | Renders `Checkout/Cancel`. |
| `/checkout/recover/{token}` | - | Restores abandoned basket from recovery token and redirects to `/checkout/information`. |

All checkout views (`SinglePage`, `Confirmation`, `Return`, `Cancel`, `PostPurchase`, `ResetPassword`, `Terms`, `Privacy`, `_Layout`, `_OrderSummary`, `_ViewImports`) live in `src/Merchello/App_Plugins/Merchello/Views/Checkout/`.

### Cookies, Settings & Session State
- **Cookies (`Constants.Cookies` + `StorefrontCookieSettings` / `StorefrontCookieHelper`):** `BasketId = "MerchBasketId"` (30 days, `HttpOnly`, default `SameSite=Lax`); `ConfirmationToken = "Merchello.ConfirmationToken"` (24h, `HttpOnly`, default `SameSite=Strict`); location/currency cookies (`Merchello.ShippingCountry`, `Merchello.ShippingRegion`, `Merchello.Currency`, `merchello_gad`). All appends and deletes go through `StorefrontCookieHelper` reading `Merchello:Cookies` (`SameSite`, `Domain`, `Path`), automatically enforcing `Secure = true` when `SameSite = None`. In `MerchelloBuilderExtensions.Host.cs`, `PostConfigure<SessionOptions>` always raises `IdleTimeout >= CheckoutSettings.SessionSlidingTimeoutMinutes` (so ASP.NET Core's 20m default never truncates Merchello's 30m sliding timeout) and aligns `.AspNetCore.Session` cookie flags when `Merchello:Cookies:SameSite` or `Domain` is set for split-origin SPAs.
- **`CheckoutSettings` (`Merchello:Checkout`):** Store identity & policy fields (`Name`, `Email`, `Phone`, `LogoUrl`, `WebsiteUrl`, `Address`, `TermsUrl`, `PrivacyUrl`, with empty `Name`/`Address` defaults) live in DB-backed `IMerchelloStoreSettingsService` (`MerchelloSettings.Store`, with `Policies.TermsUrl`/`PrivacyUrl` synced bidirectionally with `Ucp.TermsUrl`/`PrivacyUrl`), not `CheckoutSettings`. Key `CheckoutSettings` defaults: `BillingPhoneRequired = true` (`RequirePhone` is a backward-compatible alias), `OrderTerms` (`ShowCheckbox = false`, `CheckboxRequired = false` across C#/DB/DTO/UI), `SessionSlidingTimeoutMinutes = 30`, `SessionAbsoluteTimeoutMinutes = 240`, `LogSessionExpirations = true`, `UnpaidInvoiceExpirationHours = 24`, `UnpaidInvoiceExpirationIntervalMinutes = 15`, `CustomScriptUrl`, `ConfirmationRedirectUrl`. `CheckoutPasswordResetController` returns `404` when `Merchello:EnableCheckout == false`.
- **`CheckoutSession` (`CheckoutSessionService`):** Stored in `HttpContext.Session` key `"MerchelloCheckout_{basketId}"` (camelCase JSON) with sliding + absolute timeout enforcement. Tracks `SelectedShippingOptions` (`Dictionary<Guid, string>` of SelectionKeys `"so:{guid}"` / `"dyn:{provider}:{serviceCode}"`), `QuotedShippingCosts`, `SelectedDeliveryDates`, `InvoiceId`, `CreatedAt`, `LastActivityAt`, `AcceptsMarketing`, `UpsellImpressions`, `RemovedAutoAddUpsells`.

### Basket Calculation, Shipping Preservation & Concurrency Invariants
- **Per-request cache:** `CheckoutService` caches the loaded basket in `HttpContext.Items["merchello:Basket"]`.
- **Shipping priority in `CalculateBasketAsync()`:** `parameters.ShippingAmountOverride ?? (basket.Shipping > 0 ? basket.Shipping : cheapest quote sum)`.
- **Server-authoritative quoted shipping:** `SaveShippingSelectionsAsync` ignores client-submitted prices, resolves live cost vs server-stored `session.QuotedShippingCosts`, and takes `Math.Min(liveCost, quotedCost)` so customers never pay more than quoted.
- **Discounts:** Extracted to `ICheckoutDiscountService` (`src/Merchello.Core/Checkout/Services/CheckoutDiscountService.cs`). `RefreshPromotionalDiscountsAsync` revalidates manual codes + automatic discounts and explicitly passes `ShippingAmountOverride = basket.Shipping`. Discount code attempts are rate-limited to **5/min/basket**.
- **3-phase scope pattern:** `InitializeCheckoutAsync` and `SaveShippingSelectionsAsync` split into (1) Load scope → (2) Business logic outside scope → (3) Save scope to avoid nested `EFCoreScope` ambient-transaction errors.
- **Optimistic concurrency:** Basket DB mutations (`AddToBasket`, `UpdateLineItemQuantity`, `RemoveLineItem`, `SaveBasketAsync`, `SaveShippingSelectionsAsync`, `InitializeCheckoutAsync`) retry up to **3 times** on `Basket.ConcurrencyStamp` conflicts; `InitializeCheckoutAsync` also retries SQLite locks with exponential backoff + jitter.
- **Grouping errors:** `IOrderGroupingStrategy` failures map into `basket.Errors` tagged with `IsShippingError` vs `IsStockError`.

### Checkout Storefront API (`api/merchello/checkout`)
- `CheckoutApiController` (`src/Merchello/Controllers/CheckoutApiController.cs`): `GET state` (canonical versioned `CheckoutStateDto` via `ICheckoutStateService`), `GET basket`, `GET confirmation/{invoiceId}` (`Cache-Control: no-store`; authorizes via `Merchello.ConfirmationToken` or authenticated invoice owner, enriches display totals/tax via `ICheckoutDtoMapper.EnrichOrderConfirmationDisplay`, loads `Confirmation` upsells, and clears `MerchBasketId` only when it matches `invoice.BasketId`), `GET shipping/countries`, `GET shipping/regions/{countryCode}`, `GET billing/countries`, `GET billing/regions/{countryCode}`, `POST addresses`, `GET address-lookup/config`, `POST address-lookup/suggestions` (**30/min/IP**), `POST address-lookup/resolve` (**20/min/IP**), `POST discount/apply` (**5/min/basket**), `DELETE discount/{discountId}`, `POST initialize` (accepts `countryCode`, `regionCode`/`stateCode`, `postalCode`), `GET shipping-groups`, `POST shipping`, `GET terms/{key}` (`terms`/`privacy` from DB TipTap policies; disallowed internal checkout view names are blocked), `POST check-email` (always returns `false` to prevent enumeration), `POST credit-check` (requires authenticated member matching email for PO credit-limit check), `POST validate-password`, `POST sign-in` (links member to customer), `POST sign-out` (also deletes `ConfirmationToken` cookie), `POST forgot-password` (**5/15min/IP**, always returns success), `POST validate-reset-token` & `POST reset-password` (rate-limited per IP), `POST capture-email`, `POST capture-address`, `GET recover/{token}` & `/validate` (**10/min/IP**).
- `CheckoutLogApiController`: `POST api/merchello/checkout/log`. Always returns `204 NoContent`, **32KB** body limit, **20 req/min/IP**, max **25 entries/batch**.

---

## 2. Compiled TypeScript + Light-DOM Lit Checkout Frontend & Adapter Architecture

Source of truth is `src/Merchello/Client/src/checkout/*`, compiled via `npm run build:checkout` (`vite.checkout.config.ts` + `scripts/build-checkout-adapters.mjs` + Tailwind CSS) to stable, version-query-busted paths under `/App_Plugins/Merchello/js/checkout/*` and `/App_Plugins/Merchello/css/checkout.css`; **zero external CDN dependencies**. Static standalone scripts (`analytics.js`, `confirmation.js`, `post-purchase.js`) live in `src/Merchello/Client/public/js/checkout/` and are copied by `npm run build:backoffice`.

### Boot Order (`entry.ts`), State Machine (`CheckoutEngine`) & Light-DOM Lit Components
1. `SinglePage.cshtml` embeds canonical `CheckoutStateDto` JSON in `<script id="checkout-initial-data" type="application/json">` and mounts `<merchello-checkout data-script-id="checkout-initial-data">`.
2. `checkout-app.js` (`entry.ts`) registers all Light-DOM Lit Web Components (`createRenderRoot() { return this; }` so Tailwind classes, third-party payment SDK iframes, and browser autofill work natively):
   - `<merchello-checkout>` (shell, Delivery-first Shopify layout, desktop sticky Order Summary via `overflow-x-clip`, mobile top collapsible summary + bottom sticky Pay bar with footer clearance, pre-checkout upsell interstitial, and named Razor customization slots `data-checkout-slot="before-contact | after-delivery | after-shipping | after-payment | summary-footer"`).
   - `<merchello-express-checkout>`, `<merchello-contact-section>`, `<merchello-address-form>` (Country FIRST, localized State/Province & ZIP/Postcode labels, keyboard-accessible address lookup), `<merchello-shipping-section>` (multi-warehouse shipment cards, Simple Mode header suppression, delivery date picker, unshippable/stock callouts), `<merchello-payment-section>` (saved methods, standard methods, vault checkboxes, billing address toggle inside Payment, `OrderBump` upsells, Terms), `<merchello-order-summary>` (mobile collapsible header with live total, inline upsells, promo code apply/remove, grouped automatic/code discount pills), `<merchello-terms-modal>` (DOMPurify-sanitized policy drawer), `<merchello-forgot-password-modal>`, `<merchello-payment-return>`, `<merchello-password-reset>`.
3. `CheckoutEngine` (`engine/checkout-engine.ts`) owns the typed state machine (`idle | updatingShipping | initializingPayment | submitting | redirecting`), `AbortController` + monotonic request IDs for stale-response rejection, `DirectForm` immediate initialization (deferred while pre-checkout interstitial is displayed), `HostedFields`/`Widget` auto-initialization once email + address are complete, atomic upsell refreshes on country/currency change, and `window.MerchelloCheckout.engine` headless API.

### Payment Engine (`PaymentHost`), Security & Adapter Registry
- `PaymentHost` (`engine/payment-host.ts`, installed on `window.MerchelloPayment`) maps `IntegrationType` (`Redirect=0`, `HostedFields=10`, `Widget=20`, `DirectForm=30`), dynamically loads provider SDKs + compiled adapter scripts, renders `DirectForm` inputs via XSS-safe DOM APIs (`createFormFields`, scoped `clearErrors`, `aria-invalid`), resolves adapters by `{provider}:{method}` first then `{provider}`, and supplies full customer billing/shipping context (`getCustomerContext`) and vault choices (`getVaultSettings`).
- `safeRedirect(url, { allowExternal })` (`utils/security.js`) restricts navigation to same-origin `/checkout*` paths unless `allowExternal: true` is explicitly passed for provider redirects. Rich HTML policies and icons are sanitized via DOMPurify (`sanitizeRichHtml` / `sanitizeIconHtml`).
- All 10 payment adapters are written in strict TypeScript under `src/Merchello/Client/src/checkout/adapters/` against `IMerchelloPaymentAdapter` / `IMerchelloExpressAdapter` (`types/payment-adapter.types.ts`) and bundled into standalone IIFE chunks under `/App_Plugins/Merchello/js/checkout/adapters/*.js`. Express adapters query `POST /api/merchello/checkout/express/quote` for live wallet shipping/tax updates before capture.

| Adapter File (`adapters/`) | Registry & Keys | Notes |
| --- | --- | --- |
| `stripe-payment-adapter.ts` | `MerchelloPaymentAdapters['stripe']` | Stripe Payment Element (`cards-elements`), AVS billing details, `invoiceId` on `return_url`. |
| `stripe-card-elements-adapter.ts` | `MerchelloPaymentAdapters['stripe']` | Individual Card Elements (`cards-hosted`). Shares key `'stripe'` because only one adapter loads for the active method. |
| `stripe-express-adapter.ts` | `MerchelloExpressAdapters['stripe', 'stripe:{applepay,googlepay,link,amazonpay,paypal,klarna}']` | Express Checkout Element with `click` requirements + `shippingaddresschange`/`shippingratechange` live quotes via `/express/quote`. |
| `braintree-payment-adapter.ts` | `MerchelloPaymentAdapters['braintree']` | Hosted Fields + 3DS 2.0 (full billing/shipping context) + data-collector. |
| `braintree-express-adapter.ts` | `MerchelloExpressAdapters['braintree', 'braintree:{paypal,applepay,googlepay,venmo}']` | Express wallets; flat `ApplePayPaymentContact` parsing + `onshippingcontactselected` / Google Pay `onPaymentDataChanged` quotes + Venmo form address fallback. |
| `braintree-local-payment-adapter.ts` | `MerchelloPaymentAdapters['braintree:{ideal,bancontact,eps,p24,sepa}']` | EU local redirect widgets using invoice currency & proper `braintree.sepa` / `localPayment` flows. |
| `paypal-unified-adapter.ts` | `MerchelloPaymentAdapters['paypal']` & `MerchelloExpressAdapters['paypal', 'paypal:{paypal,paylater}']` | Unified (`supportsStandard: true`), single SDK load, `fundingSource` support, `onShippingAddressChange` quotes. |
| `worldpay-payment-adapter.ts` | `MerchelloPaymentAdapters['worldpay']` | Access Checkout SDK v2 + end-to-end 3DS challenge iframe (`POST/GET /api/merchello/checkout/worldpay/3ds-return` + `challengeReference` verification). |
| `worldpay-express-adapter.ts` | `MerchelloExpressAdapters['worldpay', 'worldpay:{applepay,googlepay}']` | Express only (`supportsStandard: false`); flat `ApplePayPaymentContact` + live `/express/quote` callbacks. |
| `shoppay-payment-adapter.ts` | `MerchelloPaymentAdapters['shoppay:shoppay', 'shoppay']` | Shopify Shop Pay Component (`shop-pay-payment-request.js`) widget adapter; `create-order` / `capture-order` session + submission flow. |

### Analytics & Confirmation Hardening
- `analytics.js` + `engine/analytics-bridge.ts` expose `window.MerchelloCheckout` (`on`, `onAny`, `off`, `emit`, `engine`, `mapToGA4Item`, `mapToMetaContents`, `getContentIds`, `getTotalQuantity`) emitting `checkout:begin`, `checkout:shipping_selected`, `checkout:coupon_applied`, `checkout:purchase`, `checkout:error`. Custom merchant scripts hook via `CheckoutSettings.CustomScriptUrl`.
- `confirmation.js` applies `history.replaceState` + `popstate` guard to block back-navigation into stale checkout state and deletes `merchello_checkout_*` keys from `sessionStorage`. `Confirmation.cshtml` renders instant digital download links when `OrderConfirmationDto.Downloads` are present.

---

## 3. Payment Orchestration, Flows & Express Checkout

### Layering & Public Checkout Payment Endpoints
`CheckoutPaymentsApiController` (`[AllowAnonymous]`, `api/merchello/checkout`) → decomposed payment services:
- `CheckoutPaymentsOrchestrationService` (`src/Merchello/Services/CheckoutPaymentsOrchestrationService.cs`): standard sessions, HostedFields/3DS (`ProcessPaymentAsync` forwarding `Metadata` + `IdempotencyKey` and surfacing `RequiresAction` / `Pending`), DirectForm, returns & cancels.
- `CheckoutPaymentGuardService` (`src/Merchello/Services/CheckoutPaymentGuardService.cs`): central `ResolveAuthorizedStorefrontMethod` (`IsEnabled && ShowInCheckout`, locking `"manual"` to backoffice only), invoice payability, ownership checks, confirmation token cookies, post-purchase routing.
- `CheckoutExpressPaymentService` (`src/Merchello/Services/CheckoutExpressPaymentService.cs`): `POST express/quote` (non-mutating multi-warehouse wallet quotes), express intent, express capture, WorldPay Apple Pay merchant validation, widget `create-order` / `capture-order` (with PayPal invoice/amount/currency verification).
- `CheckoutSavedPaymentService` (`src/Merchello/Services/CheckoutSavedPaymentService.cs`): `GET payment-options`, `POST process-saved-payment`.
- `UnpaidInvoiceExpirationJob` (`src/Merchello.Core/Accounting/Services/UnpaidInvoiceExpirationJob.cs`): hosted background job releasing abandoned unpaid checkout stock reservations.

- **Standard / Direct:** `GET payment-methods`, `POST {invoiceId}/pay`, `POST pay`, `POST process-payment`, `POST process-direct-payment`, `GET return`, `GET cancel`. All completion DTOs (`ProcessPaymentResultDto`, `PaymentReturnResultDto`, `ExpressCheckoutResponseDto`, `CaptureWidgetOrderResultDto`) expose `HasPostPurchaseOffers` for headless routing.
- **Widget / Provider-specific:** `POST {providerAlias}/create-order` (accepts optional absolute `ReturnUrl`/`CancelUrl` and returns `InvoiceId`), `POST {providerAlias}/capture-order` (`InvoiceId` optional; falls back to active `CheckoutSession.InvoiceId`), `POST worldpay/apple-pay-validate` (rejects any validation URL host not ending in `.apple.com`), `POST/GET worldpay/3ds-return` (3DS ACS iframe bridge posting to both `window.location.origin` and configured `Store.WebsiteUrl` origin; excluded from OpenAPI).
- **Express:** `GET express-methods`, `GET express-config`, `POST express/quote`, `POST express`, `POST express-payment-intent` (accepts optional absolute `ReturnUrl`/`CancelUrl`).
- **Saved methods at checkout:** `GET payment-options` (includes saved methods only when member is authenticated), `POST process-saved-payment` (enforces member auth + ownership; `InvoiceId` is optional, when omitted, validates basket/session/stock and creates or reuses the unpaid invoice automatically).

### Ghost-Order Prevention, Ownership & Rate Limits
- **Unpaid invoice reuse & deferred notifications:** `InitiatePaymentAsync`, `ProcessExpressCheckoutAsync`, and `CreateWidgetOrderAsync` reuse an existing unpaid invoice (`GetUnpaidInvoiceForBasketAsync`) and create invoices with `suppressNotifications: true`. Deferred notifications fire via `PublishDeferredInvoiceNotificationsAsync` only after payment succeeds (or webhook completes).
- **DirectForm deferral:** `DirectForm` providers defer invoice creation until `ProcessDirectPaymentAsync` passes validation. `ManualPaymentProvider`'s `purchaseorder` returns `SkipPaymentRecording = true`, recording the PO number on the invoice without creating a `Payment` row.
- **Invoice ownership:** `ValidateInvoiceCheckoutOwnershipAsync` requires `session.InvoiceId == invoiceId || invoice.BasketId == currentBasket.Id || invoice.CustomerId == loggedInCustomerId`. `ValidateReturnOwnershipAsync` is intentionally lenient after external gateway redirects (permits logged-in customer even when the basket cookie is missing).
- **Session rate limit:** `PaymentService.CreatePaymentSessionAsync` enforces **10 sessions/min/invoice** (`payment_rate_{invoiceId}`).

### Integration Types (`PaymentSessionResult`)
- `Redirect` (`Redirect(redirectUrl, sessionId)`): external hosted checkout; returns to `/checkout/return` where `HandleReturnAsync` confirms or `Return.cshtml` polls for webhook completion.
- `HostedFields` (`HostedFields(providerAlias, methodAlias, adapterUrl, jsSdkUrl, sdkConfig, clientToken, clientSecret, sessionId)`): inline tokenized fields → `POST process-payment`.
- `Widget` (`Widget(...)`): embedded buttons (PayPal/wallets/EU local) → `create-order` / `capture-order` or `POST express`.
- `DirectForm` (`DirectForm(formFields, sessionId)`): server-defined `CheckoutFormField` list → `POST process-direct-payment`.

### Express Checkout & Method Deduplication
- **Single-provider winner:** Only the **lowest `SortOrder`** enabled provider that offers enabled express methods renders express buttons; its methods win ALL express slots.
- **Pre-embedded config:** `SinglePage.cshtml` embeds `BuildExpressConfigFromBasketAsync` server-side with `GET /api/merchello/checkout/express-config` as refresh fallback.
- **Currency & shipping safety:** Express amounts use `ConvertToPresentmentCurrency` (exact invoice divide-by-rate path, never display amounts). Express shipping is validated against a transient `CheckoutSession` before mutating persisted basket/session state.
- **Deterministic fallback Tx ID:** If an express provider omits `TransactionId`, orchestration synthesizes `express_{sha256[..16]}` from `{invoiceId}:{provider}:{method}:{token}`.
- **Standard method deduplication (`PaymentProviderManager`):** Non-redirect standard methods are deduplicated by `MethodType` (lowest provider `SortOrder` wins). Methods with `MethodType == null` (e.g., EU local methods) and `Redirect` methods are **never** deduplicated. Canonical `PaymentMethodTypes`: `cards`, `apple-pay`, `google-pay`, `amazon-pay`, `paypal`, `link`, `bnpl`, `bank-transfer`, `venmo`, `manual`.
- **Per-method overrides (`PaymentMethodSetting`):** Backoffice can toggle `IsEnabled`, override `DisplayNameOverride`, attach an Umbraco media `IconMediaKey`, customize `CheckoutStyleOverride` (background/border/text colors for normal & selected states), and reorder methods independently of provider `SortOrder`.

---

## 4. Built-In Payment Providers (17 Providers)

Built-in providers auto-discovered via `ExtensionManager` (zero schema changes via TPH `ProviderConfiguration`): Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, **Buckaroo**, **Nets Easy (Nexi)**, **Opayo (Elavon / SagePay)**, **Kustom**, **Standalone Klarna Payments**, **Gift Card** (split-tender), **Zero-Value (`$0`) Checkout**, and **Manual / Purchase Order**. Store-scoped inbound webhook routes (`/umbraco/merchello/webhooks/payments/{providerAlias}/{storeKey}`) resolve isolated per-store provider configurations automatically.

### Provider Contract (`IPaymentProvider` / `PaymentProviderBase`)
Providers inherit `PaymentProviderBase` (`src/Merchello.Core/Payments/Providers/PaymentProviderBase.cs`) and are discovered via `ExtensionManager`:
- **Required overrides:** `Metadata` (`PaymentProviderMetadata`), `GetAvailablePaymentMethods()` (`IReadOnlyList<PaymentMethodDefinition>`), `CreatePaymentSessionAsync(PaymentRequest)`, `ProcessPaymentAsync(ProcessPaymentRequest)`.
- **Configuration lifecycle:** `GetConfigurationFieldsAsync()` defines backoffice UI fields (`IsSensitive` masks secrets); `ConfigureAsync(PaymentProviderConfiguration?)` injects persisted config before execution.
- **Optional capability hooks:**
  - Express: `GetExpressCheckoutClientConfigAsync(methodAlias, amount, currency)`, `ProcessExpressCheckoutAsync(ExpressCheckoutRequest)`.
  - Post-payment: `CapturePaymentAsync(transactionId, amount?)`, `RefundPaymentAsync(RefundRequest)`.
  - Webhooks & test harness: `ValidateWebhookAsync(payload, headers)`, `ProcessWebhookAsync(payload, headers)`, `GetWebhookEventTemplatesAsync()`, `GenerateTestWebhookPayloadAsync(TestWebhookParameters)`.
  - Payment links: `CreatePaymentLinkAsync(PaymentLinkRequest)`, `DeactivatePaymentLinkAsync(providerLinkId)`.
  - Vaulting: `CreateVaultSetupSessionAsync(VaultSetupRequest)`, `ConfirmVaultSetupAsync(VaultConfirmRequest)`, `ChargeVaultedMethodAsync(ChargeVaultedMethodRequest)`, `DeleteVaultedMethodAsync(providerMethodId, providerCustomerId?)`.

### Provider Matrix

| Alias | SDK / API | Config Keys | Methods & Integration Types | Capabilities (A&C / Refund / Links / Vault / Webhook) |
| --- | --- | --- | --- | --- |
| `manual` | None (auto-enabled) | None | `manual` (`DirectForm`, `ShowInCheckoutByDefault=false`), `purchaseorder` (`DirectForm`, `ShowInCheckoutByDefault=true`) | No / Local / No / No / No |
| `stripe` | `Stripe.net 52.4.2`, `js.stripe.com/clover/stripe.js` | `secretKey`, `publishableKey`, `webhookSecret` | `cards` (`Redirect`), `cards-elements` (`HostedFields`), `cards-hosted` (`HostedFields`), express `Widget`: `applepay`, `googlepay`, `link`, `amazonpay`, `paypal`, `klarna` | Yes / Full+Partial / Yes / Yes / Yes |
| `braintree` | `Braintree 5.42.0`, Web SDK `3.136.0` | `merchantId`, `publicKey`, `privateKey`, `merchantAccountId?` | `cards` (`HostedFields`+3DS+data-collector), express `Widget`: `paypal`, `applepay`, `googlepay`, `venmo` [US], EU local `Widget` (`MethodType=null`): `ideal` [NL], `bancontact` [BE], `sepa` [EU], `eps` [AT], `p24` [PL] | Yes / Full+Partial* / No / Yes / Yes |
| `paypal` | `PayPalServerSDK 2.4.0` + REST v2/v3 | `clientId`, `clientSecret`, `webhookId`, `brandName?` | `paypal` (`Widget`, express), `paylater` (`Widget`, standard) | Yes / Full+Partial / Yes / Yes / Yes |
| `worldpay` | Access Worldpay REST (`WP-Api-Version: 2025-01-01`), Checkout SDK v2 | `serviceKey`, `clientKey`, `merchantEntity`, `merchantId`, `narrativeLine1?`, `appleMerchantId?`, `googleMerchantId?`, `defaultCurrency` (`GBP`) | `cards` (`HostedFields`+3DS), express `Widget`: `applepay`, `googlepay` | Yes / Full+Partial / No / No / Yes |
| `amazonpay` | `Amazon.Pay.API.SDK 2.8.0` (Checkout v2, `AmazonSignatureAlgorithm.V2`) | `publicKeyId`, `privateKey` (PEM), `storeId`, `region` (`NA`/`EU`/`JP`) | `amazonpay` (`Redirect`, non-express) | No / No / No / No / No |
| `mollie` | Mollie Payments API v2 (REST) | `apiKey`, `profileId?`, `webhookSigningSecret?`, `captureMode` | `mollie` (`Redirect`), optional `creditcard`, `ideal`, `bancontact`, `klarna`, `banktransfer`, `eps`, `przelewy24` | Yes / Full+Partial / Yes / No / Yes |
| `quickpay` | Quickpay Payment API v10 (REST) | `apiKey`, `privateKey`, `autoCapture`, `language`, `paymentMethods?` | `quickpay` (`Redirect`), optional `creditcard`, `mobilepay`, `klarna`, `viabill` | Yes / Full+Partial / Yes / No / Yes |
| `revolut` | Revolut Merchant API (`2025-12-04`, REST) | `secretKey`, `webhookSigningSecret?`, `captureMode`, `apiVersion` | `revolut` (`Redirect`) | Yes / Full+Partial / Yes / No / Yes |
| `shoppay` | Shopify Commerce Components (Storefront + Admin GraphQL, `shop-pay-payment-request.js`) | `shopDomain`, `shopId`, `clientId`, `storefrontAccessToken`, `adminAccessToken?`, `webhookSecret?`, `apiVersion` | `shoppay` (`Widget`) | No / Full+Partial* / No / No / Yes |

### Provider-Specific Quirks & Edge Cases
- **Stripe:** Maps Radar risk score directly (`0–99`) or level (`normal=10`, `elevated=60`, `highest=90`); extracts settlement currency/rate/amount from `BalanceTransaction`. Webhook signature checks `Stripe-Signature` via `EventUtility.ConstructEvent(..., throwOnApiVersionMismatch: false)` and honors `X-Merchello-Skip-Validation: true` in admin webhook simulation; handles `checkout.session.completed`, `payment_intent.succeeded`, `payment_intent.payment_failed`, `charge.refunded`, `charge.dispute.created`, `charge.dispute.closed`. Payment Links create a one-off `Price` + `PaymentLink`. Vault creates `SetupIntent` (`usage=off_session`, `RequiresProviderCustomerId=true`), charges with `OffSession=true, Confirm=true`, and converts `authentication_required` into `RequiresAction`.
- **Braintree:** *Refunds inspect live transaction status: `AUTHORIZED`/`SUBMITTED_FOR_SETTLEMENT`/`SETTLEMENT_PENDING` call `VoidAsync` (partial void is blocked until settled; transaction ID gets `-VOID-{ts}` suffix to avoid unique `TransactionId` collision with the original payment), while `SETTLING`/`SETTLED` call `RefundAsync`. Vault customer IDs are `merch_{guid:N}[..32]`, card verification uses `VerifyCard=true`, supports Cards + PayPal and `StoreInVaultOnSuccess`. Risk maps `approve=10`/`review=60`/`decline=90` or numeric. Webhooks arrive as `application/x-www-form-urlencoded` (`bt_signature` + base64 XML `bt_payload`), parsed via `WebhookNotification.Parse`: `transaction_settled`, `transaction_settlement_declined`, `dispute_opened/lost/won`, `local_payment_completed/funded/reversed/expired` (`dispute_under_review` and `transaction_disbursed` appear in test templates and map to `Unknown`).
- **PayPal:** Payment Links (`SupportsPaymentLinks = true`) use Invoicing API v2 (`/v2/invoicing/invoices` draft → send with `send_to_recipient: false` → extract `payer-view` HATEOAS link; deactivate cancels the invoice). Vault (`RequiresProviderCustomerId = false`) uses direct REST `/v3/vault/setup-tokens` → redirect approval → `/v3/vault/payment-tokens` → `/v2/checkout/orders` with `PAYMENT_METHOD_TOKEN`; checkout save sets `StoreInVault=OnSuccess, UsageType=Merchant`. Webhooks verify via REST `/v1/notifications/verify-webhook-signature` (requires all 5 `PAYPAL-*` headers) and handle `CHECKOUT.ORDER.APPROVED`, `PAYMENT.CAPTURE.COMPLETED`, `PAYMENT.CAPTURE.DENIED`, `PAYMENT.CAPTURE.REFUNDED`.
- **WorldPay:** Sends `application/vnd.worldpay.payments-v7+json`. Resolves `DefaultShippingCountry` and `Store.WebsiteUrl` from runtime DB store settings via `IMerchelloStoreSettingsService?` (with `IOptions<MerchelloSettings>` fallback). Card 3DS uses HAL v3 authentication returning `3ds_challenge` (`RequiresAction`) + verify step. Refunds try cancel first, then fall back to refund. Webhooks are IP-whitelisted (validates JSON `EventType != null`) handling `authorized`, `sentForSettlement`, `refused`, `refundFailed`, `chargebackOpened`.
- **Amazon Pay:** Normalizes literal `\n` in PEM `privateKey`. Creates Checkout Session (`CheckoutMode.ProcessOrder`, `AuthorizeWithCapture`; updates session if redirect URL is initially omitted). Payment is finalized on return inside `CheckoutPaymentsOrchestrationService.HandleReturnAsync` (`amazonCheckoutSessionId`/`checkoutSessionId` → `CompleteCheckoutSession` → `CreateCharge(CaptureNow=true)`).
- **Mollie:** Supports both Classic `application/x-www-form-urlencoded` (`id=tr_*`, fail-closed verified by `GET /v2/payments/{id}`) and Next-Gen JSON webhooks (`X-Mollie-Signature` HMAC-SHA256). `PaymentWebhookController` scopes Braintree form extraction to `providerAlias == "braintree"` so Mollie form webhooks pass raw body through directly.
- **Quickpay:** Generates 20-char alphanumeric `order_id` while storing full `invoice_id` in `variables`; signs callbacks via `QuickPay-Checksum-Sha256` HMAC-SHA256 using `privateKey`; inspects `operations[]` with `qp_status_code == "20000"`.
- **Revolut:** Verifies `Revolut-Signature` + `Revolut-Request-Timestamp` (`v1.{timestamp}.{rawBody}`, ±5 min replay window, comma-separated rotated signatures) and fetches `GET /orders/{orderId}` for authoritative amount/currency/ext_ref.
- **Shop Pay:** *Refunds require `adminAccessToken` (`shopPayPaymentRequestReceipt` → `refundCreate`). Webhooks verify Base64 `X-Shopify-Hmac-Sha256` and deduplicate via `X-Shopify-Webhook-Id`.

---

## 5. Persistence, Webhooks, Idempotency, Refunds & Payment Links

### Database Tables & Unique Constraints
- **`merchelloProviderConfigurations` (`ProviderConfigurationDbMapping`):** TPH table shared across provider types with a unique index on `(ProviderType, ProviderKey)`; `PaymentProviderSetting` uses discriminator `ProviderType = "payment"`. Defaults: `IsTestMode = true`, `IsVaultingEnabled = false`; per-method overrides serialize to `MethodSettingsJson`. `SettingsJson` is encrypted at rest via `IProviderSettingsProtector` (`dp::v1::`) and sensitive fields are masked (`********`) / preserved on masked updates via `ProviderSettingsMaskingHelper`. `PaymentProviderManager.SaveProviderSettingAsync` calls `ValidateTestModeKeyConsistency`, rejecting Stripe (`sk_live_`/`rk_live_`/`pk_live_` vs `*_test_`) and Mollie (`live_*` vs `test_*`) live/test key mismatches against `IsTestMode`.
- **`merchelloPayments` (`PaymentDbMapping`):** Filtered unique indexes on `TransactionId`, `IdempotencyKey`, and `WebhookEventId`. Refunds are stored as `Payment` rows with **negative `Amount`**, `PaymentType` (`Payment`, `Refund`, `PartialRefund`), `ParentPaymentId` (`DeleteBehavior.Restrict`), and required `RefundReason`.
- **`merchelloSavedPaymentMethods` (`SavedPaymentMethodDbMapping`):** Cascade delete on `CustomerId`, unique index on `(CustomerId, ProviderAlias, ProviderMethodId)`, explicit UTC `DateTime` conversion on read, unbounded JSON `ExtendedData`, plus `ConsentDateUtc` and `ConsentIpAddress`.

### Webhooks & Idempotency
- **Endpoint:** `POST /umbraco/merchello/webhooks/payments/{providerAlias}` (`PaymentWebhookController`). Resolves providers with `requireEnabled: false` so disabled providers still reconcile in-flight transactions/refunds. Accepts both `application/x-www-form-urlencoded` (`bt_signature`/`bt_payload`) and raw JSON bodies.
- **Webhook security & dedup (`WebhookSecurityService`):** Rate-limited to **60 req/min/provider/IP**, 5-minute in-flight `ConcurrentDictionary` guard keyed by `(providerAlias, webhookEventId)` where `webhookEventId = result.TransactionId ?? Guid.NewGuid().ToString()`, and durable deduplication via `Payment.WebhookEventId`. On exception, `ClearProcessingMarker` runs so retries can proceed.
- **Event dispatch (`WebhookEventType`):**
  - `PaymentCompleted`: persists payment via `RecordPaymentAsync` (including settlement currency/rate/amount and `RiskScore`/`RiskScoreSource`) **only** when `InvoiceId`, `TransactionId`, and `Amount` are all present and `TransactionId` is not already recorded, then calls `PublishDeferredInvoiceNotificationsAsync`.
  - `PaymentFailed`, `PaymentCancelled`, `RefundCompleted`, `DisputeOpened`, `DisputeResolved`, `Unknown`: **logged only** in `PaymentWebhookController` (refunds are recorded synchronously when initiated from backoffice).
- **Payment idempotency (`PaymentIdempotencyService`):** 5-minute in-flight marker + durable checks on `Payment.IdempotencyKey` and `Payment.TransactionId`. `PaymentService.RecordPaymentAsync` handles concurrent `DbUpdateException` races idempotently by returning the existing persisted row.

### Refunds & Payment Links
- **Refunds (`PaymentService`):** `ProcessRefundAsync` resolves the original provider with `requireEnabled: false`, validates `SupportsRefunds`/`SupportsPartialRefunds` and non-empty `RefundReason`, and publishes cancelable `PaymentRefundingNotification` + `PaymentRefundedNotification`. `RecordManualRefundAsync` records an offline refund without calling a provider.
- **Payment Links (`PaymentLinkService`):** Stores metadata on `Invoice.ExtendedData` keys `PaymentLink:Url`, `PaymentLink:ProviderId`, `PaymentLink:ProviderAlias`, `PaymentLink:ProviderDisplayName`, `PaymentLink:CreatedAt`, `PaymentLink:CreatedBy`. Rejects paid or zero-balance invoices and deactivates any existing link before generating a replacement. `PaymentLinkLifecycleHandler` (`[NotificationHandlerPriority(1900)]` on `InvoiceCancelledNotification` and `PaymentCreatedNotification`) automatically deactivates active external payment links when an invoice is cancelled or paid in full.

### Backoffice Admin API (`/umbraco/api/v1/*`, `MerchelloAuthorizationPolicies.SectionAccessMerchello`)
Inherits `MerchelloApiControllerBase` (`[BackOfficeRoute("api/v{version:apiVersion}")]`).
- **Providers (`PaymentProvidersApiController`):** `GET payment-providers/available`, CRUD `payment-providers[/{id}]`, `GET payment-providers/{alias}/fields`, `PUT payment-providers/{id}/toggle`, `PUT payment-providers/reorder`, `GET payment-providers/checkout-preview`, `GET/PUT payment-providers/{id}/methods[/{alias}|/reorder]`, and test harness `POST .../test`, `POST .../test/process-payment`, `GET .../test/express-config`, `GET .../test/webhook-events`, `POST .../test/simulate-webhook`, `POST .../test/payment-link`, `POST .../test/vault-{setup,confirm,charge}`, `DELETE .../test/vault/{providerMethodId}`.
- **Payments (`PaymentsApiController`):** `GET invoices/{invoiceId}/payments`, `GET invoices/{invoiceId}/payment-status`, `GET payments/{id}`, `GET payments/manual/form-fields`, `POST invoices/{invoiceId}/payments/manual`, `POST payments/{id}/refund`, `POST payments/{id}/preview-refund`.
- **Links (`PaymentLinksApiController`):** `POST payment-links`, `GET invoices/{invoiceId}/payment-link`, `POST invoices/{invoiceId}/payment-link/deactivate`, `GET payment-links/providers`.

---

## 6. Vaulted / Saved Payment Methods & Post-Purchase Upsells

### Entity, Eligibility Gate & Lifecycle (`SavedPaymentMethodService`)
- **Entity (`SavedPaymentMethod`):** Stores tokens + non-sensitive metadata only, never raw PAN/CVV. Fields: `CustomerId`, `ProviderAlias`, `ProviderMethodId`, `ProviderCustomerId?`, `MethodType` (`SavedPaymentMethodType`: `Card`, `PayPal`, `BankAccount`, `Other`), `CardBrand`, `Last4`, `ExpiryMonth`, `ExpiryYear`, `BillingName`, `BillingEmail`, `DisplayLabel`, `IsDefault`, `IsVerified`, `ConsentDateUtc`, `ConsentIpAddress`, `DateLastUsed`, `ExtendedData`.
- **Opt-in gate:** Requires `provider.Metadata.SupportsVaultedPayments && setting.IsVaultingEnabled` (defaults to `false`). At checkout, `PaymentProviderManager.GetEnabledPaymentMethodsAsync` sets `SupportsVaulting = SupportsVaultedPayments && IsVaultingEnabled && (HostedFields || Widget)`.
- **Operations:**
  - `CreateSetupSessionAsync` / `ConfirmSetupAsync`: standalone vaulting (e.g., My Account); persists consent timestamp + client IP.
  - `SaveFromCheckoutAsync`: persists vaulted token returned during checkout (`SavePaymentMethod = true`).
  - `SetDefaultAsync`: flips `IsDefault` exclusively across the customer's methods.
  - `DeleteAsync`: deletes at provider first using `requireEnabled: false`; logs and continues local DB deletion if the provider call fails.
  - `ChargeAsync`: validates invoice ownership (`invoice.CustomerId == savedMethod.CustomerId`), guarded by `IPaymentIdempotencyService`, returns `CrudResult.Success == false` (and clears in-flight marker) when the provider declines or throws, updates `DateLastUsed`.
- **Notifications:** `SavedPaymentMethodCreatingNotification`, `SavedPaymentMethodCreatedNotification`, `SavedPaymentMethodDeletingNotification`, `SavedPaymentMethodDeletedNotification`.

### Checkout Off-Session Charging & Security
- `CheckoutPaymentsOrchestrationService.ProcessSavedPaymentAsync` enforces:
  1. Authenticated Umbraco member resolved to a `Customer`.
  2. `savedMethod.CustomerId == customer.Id` ownership check.
  3. Non-expired card check (`DateTime.UtcNow >= new DateTime(year, month, 1).AddMonths(1)`).
  4. `ValidateInvoiceCheckoutOwnershipAsync`.
- Charges via `SavedPaymentMethodService.ChargeAsync`, records payment with deterministic fallback Tx ID `saved_{sha256[..16]}` (`{invoiceId}:{savedMethodId}:{idempotencyKey}`), issues `Merchello.ConfirmationToken`, clears the basket, and redirects to `/checkout/post-purchase/{invoiceId}` if eligible or `/checkout/confirmation/{invoiceId}`.

### Post-Purchase One-Click Upsells
- **Endpoints (`PostPurchaseUpsellController`, `api/merchello/checkout/post-purchase`):** `GET {invoiceId}`, `POST {invoiceId}/preview`, `POST {invoiceId}/add`, `POST {invoiceId}/skip`. Every endpoint validates the Data Protection-signed `Merchello.ConfirmationToken` cookie against `invoiceId` (returns `403` otherwise).
- **Hold window (`PostPurchaseUpsellService`):** Requires `UpsellSettings.EnablePostPurchase` (default `true`), authenticated customer, vault-enabled provider + saved method, and matching `Confirmation`/`PostPurchase` rules. Places orders `OnHold` for `PostPurchaseFulfillmentHoldMinutes` (default **5 min**) and writes `PostPurchaseEligible`, `PostPurchaseWindowStartUtc`, `PostPurchaseWindowEndsUtc`, `PostPurchaseProviderAlias`, `PostPurchaseSavedMethodId`, and `PostPurchaseOriginalOrderStatus` to `Invoice.ExtendedData`. Expired holds are also swept automatically by `UpsellStatusJob`.
- **Fail-closed charging (`AddToOrderAsync`):** Validates `UpsellRuleId` + `ProductId` eligibility against active post-purchase offers → charges saved method → records payment via `PaymentService.RecordPaymentAsync`. If recording fails, logs `Critical`, releases the hold, and returns an error **without** editing the invoice (prevents unrecorded charges adding inventory/line items). Hold is released on completion, skip, or window expiry.

### Vault API Routes
- **Storefront (`StorefrontSavedPaymentMethodsController`, `api/merchello/storefront/payment-methods`):** `GET ""`, `POST setup`, `POST confirm`, `POST {id}/set-default`, `DELETE {id}`, `GET providers`. All require logged-in member and enforce `method.CustomerId == customer.Id`.
- **Backoffice (`SavedPaymentMethodsApiController`, `/umbraco/api/v1`):** `GET customers/{customerId}/saved-payment-methods`, `GET saved-payment-methods/{id}`, `POST saved-payment-methods/{id}/set-default`, `DELETE saved-payment-methods/{id}`.
