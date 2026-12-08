---
description: Compare Merchello's 17 built-in payment providers (including Buckaroo, Nets Easy, Opayo, Kustom, Standalone Klarna, Gift Card, and Zero-Value Checkout), configure credentials and webhooks, and go live.
---

# Built-in Payment Providers

Merchello ships with **17 built-in payment providers** discovered automatically by `ExtensionManager` and managed in the backoffice under **Merchello > Providers > Payments**. You can run multiple providers side-by-side—for example, Stripe for cards/wallets alongside PayPal, Buckaroo/Nets Easy/Opayo/Kustom/Klarna for regional EU methods, Gift Card split-tender, Zero-Value (`$0`) free checkout, and Manual Purchase Orders—and optionally configure fixed or percentage **Payment Method Fees** (`PaymentFeeType`) per method.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/providers/payments</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Built-In Payment Providers in Merchello Backoffice](../assets/screenshots/backoffice-providers-payments.png){ loading=lazy }

<figcaption><strong>Built-In Gateways:</strong> Install and configure WorldPay, Stripe, Shop Pay, Revolut, PayPal, Braintree, Mollie, Quickpay, Amazon Pay, and Manual Payment from one unified workspace.</figcaption>
</figure>

!!! warning "Alias stability"
    A provider's `Alias` is immutable. It is used in webhook URLs (`/umbraco/merchello/webhooks/payments/{alias}`), stored settings, and `Payment.PaymentProviderAlias`. Never rename it after deployment.

## Choosing a Payment Provider

Not sure where to start? Pick the provider that matches your target regions and checkout features:

