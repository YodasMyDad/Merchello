# Built-in Payment Providers

Merchello includes ten payment providers discovered automatically by `ExtensionManager` and configured under **Settings > Payment Providers**. For internal provider mechanics (hosted fields, webhooks, vaulting, express checkout, payment links), see [Checkout & Payments Architecture](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/subsystems/checkout-and-payments.md). To build your own, see [Creating Payment Providers](../extending/creating-payment-providers.md).

!!! warning "Alias stability"
    A provider's `Alias` is immutable — it is used in webhook URLs, stored settings, and `Payment.PaymentProviderAlias`. Never change it after deployment.

## Provider Comparison

Capabilities from each provider's `PaymentProviderMetadata` and `GetAvailablePaymentMethods()`:

| Feature | Stripe | PayPal | Amazon Pay | Braintree | WorldPay | Mollie | Quickpay | Revolut | Shop Pay | Manual |
|---------|--------|--------|------------|-----------|----------|--------|----------|---------|----------|--------|
| Credit/Debit Cards | Yes | No | No | Yes | Yes | Yes | Yes | Yes | No | No |
| PayPal | Yes (Express) | Yes | No | Yes | No | Via Hosted | No | No | No | No |
| Apple Pay | Yes | No | No | Yes | Yes | Via Hosted | No | Via Hosted | No | No |
| Google Pay | Yes | No | No | Yes | Yes | No | No | Via Hosted | No | No |
| Refunds | Yes | Yes | **No** | Yes | Yes | Yes | Yes | Yes | Yes | Yes (recording) |
| Partial Refunds | Yes | Yes | **No** | Yes | Yes | Yes | Yes | Yes | Yes | Yes (recording) |
| Auth & Capture | Yes | Yes | No | Yes | Yes | Yes | Yes | Yes | No | No |
| Webhooks | Required | Required | No | Required | Required | Required | Required | Required | Required | No |
| Payment Links | Yes | Yes | No | No | No | Yes | Yes | Yes | No | No |
| Saved Methods (Vaulting) | Yes | Yes | No | Yes | **No** | No | No | No | No | No |
| Purchase Orders | No | No | No | No | No | No | No | No | No | Yes |

## Stripe

**Alias:** `stripe` — supports cards (`HostedFields` or `Redirect`), express wallets (`Widget`), full/partial refunds, auth & capture, payment links (Stripe Payment Links API), and vaulting (`RequiresProviderCustomerId = true`).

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
| `link` | `Widget` | Express checkout — Link by Stripe |
| `amazonpay` | `Widget` | Express checkout — Amazon Pay via Stripe |
| `paypal` | `Widget` | Express checkout — PayPal via Stripe |
| `klarna` | `Widget` | Express checkout — Klarna Buy Now, Pay Later |

## PayPal

**Alias:** `paypal` — uses PayPal Server SDK (Orders V2 / Payments V2) with `Widget` buttons, full/partial refunds, auth & capture, payment links (PayPal Invoicing V2 API), and vaulting (`RequiresProviderCustomerId = false`).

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

**Alias:** `amazonpay` — uses Amazon Pay API v2 Checkout Sessions with `Redirect` integration (`amazonpay` method).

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

**Alias:** `braintree` — supports cards (`HostedFields` with 3D Secure), express wallets and EU local payment methods (`Widget`), full/partial refunds, auth & capture, and vaulting (`RequiresProviderCustomerId = true`).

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
| `paypal` | `Widget` | Express — PayPal via Braintree |
| `applepay` | `Widget` | Express — Apple Pay (requires Apple developer setup) |
| `googlepay` | `Widget` | Express — Google Pay |
| `venmo` | `Widget` | Express — Venmo (`US` only) |
| `ideal` | `Widget` | iDEAL (`NL`) |
| `bancontact` | `Widget` | Bancontact (`BE`) |
| `sepa` | `Widget` | SEPA Direct Debit (`EU`) |
| `eps` | `Widget` | eps (`AT`) |
| `p24` | `Widget` | Przelewy24 (`PL`) |

## WorldPay

**Alias:** `worldpay` — Access Worldpay REST API supporting cards (`HostedFields` via Access Checkout SDK with 3D Secure), Apple Pay and Google Pay (`Widget`), full/partial refunds, and auth & capture. Does not support payment links or vaulting.

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `serviceKey` | Yes | Basic Auth username (from WorldPay Implementation Manager) |
| `clientKey` | Yes | Basic Auth password (from WorldPay Implementation Manager) |
| `merchantEntity` | Yes | Entity for billing/reporting (e.g., `default`) |
| `merchantId` | Yes | `AccessCheckoutIdentity` for the Checkout SDK |
| `narrativeLine1` | No | Statement descriptor (max 25 chars) |
| `appleMerchantId` | No | Apple Pay Merchant ID |
| `googleMerchantId` | No | Google Pay Gateway Merchant ID |
| `defaultCurrency` | No | Default currency code (default: `GBP`) |

