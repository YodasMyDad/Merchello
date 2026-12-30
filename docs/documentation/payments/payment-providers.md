---
description: Compare Merchello's 18 built-in payment providers, configure credentials and webhooks, test in sandbox mode, and go live.
---

# Built-in Payment Providers

Merchello ships **18 built-in payment providers** discovered automatically by `ExtensionManager` and managed under **Merchello → Configuration → Providers → Payments**. Run multiple providers side-by-side (e.g. Stripe + PayPal + regional EU gateways + Gift Card split-tender + Zero-Value `$0` checkout + Manual Purchase Orders) and optionally attach fixed or percentage **Payment Method Fees** (`PaymentFeeType`) per method.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-provider-payments/edit/payments</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Configured Payment Providers in Merchello Backoffice](../assets/screenshots/backoffice-providers-payments.png){ loading=lazy }

<figcaption><strong>Global &amp; Store-Scoped Gateways:</strong> Toggle built-in providers (Manual/PO, $0 Free Orders, Gift Card), reorder methods, preview checkout, and simulate webhooks.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-provider-payments/edit/payments</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Available Payment Gateways Catalog](../assets/screenshots/backoffice-providers-payments-all.png){ loading=lazy }

<figcaption><strong>18 Built-In Providers:</strong> Install Stripe, PayPal, Braintree, WorldPay, Mollie, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, Revolut, Shop Pay, Amazon Pay, Quickpay, and TrueLayer in one click.</figcaption>
</figure>
</div>

!!! warning "Alias stability & store-scoped webhooks"
    A provider's `Alias` is immutable—it drives webhook URLs (`/umbraco/merchello/webhooks/payments/{alias}`, or `/umbraco/merchello/webhooks/payments/{alias}/{storeKey}` for multi-store overrides), stored settings, and `Payment.PaymentProviderAlias`.

## 18-Provider Capability Matrix

Capabilities declared by each provider's `PaymentProviderMetadata`, `GetAvailablePaymentMethods()`, and companion `ISubscriptionPaymentProvider`. A provider that can change "save payment method" on a session that is already on screen (Stripe: `setup_future_usage` on the PaymentIntent) also implements the optional companion `IPaymentSessionVaultUpdateProvider`; without it the checkout creates a new session, which reloads the card form:

| Provider (`Alias`) | Best For / Regions | Integration | Refunds (Full/Partial) | Auth & Capture | Webhooks | Payment Links | Vaulting & Subscriptions |
|--------------------|--------------------|-------------|------------------------|----------------|----------|---------------|--------------------------|
| **[Stripe](#stripe)** (`stripe`) | Global all-rounder | `HostedFields`, `Redirect`, `Widget` (Express) | Yes / Yes | Yes | Required | Yes | Yes (`CustomerId`) / Yes |
| **[PayPal](#paypal)** (`paypal`) | Global wallet & Pay Later | `Widget` (Express) | Yes / Yes | Yes | Required | Yes | Yes (token) / Yes |
| **[Braintree](#braintree)** (`braintree`) | Unified cards + PayPal + Venmo + EU local | `HostedFields`, `Widget` (Express) | Yes / Yes | Yes | Required | No | Yes (`CustomerId`) / Yes |
| **[WorldPay](#worldpay)** (`worldpay`) | UK/EU enterprise acquiring (3DS) | `HostedFields`, `Widget` (Express) | Yes / Yes | Yes | Required | No | No / No |
| **[Mollie](#mollie)** (`mollie`) | Benelux & EU local methods | `Redirect` | Yes / Yes | Yes | Required | Yes | No / No |
| **[Quickpay](#quickpay)** (`quickpay`) | Nordics & Northern Europe | `Redirect` | Yes / Yes | Yes | Required | Yes | No / No |
| **[Revolut](#revolut)** (`revolut`) | Revolut Pay + cards/wallets (UK/EU) | `Redirect` | Yes / Yes | Yes | Required | Yes | No / No |
| **[Shop Pay](#shop-pay)** (`shoppay`) | Shopify Commerce Components | `Widget` | Yes* / Yes* | No | Required | No | No / No |
| **[Amazon Pay](#amazon-pay)** (`amazonpay`) | Amazon buyer checkout (NA/EU/JP) | `Redirect` | Yes / Yes | Yes | Required | No | No / No |
| **[Buckaroo](#buckaroo)** (`buckaroo`) | Netherlands, Belgium & EU | `Redirect` | Yes / Yes | Yes | Required | No | No / No |
| **[Nets Easy / Nexi](#nets-easy-nexi)** (`nets-easy`) | Nordics (DK, NO, SE, FI) | `Redirect` | Yes / Yes | Yes | Required | No | No / No |
| **[Opayo / Elavon](#opayo-elavon-sagepay)** (`opayo`) | UK & Ireland (Pi API v1) | `HostedFields` | Yes / Yes | Yes | No (sync Pi v1) | No | No / No |
| **[Kustom](#kustom-klarna-checkout)** (`kustom`) | Nordics/EU/NA (ex-Klarna Checkout) | `Redirect` | Yes / Yes | Yes | Required | No | No / No |
| **[Klarna (Direct)](#klarna-payments-direct)** (`klarna`) | Direct Klarna API (EU/NA/OC) | `Redirect` | Yes / Yes | Yes | Required | No | No / No |
| **[TrueLayer](#truelayer)** (`truelayer`) | Pay by Bank (Open Banking, UK & EU) | `Redirect` | Yes / Yes | No | Required | No | No / No |
| **[Gift Card](#gift-card)** (`gift-card`) | Split-tender gift cards & store credit | `DirectForm` | Yes / Yes | No | No | No | No / No |
| **[Zero-Value](#zero-value-no-payment-required)** (`zero`) | `$0` free / 100%-discounted orders | `DirectForm` | **No** | No | No | No | No / No |
| **[Manual / PO](#manual-purchase-order)** (`manual`) | B2B Purchase Orders & offline ledger | `DirectForm` | Recording | No | No | No | No / No |

*\*Shop Pay gateway refunds require `adminAccessToken` with `read_orders` and `write_orders` scopes.*

## Setup, Sandbox Testing & Going Live

1. **Read Setup Instructions (`?`):** In **Merchello → Configuration → Providers → Payments**, click `?` on any provider for portal steps and test cards.
2. **Configure in Test Mode:** Keep **Test Mode** (`IsTestMode`) enabled and enter sandbox keys (sensitive fields encrypt at rest and mask in UI). **Stripe**, **Mollie**, **Nets Easy**, **Revolut**, **Amazon Pay**, and **TrueLayer** enforce key-prefix parity (`*_test_*` / `test_*` / `test-*` / `sk_sandbox_*` / `SANDBOX-*` / `sandbox-*` vs live prefixes) against **Test Mode** on save. In a store that uses the global settings, **Test Mode** follows the global provider ([Multi-Store](../global-commerce/multi-store.md)).
3. **Enable & order methods:** Toggle **In Checkout**, configure per-method labels/visibility under **Methods** (Stripe `paybybank` and the *hidden shortcuts* listed below start switched off; switch one on to show it in checkout), and inspect the live **Checkout Preview**.
4. **Test & wire webhooks:** Open the provider's **Test** modal (**Session / Payment / Express**, **Webhooks** simulator, **Payment Links / Vault**). For live sandbox webhooks on `localhost`, use the provider CLI (e.g. `stripe listen --forward-to https://localhost:<port>/umbraco/merchello/webhooks/payments/stripe`) or an HTTPS tunnel. Redirect providers return to `/checkout/return` and `/checkout/cancel` (allowlist `/checkout/return` if required by the gateway).
5. **Go Live ([Go-Live Checklist](../getting-started/go-live-checklist.md)):** Swap sandbox credentials for live keys, register the production webhook `https://your-site.com/umbraco/merchello/webhooks/payments/{alias}` with its live secret, uncheck **Test Mode**, and complete one low-value order + refund test.

## Global & Wallet Gateways

### Stripe
**Alias:** `stripe` · **Subscriptions:** `ISubscriptionPaymentProvider` · **Vaulting:** `RequiresProviderCustomerId = true` · **SDK/API:** `Stripe.net 53.2.1` (`2026-11-18.endive` / `js.stripe.com/endive/stripe.js`)

- **Config:** `secretKey`* (`sk_test_*`/`sk_live_*`), `publishableKey`* (`pk_test_*`/`pk_live_*`), `webhookSecret`* (`whsec_*`; enter several, separated by commas, when more than one Stripe endpoint sends events here or while you roll a secret), `captureMode` (opt: `automatic` default or `manual`).
- **Methods:** `cards-elements` (`HostedFields`, default Payment Element), `cards-hosted` (`HostedFields`, separate fields), `cards` (`Redirect`, Stripe Checkout), `paybybank` (`Redirect`, Pay by Bank for GBP/EUR; hidden for subscriptions and never vaulted); **Express `Widget`:** `applepay` (requires Stripe domain verification), `googlepay`, `link`, `amazonpay`, `paypal`, `klarna`.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/stripe` — `checkout.session.completed`, `checkout.session.async_payment_succeeded`, `checkout.session.async_payment_failed`, `checkout.session.expired`, `payment_intent.succeeded`, `payment_intent.amount_capturable_updated`, `payment_intent.payment_failed`, `payment_intent.canceled`, `refund.created`, `refund.updated`, `refund.failed`, `charge.refunded`, `charge.dispute.created`, `charge.dispute.closed`, plus subscription lifecycle events.
- **Sandbox:** Test card `4242 4242 4242 4242`; rejects live/test key prefix mismatch (`sk_*`/`rk_*`/`pk_*`) on save.

### PayPal
**Alias:** `paypal` · **Subscriptions:** `ISubscriptionPaymentProvider` · **Vaulting:** `RequiresProviderCustomerId = false` · **SDK:** `PayPalServerSDK 2.4.0`

- **Config:** `clientId`*, `clientSecret`*, `webhookId`*, `brandName` (opt, max 127 chars), `captureMode` (opt: `CAPTURE` default or `AUTHORIZE`).
- **Methods (`Widget`):** `paypal` (Express; dynamic shipping/tax updates patch PayPal orders via `POST /api/merchello/checkout/paypal/patch-order`), `paylater` (non-express; not offered for subscription baskets).
- **Webhooks:** `/umbraco/merchello/webhooks/payments/paypal` — `CHECKOUT.ORDER.APPROVED`, `PAYMENT.AUTHORIZATION.CREATED`/`VOIDED`, `PAYMENT.CAPTURE.COMPLETED`/`DENIED`/`DECLINED`/`REFUNDED`/`REVERSED`, `PAYMENT.REFUND.FAILED`, `INVOICING.INVOICE.PAID`/`CANCELLED`, `CUSTOMER.DISPUTE.CREATED`/`RESOLVED`, `PAYMENT.SALE.COMPLETED`/`REFUNDED`/`REVERSED`, plus `BILLING.SUBSCRIPTION.*`.
- **Notes:** Uses PayPal Server SDK (Orders V2, Payments V2 incl. `VoidPaymentAsync`, Invoicing V2 for Payment Links, Vault V3 `payment_source.paypal.vault_id`). Test with a Merchant app + Sandbox Buyer at `developer.paypal.com`.

### Braintree
**Alias:** `braintree` · **Subscriptions:** `ISubscriptionPaymentProvider` · **Vaulting:** `RequiresProviderCustomerId = true` · **SDK:** `Braintree 5.42.0` + `braintree-web 3.148.0`

- **Config:** `merchantId`*, `publicKey`*, `privateKey`*, `merchantAccountId` (opt), `merchantAccountIdsByCurrency` (opt; required for multi-currency, e.g. `USD:store_usd,GBP:store_gbp` or JSON map), `googleMerchantId` (opt; Google Pay & Wallet Console Merchant ID for production Google Pay), `captureMode` (opt: `automatic` default or `manual`), `requireThreeDSecure` (opt; a card entered at checkout is only charged after 3D Secure, whatever payment method the browser names. Later charges to a saved card and subscription renewals are not checked again).
- **Methods:** `cards` (`HostedFields` + 3DS 2.0); **Express `Widget`:** `paypal`, `applepay` (Apple developer setup), `googlepay`, `venmo` (`US` mobile); **EU `Widget`:** `ideal` (`NL`), `bancontact` (`BE`), `eps` (`AT`), `p24` (`PL`), always settled immediately. Only `cards` is offered for subscription baskets.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/braintree` (`bt_signature`/`bt_payload` form-encoded) — `TransactionSettled`, `TransactionSettlementDeclined`, `DisputeOpened`/`Accepted`/`AutoAccepted`/`Expired`/`Lost`/`Won`, `LocalPaymentCompleted`/`Reversed`/`Expired`, `RefundFailed`, and `Subscription*` events.
- **Saved cards:** charging one needs a Braintree account that supports API request keys, because a repeated request could otherwise charge the card twice. If yours does not, Merchello refuses the charge. Ask Braintree to enable them.
- **Sandbox:** `sandbox.braintreegateway.com`, test card `4111 1111 1111 1111`; link a PayPal sandbox account before enabling PayPal.

### WorldPay
**Alias:** `worldpay` · Access Worldpay [Payments API](https://docs.worldpay.com/access/products/payments) (`POST /api/payments`, version `2024-06-01`; `try.access.worldpay.com` / `access.worldpay.com`)

- **Config:** `serviceKey`* (Basic Auth user), `clientKey`* (Basic Auth password), `merchantEntity`* (e.g. `default`), `merchantId`* (`AccessCheckoutIdentity`), `webhookSecret`* (HMAC-SHA256 `Event-Signature` — **fails closed if omitted**), `captureMode` (opt: `automatic` default or `manual`), `mismatchAction` (opt: `accept` default, `cancelSecurityCode` or `cancelAny`), `countryCode` (opt ISO-2 override), `narrativeLine1` (opt statement text, max 24 chars; accents and symbols WorldPay does not accept are removed), `appleMerchantId`, `appleMerchantDomain` (defaults to Store `WebsiteUrl` host), `applePayMerchantCertPem` / `applePayMerchantKeyPem` (Apple Pay mTLS merchant identity cert & key), `googleMerchantId` (WorldPay gateway ID), `googlePayBusinessMerchantId` (Google Pay & Wallet Console production ID), `defaultCurrency` (default `GBP`).
- **Before you start:** ask your WorldPay Implementation Manager to confirm that your account can use the Payments API with integrated 3D Secure. Card checkout needs an HTTPS site (`localhost` is exempt). To test 3D Secure challenges in Chrome, use a public HTTPS address such as a tunnel: Chrome can stop the bank's page from returning to `localhost`.
- **Capture:** `automatic` takes a payment the bank approved even when the security code or address does not match, as WorldPay recommends. Set `mismatchAction` to `cancelSecurityCode` or `cancelAny` (security code or address) to cancel those payments instead. Address checks often fail for genuine shoppers, especially outside the UK and US. Use `manual` to review payments before taking the money.
- **Methods:** `cards` (`HostedFields` + 3DS2; split-origin SPAs must set **Store Website URL** so `/api/merchello/checkout/worldpay/3ds-return` targets the SPA via `postMessage` and set `window.MerchelloPayment.apiBaseUrl`), `applepay` (Express `Widget`, direct Apple mTLS validation at `POST /api/merchello/checkout/worldpay/apple-pay-validate`), `googlepay` (Express `Widget`; express checkout has no 3D Secure step, so a wallet card that needs one is asked to pay by card instead).
- **Webhooks:** `/umbraco/merchello/webhooks/payments/worldpay` (`Event-Signature: {keyId}/SHA256/{hex}` + `eventDetails.type`) — `authorized`, `sentForSettlement`, `sentForRefund`, `refunded`, `cancelled`, `refused`, `error`, `expired`, `chargedBack`, `refundFailed`. If you set up the webhook before `error` and `expired` were added to this list, add them in the WorldPay dashboard.
- **Lost answers:** when a connection drops during a payment, Merchello asks WorldPay what became of it. If WorldPay does not know yet, the webhook settles it. For a payment that Merchello only knows from the webhook, a capture, cancellation or refund needs a link that WorldPay gives on request. If there is none, nothing is changed and Merchello asks you to use the WorldPay dashboard.
- **Payments from 2.14.2, 3.14.2, 4.14.1 or earlier** are captured, cancelled and refunded with WorldPay's Card Payments API, which took them. Keep it enabled for your account until those payments can no longer be refunded. The transaction ID of a newer payment starts with `api:`.
- **Chargebacks:** `chargedBack` counts as a lost dispute. WorldPay sends no event when the money comes back.
- **Cancelled for a mismatch:** the customer sees a decline and can pay again. With automatic capture, the order is not marked paid on `authorized` alone, because WorldPay can still cancel the payment. `sentForSettlement` marks it paid.
- **Two payments for one order:** both are recorded, and the invoice gets a note to refund one.
- **Sandbox:** Cards `4000 0000 0000 2701` (paid without a challenge; billing name `REFUSED` declines), `4000 0000 0000 2503` (3DS challenge, then paid), `4000 0000 0000 2370` (3DS challenge fails), `4000 0000 0000 2925` (3DS fails without a challenge).

### Amazon Pay
**Alias:** `amazonpay` · Amazon Pay Checkout API v2 (`Amazon.Pay.API.SDK 2.8.0`)

- **Config:** `publicKeyId`* (`SANDBOX-*`/`LIVE-*`, validated against Test Mode), `privateKey`* (PEM), `storeId`*, `region`* (`NA`, `EU`, or `JP`), `captureMode` (opt: `AuthorizeWithCapture` default or `Authorize`), `snsTopicArn` (opt; restricts AWS SNS IPN notifications to a specific topic ARN).
- **Methods:** `amazonpay` (`Redirect`, `CheckoutMode.ProcessOrder` with `ChargeAmount` and per-attempt `x-amz-pay-idempotency-key`). Allowlist `https://your-site.com/checkout/return`.
- **Lifecycle & Webhooks:** Supports full/partial gateway **Refunds** (`CreateRefund`), **Auth & Capture** (`CaptureCharge`), **Void** (`CancelCharge`), and AWS SNS X.509 RSA-verified **IPN Webhooks** (enforcing `sns.*.amazonaws.com` certificate host, a 4-hour `Timestamp` window that covers Amazon's retries, and optional `snsTopicArn`) at `/umbraco/merchello/webhooks/payments/amazonpay` (`CHARGE` `CAPTURED`/`AUTHORIZED`/`DECLINED`/`CANCELED`, `REFUND` `REFUNDED`/`DECLINED`).

### Shop Pay
**Alias:** `shoppay` · Shopify Commerce Components (`2026-10`; `shop-pay-payment-request.js`, `shoppay-payment-adapter.js`)

- **Config:** `shopDomain`* (`your-store.myshopify.com`), `shopId`*, `clientId`*, `storefrontAccessToken`*, `adminAccessToken` (opt; `read_orders`/`write_orders` required for gateway refunds & refund webhook order resolution), `webhookSecret` (opt; verifies `X-Shopify-Hmac-Sha256` and requires matching `X-Shopify-Shop-Domain` whenever `shopDomain` is configured), `apiVersion` (default `2026-10`).
- **Methods:** `shoppay` (`Widget`, non-express). Shopify authorizes the payment after checkout submits it, so the order is confirmed by the `orders/paid` webhook. Shopify has no webhook for a payment that fails: the Shop Pay window tells the customer, and the invoice stays unpaid.
- **Admin API Access Token (`adminAccessToken`):** optional for checkout, but required for Backoffice refunds and refund/dispute webhook enrichment. Synchronous charges and `orders/paid` webhooks reconcile automatically via the per-session `sourceIdentifier` (and Shopify order ID when `adminAccessToken` is set); for older custom adapters that omit `sourceIdentifier` without an `adminAccessToken`, a webhook arriving first leaves a staff note so you can verify in Shopify.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/shoppay` — `orders/paid`, `orders/cancelled`, `refunds/create`, `disputes/create`, `disputes/update`.
- **Refunds and disputes made in Shopify:** these only name the Shopify order. Merchello finds the payment by the order of its `orders/paid` webhook, or else asks Shopify. If Shopify does not answer, Merchello asks for the webhook again. If Shopify no longer accepts your `adminAccessToken`, a refund or dispute of an order that Merchello does not know is not recorded, only logged, and **Merchello → Health Checks** shows an error: enter a new token, and check in Shopify whether refunds or disputes were missed.

## European & Regional Gateways

### Mollie
**Alias:** `mollie` · Mollie Payments API v2

- **Config:** `apiKey`* (`test_*`/`live_*`, validated against Test Mode), `profileId` (opt; OAuth/Org tokens only—omitted automatically for standard `test_`/`live_` API keys), `webhookSigningSecret` (opt; Next-Gen `X-Mollie-Signature` HMAC-SHA256 with secret-rotation support—omit for Classic fetch-verified `id=tr_*`/`pl_*`), `captureMode` (`automatic` default, or `manual` applied to capturable methods).
- **Methods (`Redirect`):** `mollie` (shown; all profile methods); hidden shortcuts: `creditcard`, `ideal`, `bancontact`, `klarna`, `banktransfer`, `eps`, `przelewy24`. Supports Auth & Capture, Void (`/release-authorization`), Full/Partial Refunds, Payment Links (`PATCH archived: true` fallback), and chargebacks: Mollie takes the money at once, so a chargeback counts as lost, and as won when Mollie reverses it. iDEAL, Bancontact, EPS, and bank transfer only accept EUR; Przelewy24 accepts EUR and PLN.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/mollie` (or `/{storeKey}`). Sandbox checkout offers click-to-test **Paid / Failed / Canceled**.

### TrueLayer
**Alias:** `truelayer` · TrueLayer Payments API v3 (Hosted Payment Page, ES512 request signing)

- **Config:** `clientId`* (`sandbox-*` in Test Mode, validated on save), `clientSecret`*, `signingKeyId`* (`kid`), `privateKey`* (EC P-521 PEM), `merchantAccountId` (opt; auto-resolved by currency), `accountHolderName` (opt), `returnUri` (opt; sent exactly as entered), `settlementTrigger` (opt: `settled` default, or `executed` to mark orders paid before funds reach your Merchant Account).
- **Methods:** `pay-by-bank` (`Redirect`). Accepts GBP, EUR, PLN, and NOK, subject to the Merchant Accounts on your TrueLayer contract. Hidden for subscription baskets. Customers need an email address or an international-format phone number.
- **Return URI:** Register `https://your-site.com/checkout/return` in the TrueLayer Console. It must match exactly. If a banking app returns the customer in a different browser, checkout tells them not to pay again and the webhook completes the order.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/truelayer` (or `/{storeKey}`), verified with the ES512 `Tl-Signature` header against TrueLayer's published keys: `payment_settled`, `payment_executed`, `payment_creditable`, `payment_failed`, `refund_executed`, `refund_failed`, `payment_reversed` (TrueLayer sent a settled payment back; it is recorded as a refund).

### Quickpay
**Alias:** `quickpay` · Quickpay API v10 (`Accept-Version: v10`, `?synchronized` capture/cancel/refund)

- **Config:** `apiKey`* (API User Basic Auth), `privateKey`* (`QuickPay-Checksum-Sha256` verification), `autoCapture` (default `true`), `language` (default `en`), `paymentMethods` (opt CSV filter). Rejects `test_mode: true` transactions when running in Live Mode.
- **Methods (`Redirect`):** `quickpay` (shown); hidden shortcuts: `creditcard`, `mobilepay`, `klarna`, `viabill`. Supports Auth & Capture, Void (`/cancel?synchronized`), Full/Partial Refunds, Payment Links (with `callback_url`), and dispute callbacks. Quickpay does not report how a dispute ends, so it stays open in Merchello: look in the Quickpay manager. Klarna payments include the order's basket.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/quickpay` (or `/{storeKey}`, passed automatically via `callback_url` on public HTTPS stores).

### Revolut
**Alias:** `revolut` · Revolut Merchant API (`2026-10-06`; `sandbox-merchant.revolut.com` in Test Mode)

- **Config:** `secretKey`* (`sk_sandbox_*` vs live `sk_*`, validated against Test Mode), `webhookSigningSecret` (opt, `wsk_*`; `Revolut-Signature` + `Revolut-Request-Timestamp` HMAC-SHA256 with 5-minute replay window & rotation), `captureMode` (`automatic` default, or `manual`), `apiVersion` (default `2026-10-06`).
- **Methods (`Redirect`):** `revolut` (Revolut Pay, cards, Apple Pay, Google Pay). Supports Auth & Capture, Void (`/cancel`), Full/Partial Refunds (checking `payments[].decline_reason`), and Payment Links.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/revolut` (or `/{storeKey}`) — `ORDER_COMPLETED`, `ORDER_AUTHORISED`, `ORDER_PAYMENT_DECLINED`, `ORDER_PAYMENT_FAILED`, `ORDER_CANCELLED`, `ORDER_FAILED`, `DISPUTE_ACTION_REQUIRED`, `DISPUTE_UNDER_REVIEW`, `DISPUTE_WON`, `DISPUTE_LOST` (correlating via `merchant_order_data.reference`). `ORDER_FAILED` also reports refunds that fail after Revolut accepted them.

### Buckaroo
**Alias:** `buckaroo` · Buckaroo JSON API (`testcheckout.buckaroo.nl/json/` / `checkout.buckaroo.nl/json/`)

- **Config:** `websiteKey`*, `secretKey`* (HMAC-SHA256 request signing & native push validation), `culture` (opt, default `nl-NL`, e.g. `nl-BE`, `en-US`), `captureMode` (opt: `automatic` default or `manual`).
- **Methods (`Redirect`):** `buckaroo` (shown); hidden shortcuts: `ideal`, `bancontact`, `sepadirectdebit`, `afterpay` (Riverty), `creditcard` (`ServicesSelectableByClient` Visa/Mastercard/Amex/Maestro, immediate Pay), and individual card shortcuts `visa`, `mastercard`, `amex` (supporting manual Authorize/Capture). Supports Auth & Capture, Void (`CancelAuthorize`), and Full/Partial Refunds. Riverty needs the customer's birth date, which Buckaroo's page asks for. Partial captures of a Riverty payment are not supported by Riverty without order lines, so capture those in full.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/buckaroo` — strictly validates native Buckaroo `Authorization: hmac {websiteKey}:{base64}:{nonce}:{timestamp}` push headers (`190` completed/authorized, `490` failed, refunds).

### Nets Easy (Nexi)
**Alias:** `nets-easy` · Nets Easy / Nexi API v1 (`test.api.dibspayment.eu/v1/` / `api.dibspayment.eu/v1/`)

- **Config:** `secretKey`* (`test-secret-key-*`/`live-secret-key-*`, validated against Test Mode), `checkoutKey` (opt), `webhookSecret`* (8–32 alphanumeric `[a-zA-Z0-9]` shared secret verified in constant time via `Authorization` header), `termsUrl` (opt), `autoCharge` (default `true`).
- **Methods (`Redirect`):** `nets-easy` (shown); hidden shortcuts: `dankort`, `vipps`, `mobilepay`, `swish` (mapped to `paymentMethodsConfiguration` when the order's currency suits the method; otherwise the page shows every method). Supports full/partial Auth & Capture (with `orderItems`), Void (`/cancels`), and Full/Partial Refunds (with `orderItems` & `Idempotency-Key`).
- **Webhooks:** `/umbraco/merchello/webhooks/payments/nets-easy` — registered per payment (`payment.reservation.created.v2`, `payment.charge.created.v2`, `payment.charge.failed`, `payment.refund.completed`, `payment.refund.failed`, `payment.cancel.created`).

### Opayo (Elavon / SagePay)
**Alias:** `opayo` · Opayo Pi API v1 (`sandbox.opayo.eu.elavon.com/api/v1/` / `live.opayo.eu.elavon.com/api/v1/`)

- **Config:** `vendorName`*, `integrationKey`*, `integrationPassword`*, `captureMode` (opt: `Payment` default or `Deferred`).
- **Methods (`HostedFields`):** `opayo` (shown; `GB`/`IE` Visa/Mastercard/Maestro via `opayo-1.2.40.js` Drop-in + `opayo-payment-adapter.js` — fails closed if the Drop-in SDK cannot load to preserve PCI SAQ A — `POST /api/v1/transactions` with a `vendorTxCode` that stays the same when one payment is retried, so Opayo refuses to charge it twice, and 3DSv2 challenge modal returning via `/api/merchello/checkout/opayo/3ds-return`; split-origin SPAs must set **Store Website URL** and `window.MerchelloPayment.apiBaseUrl`). Supports Deferred capture (`release`), Void (`abort`/`void`), and Full/Partial Refunds (with mandatory `currency`).
- **Webhooks:** None. Opayo Pi v1 answers each request directly and never calls back, so if a connection drops mid-payment, check the transaction in **MyOpayo** before asking the customer to pay again. The invoice note gives the `vendorTxCode` or transaction ID to search for (see [Unconfirmed payments](payment-system-overview.md#unconfirmed-payments)).

### Kustom (Klarna Checkout)
**Alias:** `kustom` · Kustom Checkout v3 + Hosted Payment Page v1 + Order Management v1 (`api.playground.kustom.co` / `api.kustom.co`)

- **Config:** `username`* (UID), `password`*, `webhookSecret`* (Standard Webhooks `whsec_*` signing secret), `termsUrl` (opt).
- **Methods (`Redirect`):** `kustom-checkout`; shoppers choose card, bank, pay later or financing on the Kustom page. The earlier options `pay-now`, `pay-later` and `slice-it` opened the same page and are gone. If you offered only one of those, checkout keeps offering Kustom with that option's name, fee and position until you change it. Chains `POST /checkout/v3/orders` → `POST /hpp/v1/sessions` for a hosted `redirect_url`, calls mandatory `/ordermanagement/v1/orders/{id}/acknowledge`, and supports Auth & Capture, Void (`/cancel`), and Full/Partial Refunds.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/kustom` — verifies Standard Webhooks headers (`webhook-id`, `webhook-timestamp`, `webhook-signature`) for portal webhooks (`order.created`, `capture.created`, `refund.created`). Kustom's checkout callbacks are unsigned, so Merchello registers them per payment with a private token in the URL. Every callback is checked against the order held by Kustom. Changing the API credentials invalidates the callback URLs of payments still in progress.

### Klarna Payments (Direct)
**Alias:** `klarna` · Direct Klarna Payments API v1 + Hosted Payment Page v1 + Order Management v1

- **Config:** `username`*, `password`*, `region` (opt: `EU` default, `NA`, or `OC`), `webhookSecret`* (`Klarna-Signature` HMAC-SHA256), `autoCapture` (opt: `false` default or `true`).
- **Methods (`Redirect`):** `klarna-pay-later` (shown); hidden shortcuts: `klarna-pay-now`, `klarna-pay-in-3`, `klarna-financing`. Chains `POST /payments/v1/sessions` → `POST /hpp/v1/sessions` for a hosted `redirect_url` (plus `authorization_token` order exchange), and supports Auth & Capture, Void (`/cancel`), and Full/Partial Refunds.
- **Webhooks:** `/umbraco/merchello/webhooks/payments/klarna` — Merchello registers Klarna's unsigned hosted-page and `FRAUD_RISK_*` callbacks per payment with a private token in the URL, verifies `Klarna-Signature` on signed events, and checks both against the order held by Klarna. Orders under fraud review stay pending until Klarna decides. Changing the API credentials invalidates the callback URLs of payments still in progress.

## Built-In Internal & Offline Providers

### Gift Card
**Alias:** `gift-card` · Zero config ([`GiftCardPaymentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/BuiltIn/GiftCardPaymentProvider.cs))

- **Behaviour:** `DirectForm` (hidden from standard list; applied via split-tender checkout or `giftCardCode`/`giftCardPin`). Sets `SupportsPartialPayments = true`, matches invoice currency, and compensates debited cards if a paired primary gateway charge fails. Full/partial refunds credit back via `IGiftCardService.RefundToGiftCardAsync` (reactivating unexpired `Depleted` cards). See [Gift Cards](../products/gift-cards.md).

### Zero-Value (No Payment Required)
**Alias:** `zero` · Zero config ([`ZeroPaymentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/BuiltIn/ZeroPaymentProvider.cs))

- **Behaviour:** Internal `DirectForm` provider used automatically when checkout total equals `0` (100% discounts, free items, or full gift-card coverage). Tamper-guarded server-side: rejects any non-zero amount in both `CreatePaymentSessionAsync` and `ProcessPaymentAsync`. No refunds, webhooks, links, or vaulting.

### Manual / Purchase Order
**Alias:** `manual` · Zero config, auto-enabled on install ([`ManualPaymentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/BuiltIn/ManualPaymentProvider.cs))

- **Methods (`DirectForm`):** `manual` (hidden in checkout; backoffice recording for cash/check/bank transfer) and `purchaseorder` (shown in checkout; stores PO number on `Invoice.PurchaseOrder`, adds customer-visible note, sets `SkipPaymentRecording = true` so invoice stays unpaid until settled). Form values return on `PaymentResult.ProviderData`. Refund recording only.

*Fields marked `*` are required.*

## Next Steps

- [Payment System Overview](payment-system-overview.md) · [Refunds](refunds.md) · [Payment Links & Reminders](payment-links.md) · [Saved Payment Methods](saved-payment-methods.md) · [Express Checkout](../checkout/express-checkout.md) · [Creating Payment Providers](../extending/creating-payment-providers.md)