| Provider | Best For | Key Strengths |
|----------|----------|---------------|
| **[Stripe](#stripe)** | Best all-rounder for most stores | Embedded cards, Apple Pay, Google Pay, Link, Klarna, payment links, card vaulting, and effortless local testing with the Stripe CLI. |
| **[PayPal](#paypal)** | Global consumer wallet & Pay Later | High buyer trust worldwide; pairs cleanly alongside Stripe or another card gateway. Supports refunds, payment links, and vaulting. |
| **[Braintree](#braintree)** | Unified PayPal + Venmo + cards | Single gateway for cards (3DS), PayPal, Venmo (US), Apple/Google Pay, EU local methods (iDEAL, Bancontact, SEPA, eps, P24), and vaulting. |
| **[WorldPay](#worldpay)** | UK & European enterprise acquiring | Access Worldpay hosted card fields with 3DS, Apple Pay, Google Pay, and auth/capture backed by a dedicated Implementation Manager. |
| **[Mollie](#mollie)** | Benelux & European local methods | Quick onboarding for iDEAL, Bancontact, Klarna, SEPA Bank Transfer, EPS, Przelewy24, cards, payment links, and simple `test_*` sandbox keys. |
| **[Quickpay](#quickpay)** | Nordics & Northern Europe | Popular Nordic acquirer hub with MobilePay, ViaBill, Klarna, cards, and payment links. |
| **[Revolut](#revolut)** | Revolut Pay + cards/wallets | Hosted checkout with Revolut Pay, cards, Apple Pay, and Google Pay, plus refunds and payment links. |
| **[Shop Pay](#shop-pay-shopify-commerce-components)** | Stores using Shopify Commerce Components | Fast Shop Pay wallet widget backed by your Shopify conduit store. |
| **[Amazon Pay](#amazon-pay)** | Buyers who prefer their Amazon account | Familiar redirect checkout using the buyer's Amazon account (no gateway refunds or webhooks). |
| **[Manual Payment](#manual-payment)** | B2B Purchase Orders & offline payments | Auto-enabled on install; lets B2B buyers submit a PO number at checkout and staff record cash, check, or bank transfers. |
| **Buckaroo (`buckaroo`)** | Netherlands &amp; Belgium | iDEAL, Bancontact, SEPA Direct Debit, Riverty/AfterPay, and Cards with HMAC-SHA256 request signing and push webhook validation. |
| **Nets Easy / Nexi (`nets-easy`)** | Nordics (DK, NO, SE, FI) | Hosted Checkout with Cards, Dankort, Vipps, MobilePay, Swish, auth/capture, refunds, and webhook authorization verification. |
| **Opayo / Elavon (`opayo`)** | UK &amp; Ireland | Opayo Pi API v1 cards, Apple Pay, PayPal, deferred capture release instructions, refunds, and HMAC-SHA256 webhooks. |
| **Kustom (`kustom`)** | Nordics &amp; EU (formerly Klarna Checkout) | Kustom Checkout v3 + Order Management v1 (`kustom-checkout`, `pay-now`, `pay-later`, `slice-it`) across EU &amp; NA regions. |
| **Standalone Klarna (`klarna`)** | Direct Klarna API (EU, NA, OC) | Direct Klarna Payments v1 + Order Management (`klarna-pay-later`, `klarna-pay-now`, `klarna-pay-in-3`, `klarna-financing`). |
| **Gift Card (`gift-card`)** | Split-tender gift card &amp; store credit | Automatic redemption of [Gift Cards](../products/gift-cards.md) alongside any gateway or as 100% tender. |
| **Zero-Value Checkout (`zero`)** | `$0` free orders &amp; 100%-discounted carts | Server-verified tamper-guarded completion when basket total equals `0` (zero external gateway call required). |

## Feature Comparison

Capabilities declared by each provider's `PaymentProviderMetadata` and `GetAvailablePaymentMethods()`:

| Feature | Stripe | PayPal | Amazon Pay | Braintree | WorldPay | Mollie | Quickpay | Revolut | Shop Pay | Manual |
|---------|--------|--------|------------|-----------|----------|--------|----------|---------|----------|--------|
| Credit/Debit Cards | Yes | No | No | Yes | Yes | Yes | Yes | Yes | No | No |
| PayPal | Yes (Express) | Yes | No | Yes | No | Via Hosted | No | No | No | No |
| Apple Pay | Yes | No | No | Yes | Yes | Via Hosted | No | Via Hosted | No | No |
| Google Pay | Yes | No | No | Yes | Yes | No | No | Via Hosted | No | No |
| Refunds | Yes | Yes | **No** | Yes | Yes | Yes | Yes | Yes | Yes* | Yes (recording) |
| Partial Refunds | Yes | Yes | **No** | Yes | Yes | Yes | Yes | Yes | Yes* | Yes (recording) |
| Auth & Capture | Yes | Yes | No | Yes | Yes | Yes | Yes | Yes | No | No |
| Webhooks | Required | Required | No | Required | Required | Required | Required | Required | Required | No |
| Payment Links | Yes | Yes | No | No | No | Yes | Yes | Yes | No | No |
| Saved Methods (Vaulting) | Yes | Yes | No | Yes | **No** | No | No | No | No | No |
| Purchase Orders | No | No | No | No | No | No | No | No | No | Yes |

*\*Shop Pay gateway refunds require an `adminAccessToken` with `read_orders` and `write_orders` scopes.*

## Step-by-Step Setup, Sandbox Testing & Going Live

Follow this sequence for any payment provider so you never test against real cards or miss a webhook:

1. **Open the provider and read its built-in guide:** Go to **Merchello > Providers > Payments**, locate the provider, and click the **Setup Instructions** (`?`) button for provider-specific portal steps and test card numbers.
2. **Configure in Test Mode first:** Click **Configure**, keep **Test Mode** (`IsTestMode`) enabled, and paste your sandbox/test credentials (such as Stripe `sk_test_*`/`pk_test_*` or Mollie `test_*`). Credentials marked sensitive are encrypted at rest and masked in the UI. For **Stripe** and **Mollie**, Merchello validates key prefixes against **Test Mode** on save and rejects live/test mismatches automatically.
3. **Choose payment methods and preview checkout:** Toggle the provider on (**In Checkout**), click **Methods** to enable, rename, or reorder individual methods (cards, Apple Pay, PayPal, local redirects), and inspect the live **Checkout Preview** panel at the bottom of the Payments view.
4. **Verify in the built-in Test modal & wire local webhooks:** Click **Test** on the provider card to run safe backoffice tests across its tabs:
   - **Session / Payment / Express:** verifies API authentication and lets you run a test checkout session or card/wallet tokenization without leaving Umbraco.
   - **Webhooks:** uses **Simulate Webhook** templates to verify your local signature and order reconciliation flow.
   - **Payment Links / Vault:** tests link generation and saved-method setup on supported providers.
   - To receive *real* sandbox webhooks on `localhost`, forward events using the provider's CLI (e.g., `stripe listen --forward-to https://localhost:<port>/umbraco/merchello/webhooks/payments/stripe`) or a temporary HTTPS tunnel (Visual Studio Dev Tunnels, Cloudflare Tunnel, or ngrok).
5. **Confirm Return and Cancel URLs:** Redirect-based providers send customers back to `/checkout/return` (success/completion) and `/checkout/cancel` (abandoned payment). If your gateway portal requires allowlisting return URLs (such as Amazon Pay), register your storefront's full HTTPS `/checkout/return` URL.

!!! tip "Going Live Checklist"
    Before turning off **Test Mode** on production (see also the full [Go-Live Checklist](../getting-started/go-live-checklist.md)):

    - **Swap credentials:** Replace sandbox keys with production keys and verify the store currency matches your merchant account.
    - **Register production webhooks:** Create a live webhook endpoint pointing to `https://your-site.com/umbraco/merchello/webhooks/payments/{alias}` and paste the **production** signing secret into Merchello.
    - **Uncheck Test Mode:** Open **Configure**, uncheck **Test Mode**, and save (Merchello blocks saving Stripe `*_test_*` or Mollie `test_*` keys when Test Mode is off, and vice versa).
    - **Run a real end-to-end penny test:** Complete one low-value live order, confirm the webhook marks the invoice **Paid**, and issue a full refund from **Merchello > Orders** to verify refunds work too.

---

## Stripe

**Alias:** `stripe`

- **Best for:** Most ecommerce stores needing embedded cards, Apple Pay, Google Pay, Klarna, payment links, and card vaulting in one gateway.
- **Sandbox notes:** Toggle **Test mode** in the Stripe Dashboard, use `pk_test_*` / `sk_test_*`, and test cards like `4242 4242 4242 4242`. Merchello enforces key consistency on save; `sk_live_`/`rk_live_`/`pk_live_` keys are rejected while **Test Mode** is on, and `sk_test_`/`rk_test_`/`pk_test_` keys are rejected while **Test Mode** is off. Use `stripe listen --forward-to https://localhost:<port>/umbraco/merchello/webhooks/payments/stripe` for local webhooks.

Supports cards (`HostedFields` or `Redirect`), express wallets (`Widget`), full/partial refunds, auth & capture, payment links (Stripe Payment Links API), and vaulting (`RequiresProviderCustomerId = true`).

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `secretKey` | Yes | Stripe Secret Key (`sk_test_*` or `sk_live_*`) |
| `publishableKey` | Yes | Stripe Publishable Key (`pk_test_*` or `pk_live_*`) |
| `webhookSecret` | Yes | Webhook Signing Secret (`whsec_*`) |

### Webhook Setup

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/stripe` (Stripe Dashboard → **Developers > Webhooks**)
- **Events:** `checkout.session.completed`, `payment_intent.succeeded`, `payment_intent.payment_failed`, `charge.refunded`, `charge.dispute.created`

### Payment Methods

| Alias | Integration | Notes |
|-------|-------------|-------|
| `cards-elements` | `HostedFields` | Unified Payment Element (default when `methodAlias` is omitted) |
| `cards-hosted` | `HostedFields` | Individual card number/expiry/CVC fields with per-field styling |
| `cards` | `Redirect` | Stripe Checkout hosted page |
| `applepay` | `Widget` | Express checkout (requires Stripe domain verification) |
| `googlepay` | `Widget` | Express checkout (Chrome/Android) |
| `link` | `Widget` | Express checkout: Link by Stripe |
| `amazonpay` | `Widget` | Express checkout: Amazon Pay via Stripe |
| `paypal` | `Widget` | Express checkout: PayPal via Stripe |
| `klarna` | `Widget` | Express checkout: Klarna Buy Now, Pay Later |

## PayPal

**Alias:** `paypal`

- **Best for:** Global stores wanting trusted PayPal Checkout and Pay Later installment buttons alongside a card gateway.
- **Sandbox notes:** Create a **Merchant** app under **Sandbox** at [developer.paypal.com](https://developer.paypal.com) and sign into checkout using a Sandbox Buyer account from **Sandbox > Accounts**.

Uses the PayPal Server SDK (Orders V2 / Payments V2) with `Widget` buttons, full/partial refunds, auth & capture, payment links (PayPal Invoicing V2 API), and vaulting (`RequiresProviderCustomerId = false`).

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `clientId` | Yes | PayPal REST API Client ID |
| `clientSecret` | Yes | PayPal REST API Client Secret |
| `webhookId` | Yes | PayPal Webhook ID (signature verification) |
| `brandName` | No | Brand name displayed on PayPal checkout (max 127 chars) |

### Webhook Setup

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/paypal` (PayPal Developer Dashboard → **My Apps & Credentials > Webhooks**)
- **Events:** `CHECKOUT.ORDER.APPROVED`, `PAYMENT.CAPTURE.COMPLETED`, `PAYMENT.CAPTURE.DENIED`, `PAYMENT.CAPTURE.REFUNDED`

### Payment Methods

| Alias | Integration | Express | Notes |
|-------|-------------|---------|-------|
| `paypal` | `Widget` | Yes | Standard PayPal Buttons |
| `paylater` | `Widget` | No | PayPal Pay Later installments |

## Amazon Pay

**Alias:** `amazonpay`

- **Best for:** Stores with high Amazon Prime customer overlap wanting a quick redirect wallet option.
- **Sandbox notes:** Generate Sandbox keys in the Amazon Pay developer portal, keep **Test Mode** enabled, and allowlist `https://your-site.com/checkout/return`.

Uses Amazon Pay API v2 Checkout Sessions with `Redirect` integration (`amazonpay` method).

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `publicKeyId` | Yes | Amazon Pay Public Key ID |
| `privateKey` | Yes | Amazon Pay Private Key (PEM format) |
| `storeId` | Yes | Amazon Pay Store ID |
| `region` | Yes | `NA` (North America), `EU` (Europe), or `JP` (Japan) |

Configure `https://your-site.com/checkout/return` as an allowed return URL in the Amazon Pay developer portal.

!!! note "No gateway refunds, webhooks, or vaulting"
    Process Amazon Pay refunds in the Amazon Pay dashboard, then record them in Merchello via [Recording a Manual Refund](refunds.md#recording-a-manual-refund).

## Braintree

**Alias:** `braintree`

- **Best for:** Merchants consolidating cards, PayPal, Venmo (US), Apple/Google Pay, and EU local payment methods under one PayPal-owned account with card vaulting.
- **Sandbox notes:** Create a free sandbox at [sandbox.braintreegateway.com](https://sandbox.braintreegateway.com), copy keys from **Settings > API**, and test with card `4111 1111 1111 1111`. Link a PayPal sandbox account in Braintree before enabling PayPal via Braintree.

Supports cards (`HostedFields` with 3D Secure), express wallets and EU local payment methods (`Widget`), full/partial refunds, auth & capture, and vaulting (`RequiresProviderCustomerId = true`).

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `merchantId` | Yes | Braintree Merchant ID |
| `publicKey` | Yes | Braintree Public Key |
| `privateKey` | Yes | Braintree Private Key |
| `merchantAccountId` | No | Specific Merchant Account ID for multi-currency |

### Webhook Setup

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/braintree` (Braintree Control Panel → **Settings > Webhooks**)
- **Events:** `TransactionSettled`, `TransactionSettlementDeclined`, `DisputeOpened`, `DisputeLost`, `DisputeWon`, plus `LocalPaymentCompleted`, `LocalPaymentReversed`, `LocalPaymentExpired` when using EU local methods

### Payment Methods

| Alias | Integration | Region / Notes |
|-------|-------------|----------------|
| `cards` | `HostedFields` | Credit/debit cards with 3D Secure |
| `paypal` | `Widget` | Express: PayPal via Braintree |
| `applepay` | `Widget` | Express: Apple Pay (requires Apple developer setup) |
| `googlepay` | `Widget` | Express: Google Pay |
| `venmo` | `Widget` | Express: Venmo (`US` only) |
| `ideal` | `Widget` | iDEAL (`NL`) |
| `bancontact` | `Widget` | Bancontact (`BE`) |
| `sepa` | `Widget` | SEPA Direct Debit (`EU`) |
| `eps` | `Widget` | eps (`AT`) |
| `p24` | `Widget` | Przelewy24 (`PL`) |

## WorldPay

**Alias:** `worldpay`

- **Best for:** UK and European enterprises with an existing Access Worldpay acquiring contract requiring embedded 3D Secure cards plus Apple Pay and Google Pay.
- **Sandbox notes:** Request Access Worldpay try-environment credentials (`https://try.access.worldpay.com/`) from your Implementation Manager and test with `4444 3333 2222 1111` (standard) or `4000 0000 0000 1091` (3DS challenge).

Access Worldpay REST API supporting cards (`HostedFields` via Access Checkout SDK with 3D Secure), Apple Pay and Google Pay (`Widget`), full/partial refunds, and auth & capture. Does not support payment links or vaulting.

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `serviceKey` | Yes | Basic Auth username (from WorldPay Implementation Manager) |
| `clientKey` | Yes | Basic Auth password (from WorldPay Implementation Manager) |
| `merchantEntity` | Yes | Entity for billing/reporting (e.g., `default`) |
| `merchantId` | Yes | `AccessCheckoutIdentity` for the Checkout SDK |
| `webhookSecret` | Yes (for webhooks) | Shared secret or HMAC signing key for authenticating incoming webhooks (**required**; webhooks fail closed if omitted) |
| `narrativeLine1` | No | Statement descriptor (max 25 chars) |
| `appleMerchantId` | No | Apple Pay Merchant ID |
| `appleMerchantDomain` | No | Verified storefront domain for Apple Pay (defaults to your Store `WebsiteUrl` host) |
| `googleMerchantId` | No | Google Pay Gateway Merchant ID |
| `defaultCurrency` | No | Default currency code (default: `GBP`) |

!!! warning "Webhook secret fails closed"
    WorldPay webhook validation rejects all incoming webhooks if `webhookSecret` is empty. Configure a shared secret or HMAC signing key with your WorldPay Implementation Manager before enabling webhooks.

### Webhook Setup

Request webhook setup through your WorldPay Implementation Manager:

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/worldpay`
- **Events:** `authorized`, `sentForSettlement`, `refused`, `refundFailed`

### Payment Methods

| Alias | Integration | Notes |
|-------|-------------|-------|
| `cards` | `HostedFields` | Access Checkout SDK with 3D Secure (for split-origin headless SPAs, set your SPA origin as **Store Website URL** under **Merchello > Settings > Store** so `/api/merchello/checkout/worldpay/3ds-return` targets it with `postMessage`, and set `window.MerchelloPayment.apiBaseUrl` if reusing the built-in adapter) |
| `applepay` | `Widget` | Express: uses `POST /api/merchello/checkout/worldpay/apple-pay-validate` |
| `googlepay` | `Widget` | Express: Google Pay SDK |

## Mollie

**Alias:** `mollie`

- **Best for:** Benelux and European storefronts needing iDEAL, Bancontact, Klarna, SEPA, EPS, and Przelewy24 with quick setup and payment links.
- **Sandbox notes:** Copy your `test_*` key from **Developers > API keys** in the Mollie Dashboard. Merchello enforces key consistency on save; `live_*` keys are rejected while **Test Mode** is on, and `test_*` keys are rejected while **Test Mode** is off. Mollie's test checkout screen lets you click **Paid**, **Failed**, or **Canceled** without entering card details.

Uses the Mollie Payments API v2 with `Redirect` integration (hosted checkout plus optional method-specific shortcuts), full/partial refunds, auth & capture (`captureMode`), payment links, and dual Classic (`application/x-www-form-urlencoded` fetch-verified) + Next-Gen (`X-Mollie-Signature` HMAC-SHA256) webhooks.

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `apiKey` | Yes | Mollie API key (`test_*` or `live_*`) |
| `profileId` | No | Optional Mollie website profile ID (`pfl_*`) |
| `webhookSigningSecret` | No | Signing secret for Mollie Next-Gen JSON webhooks (`X-Mollie-Signature`); leave blank for classic fetch-verified webhooks |
| `captureMode` | No | `automatic` (default) or `manual` |

### Webhook Setup

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/mollie`
- Classic webhooks send `id=tr_*` (verified by fetching the payment directly from Mollie's API); Next-Gen webhooks verify `X-Mollie-Signature`.

### Payment Methods

| Alias | Integration | Default Visibility | Notes |
|-------|-------------|--------------------|-------|
| `mollie` | `Redirect` | Shown | All payment methods enabled on the Mollie profile |
| `creditcard`, `ideal`, `bancontact`, `klarna`, `banktransfer`, `eps`, `przelewy24` | `Redirect` | Hidden by default | Optional method-specific redirect shortcuts |

## Quickpay

**Alias:** `quickpay`

- **Best for:** Danish, Nordic, and Northern European merchants needing MobilePay, ViaBill, Klarna, and local acquiring through Quickpay.
- **Sandbox notes:** Generate an API User key and copy your Account Private Key from Quickpay Manager (**Settings > Integration**), keep **Test Mode** enabled, and enable Quickpay's test acquirer for sandbox card tests.

Uses Quickpay Payment API v10 (`Accept-Version: v10`) with `Redirect` Payment Window (`POST /payments` + `PUT /payments/{id}/link`), full/partial refunds, auth & capture (`autoCapture`), payment links, and `QuickPay-Checksum-Sha256` HMAC-SHA256 callback verification.

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `apiKey` | Yes | Quickpay API User key (HTTP Basic Auth) |
| `privateKey` | Yes | Account private key for `QuickPay-Checksum-Sha256` callback verification |
| `autoCapture` | No | Automatically capture funds on authorization (default: `true`) |
| `language` | No | Payment window language code (default: `en`) |
| `paymentMethods` | No | Optional comma-separated Quickpay payment method filter |

### Webhook Setup

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/quickpay` (sent automatically via `callback_url` on public HTTPS stores)

### Payment Methods

| Alias | Integration | Default Visibility | Notes |
|-------|-------------|--------------------|-------|
| `quickpay` | `Redirect` | Shown | Quickpay Payment Window (cards & local methods) |
| `creditcard`, `mobilepay`, `klarna`, `viabill` | `Redirect` | Hidden by default | Optional method-specific redirect shortcuts |

## Revolut

**Alias:** `revolut`

- **Best for:** UK/EU merchants using Revolut Business who want Revolut Pay alongside cards, Apple Pay, and Google Pay on a single hosted checkout with payment links.
- **Sandbox notes:** Create a sandbox merchant account at [sandbox-business.revolut.com](https://sandbox-business.revolut.com), copy the sandbox secret key from **Merchant > APIs**, and keep **Test Mode** enabled so Merchello targets `sandbox-merchant.revolut.com`.

Uses the Revolut Merchant API (`Revolut-Api-Version: 2025-12-04`) with `Redirect` Hosted Checkout (supporting Revolut Pay, Cards, Apple Pay, and Google Pay), full/partial refunds, auth & capture (`captureMode`), payment links, and `Revolut-Signature` + `Revolut-Request-Timestamp` HMAC-SHA256 webhook verification (with 5-minute replay tolerance and secret rotation support).

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `secretKey` | Yes | Revolut Merchant API secret key (sandbox or production based on Test Mode) |
| `webhookSigningSecret` | No | Webhook signing secret (`wsk_*`) for `Revolut-Signature` verification |
| `captureMode` | No | `automatic` (default) or `manual` |
| `apiVersion` | No | Revolut API version header (default: `2025-12-04`) |

### Webhook Setup

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/revolut`
- **Events:** `ORDER_COMPLETED`, `ORDER_AUTHORISED`, `ORDER_PAYMENT_DECLINED`, `ORDER_PAYMENT_FAILED`, `ORDER_CANCELLED`

### Payment Methods

| Alias | Integration | Express | Default Visibility | Notes |
|-------|-------------|---------|--------------------|-------|
| `revolut` | `Redirect` | No | Shown | Revolut Hosted Checkout (Revolut Pay, cards, Apple Pay, Google Pay) |

## Shop Pay (Shopify Commerce Components)

**Alias:** `shoppay`

- **Best for:** Enterprise merchants running Shopify Commerce Components who want to offer Shop Pay wallet checkout on an Umbraco storefront.
- **Sandbox notes:** Test with a Shopify development/conduit store and Bogus/test gateway enabled in Shopify Payments; supply `adminAccessToken` if you also want to test refunds from Merchello.

Integrates the [Shop Pay Component](https://shopify.dev/docs/api/commerce-components/pay) (`shop-pay-payment-request.js`) via Shopify Storefront GraphQL (`shopPayPaymentRequestSessionCreate` / `shopPayPaymentRequestSessionSubmit`), Admin GraphQL (`shopPayPaymentRequestReceipt` / `refundCreate`), a built-in checkout widget adapter (`shoppay-payment-adapter.js`), and `X-Shopify-Hmac-Sha256` webhook verification.

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `shopDomain` | Yes | Shopify conduit store domain (`your-store.myshopify.com`) |
| `shopId` | Yes | Numeric Shopify Shop ID for `window.ShopPay.PaymentRequest.configure` |
| `clientId` | Yes | Shop Pay Client ID |
| `storefrontAccessToken` | Yes | Storefront GraphQL API access token |
| `adminAccessToken` | No | Admin GraphQL API access token (`read_orders`, `write_orders`; required for gateway refunds) |
| `webhookSecret` | No | Shopify App Client Secret for `X-Shopify-Hmac-Sha256` verification |
| `apiVersion` | No | Shopify GraphQL API version (default: `2025-10`) |

### Webhook Setup

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/shoppay`
- **Topics:** `orders/paid`, `orders/cancelled`, `refunds/create`

### Payment Methods

| Alias | Integration | Express | Default Visibility | Notes |
|-------|-------------|---------|--------------------|-------|
| `shoppay` | `Widget` | No | Shown | Embedded Shop Pay wallet button using `shop-pay-payment-request.js` |

## Manual Payment

**Alias:** `manual`

- **Best for:** B2B stores accepting Purchase Orders on net terms, plus recording offline cash, check, or bank transfer payments in the backoffice.
- **Sandbox notes:** Auto-enabled on install with zero configuration, useful for testing end-to-end checkout and fulfilment flows before connecting an external gateway.

Implemented in [`ManualPaymentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/BuiltIn/ManualPaymentProvider.cs). Supports full/partial refund recording (accounting only); no auth/capture, webhooks, payment links, or vaulting.

### Payment Methods

| Alias | Integration | Checkout Visibility | Behavior |
|-------|-------------|---------------------|----------|
| `manual` | `DirectForm` | Hidden (`ShowInCheckoutByDefault = false`) | Backoffice recording of cash, check, bank transfer, or other offline payments |
| `purchaseorder` | `DirectForm` | Shown | Collects PO number, saves it to `Invoice.PurchaseOrder`, adds a customer-visible invoice note, and sets `SkipPaymentRecording = true` (leaving the invoice unpaid until payment is recorded manually) |

Form field values are returned on `PaymentResult.ProviderData` at processing time (not stored as a column on `Payment`).

## Need Another Gateway?

Merchello discovers custom `IPaymentProvider` implementations automatically via `ExtensionManager` and adds them to **Merchello > Providers > Payments**. See [Creating Payment Providers](../extending/creating-payment-providers.md) for a complete implementation guide.

## Next Steps

- [Payment System Overview](payment-system-overview.md): lifecycle, status math, and idempotency
- [Refunds](refunds.md): backoffice and API refunds across all 10 providers
- [Payment Links and Invoice Reminders](payment-links.md): collecting unpaid invoices
- [Saved Payment Methods](saved-payment-methods.md): card vaulting with Stripe, PayPal, and Braintree
- [Express Checkout](../checkout/express-checkout.md): wiring Apple Pay, Google Pay, and PayPal buttons