### Webhook Setup

Request webhook setup through your WorldPay Implementation Manager:

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/worldpay`
- **Events:** `authorized`, `sentForSettlement`, `refused`, `refundFailed`

### Payment Methods

| Alias | Integration | Notes |
|-------|-------------|-------|
| `cards` | `HostedFields` | Access Checkout SDK with 3D Secure |
| `applepay` | `Widget` | Express — uses `POST /api/merchello/checkout/worldpay/apple-pay-validate` |
| `googlepay` | `Widget` | Express — Google Pay SDK |

## Mollie

**Alias:** `mollie` — uses the Mollie Payments API v2 with `Redirect` integration (hosted checkout plus optional method-specific shortcuts), full/partial refunds, auth & capture (`captureMode`), payment links, and dual Classic (`application/x-www-form-urlencoded` fetch-verified) + Next-Gen (`X-Mollie-Signature` HMAC-SHA256) webhooks.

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

**Alias:** `quickpay` — uses Quickpay Payment API v10 (`Accept-Version: v10`) with `Redirect` Payment Window (`POST /payments` + `PUT /payments/{id}/link`), full/partial refunds, auth & capture (`autoCapture`), payment links, and `QuickPay-Checksum-Sha256` HMAC-SHA256 callback verification.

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

**Alias:** `revolut` — uses the Revolut Merchant API (`Revolut-Api-Version: 2025-12-04`) with `Redirect` Hosted Checkout (supporting Revolut Pay, Cards, Apple Pay, and Google Pay), full/partial refunds, auth & capture (`captureMode`), payment links, and `Revolut-Signature` + `Revolut-Request-Timestamp` HMAC-SHA256 webhook verification (with 5-minute replay tolerance and secret rotation support).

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

## Shop Pay (Shopify Commerce Components)

**Alias:** `shoppay` — integrates the [Shop Pay Component](https://shopify.dev/docs/api/commerce-components/pay) (`shop-pay-payment-request.js`) via Shopify Storefront GraphQL (`shopPayPaymentRequestSessionCreate` / `shopPayPaymentRequestSessionSubmit`), Admin GraphQL (`shopPayPaymentRequestReceipt` / `refundCreate`), a built-in checkout widget adapter (`shoppay-payment-adapter.js`), and `X-Shopify-Hmac-Sha256` webhook verification.

### Configuration Fields

| Key | Required | Description |
|-----|----------|-------------|
| `shopDomain` | Yes | Shopify conduit store domain (`your-store.myshopify.com`) |
| `shopId` | Yes | Numeric Shopify Shop ID for `window.ShopPay.PaymentRequest.configure` |
| `clientId` | Yes | Shop Pay Client ID |
| `storefrontAccessToken` | Yes | Storefront GraphQL API access token |
| `adminAccessToken` | No | Admin GraphQL API access token (required for gateway refunds) |
| `webhookSecret` | No | Shopify App Client Secret for `X-Shopify-Hmac-Sha256` verification |
| `apiVersion` | No | Shopify GraphQL API version (default: `2025-10`) |

### Webhook Setup

- **Endpoint:** `https://your-site.com/umbraco/merchello/webhooks/payments/shoppay`
- **Topics:** `orders/paid`, `orders/cancelled`, `refunds/create`

## Manual Payment

**Alias:** `manual` ([`ManualPaymentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/BuiltIn/ManualPaymentProvider.cs)) — auto-enabled on install with no configuration required. Supports full/partial refund recording (accounting only); no auth/capture, webhooks, payment links, or vaulting.

| Alias | Integration | Checkout Visibility | Behavior |
|-------|-------------|---------------------|----------|
| `manual` | `DirectForm` | Hidden (`ShowInCheckoutByDefault = false`) | Backoffice recording of cash, check, bank transfer, or other offline payments |
| `purchaseorder` | `DirectForm` | Shown | Collects PO number, saves it to `Invoice.PurchaseOrder`, adds a customer-visible invoice note, and sets `SkipPaymentRecording = true` (leaving the invoice unpaid until payment is recorded manually) |

Form field values are returned on `PaymentResult.ProviderData` at processing time (not stored as a column on `Payment`).

## Creating a Custom Provider

Extend `PaymentProviderBase` — `ExtensionManager` discovers it automatically and adds it to the backoffice. See [Creating Payment Providers](../extending/creating-payment-providers.md).

```csharp
public class MyGatewayProvider : PaymentProviderBase
{
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = "mygateway",
        DisplayName = "My Gateway",
        Description = "Accept payments via My Gateway",
        SupportsRefunds = true
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "card",
            DisplayName = "Credit Card",
            IntegrationType = PaymentIntegrationType.Redirect
        }
    ];

    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request, CancellationToken ct = default)
        => /* Create gateway session and return Redirect/HostedFields/Widget/DirectForm result */;

    public override Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request, CancellationToken ct = default)
        => /* Verify payment with gateway and return PaymentResult */;
}
```
