---
description: Build a custom Merchello payment provider extending PaymentProviderBase, integrate HostedFields/Widget adapters, handle webhooks idempotently, and test in Backoffice.
---

# Creating Custom Payment Providers

Extend [`PaymentProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/PaymentProviderBase.cs) and implement 4 abstract members: `Metadata`, `GetAvailablePaymentMethods()`, `CreatePaymentSessionAsync()`, and `ProcessPaymentAsync()`. Discovery, `pluginAssemblies`, and constructor-injection rules follow [Extension Manager](extension-manager.md).

## Provider Lifecycle

```text
1. ConfigureAsync(config)            -> Loads decrypted backoffice settings & initializes client.
2. GetAvailablePaymentMethods()      -> Exposes methods to Backoffice & checkout.
3. CreatePaymentSessionAsync(req)    -> Creates gateway session for invoice (amount & currency locked).
4. Browser / Gateway UI              -> Redirect URL, SDK+Adapter (HostedFields/Widget), or inline FormFields.
5. Confirmation (Sync + Async)       -> ProcessPaymentAsync() + ValidateWebhookAsync()/ProcessWebhookAsync().
```

!!! tip "Synchronous confirmation + webhooks"
    For card/wallet gateways, treat webhooks as the authoritative fallback if shoppers close their tab before returning. Merchello deduplicates sync confirmation and webhooks via `TransactionId` and `WebhookEventId`.

## Minimal Skeleton

```csharp
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;

public class AcmePaymentProvider : PaymentProviderBase
{
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = "acme", // Unique, immutable — stored on Payment & webhook routes
        DisplayName = "Acme Payments",
        Description = "Accept payments via Acme gateway",
        Icon = "icon-credit-card",
        SupportsRefunds = false,
        SupportsPartialRefunds = false,
        RequiresWebhook = false
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new() { Alias = "card", DisplayName = "Credit Card", IntegrationType = PaymentIntegrationType.Redirect,
                MethodType = PaymentMethodTypes.Cards, DefaultSortOrder = 10, ShowInCheckoutByDefault = true }
    ];

    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request, CancellationToken ct = default)
    {
        // request.Amount & request.Currency are already in locked invoice currency
        var baseUrl = (Configuration?.IsTestMode ?? true) ? "https://sandbox.acme.com" : "https://pay.acme.com";
        var url = $"{baseUrl}/checkout?amount={request.Amount}&currency={request.Currency}&returnUrl={Uri.EscapeDataString(request.ReturnUrl)}";
        return Task.FromResult(PaymentSessionResult.Redirect(url, Guid.NewGuid().ToString("N")));
    }

    public override Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request, CancellationToken ct = default)
        => Task.FromResult(PaymentResult.Completed(request.RedirectParams?.GetValueOrDefault("transactionId") ?? "", request.Amount ?? 0m));
}
```

## Metadata & Integration Types

### `PaymentProviderMetadata`

| Property | Default | Purpose |
| --- | --- | --- |
| `Alias` / `DisplayName` *(required)* | — | Immutable key (routing/storage/`WebhookPath`: `/umbraco/merchello/webhooks/payments/{Alias}`) and UI label |
| `Icon` / `IconHtml` | `null` | Umbraco icon class or SVG (`IconHtml` wins) |
| `Description` / `SetupInstructions` | `null` | Provider summary & Backoffice Markdown instructions |
| `SupportsRefunds` / `SupportsPartialRefunds` | `true` / `true` | Refund capability flags |
| `SupportsAuthAndCapture` | `false` | Enables `CapturePaymentAsync()` |
| `RequiresWebhook` | `false` | Indicates webhook setup is required |
| `SupportsPaymentLinks` | `false` | Enables `CreatePaymentLinkAsync()` / `DeactivatePaymentLinkAsync()` |
| `SupportsPartialPayments` | `false` | Enables partial / split-tender payments against an invoice (e.g. gift card balance applied alongside a card or PayPal payment) |
| `SupportsVaultedPayments` / `RequiresProviderCustomerId` | `false` / `false` | Enables saving/charging vaulted methods (and whether gateway requires a customer ID, e.g. Stripe/Braintree) |

### Payment Methods & Integration Types

Set `PaymentMethodDefinition.MethodType` using `PaymentMethodTypes` (`Cards`, `ApplePay`, `GooglePay`, `AmazonPay`, `PayPal`, `Link`, `BuyNowPayLater`, `BankTransfer`, `Venmo`, `Manual`) so duplicate methods across enabled providers deduplicate cleanly by `SortOrder` (omit or use a unique string to opt out).

| `PaymentIntegrationType` | Checkout UI | `ProcessPaymentRequest` Input | `PaymentSessionResult` Factory |
| --- | --- | --- | --- |
| `Redirect` | External hosted page | `RedirectParams` | `PaymentSessionResult.Redirect(...)` |
| `HostedFields` | Provider SDK iframes | `PaymentMethodToken` | `PaymentSessionResult.HostedFields(...)` |
| `Widget` | Embedded SDK widget/button | `AuthorizationToken` | `PaymentSessionResult.Widget(...)` |
| `DirectForm` | Inline HTML form fields (deferring invoice creation by default; set `RequiresInvoiceBeforeSession = true` for invoice-bound instructions such as crypto or bank references) | `FormData` | `PaymentSessionResult.DirectForm(...)` |

## Frontend Adapters (`HostedFields` & `Widget`)

Return `PaymentSessionResult.HostedFields(providerAlias, methodAlias, adapterUrl, jsSdkUrl, sdkConfig, clientSecret, sessionId)` (or `.Widget(...)`). Checkout's `PaymentHost` loads `javaScriptSdkUrl` + `adapterUrl` and resolves `window.MerchelloPaymentAdapters["{providerAlias}:{methodAlias}"]` (fallback `window.MerchelloPaymentAdapters["{providerAlias}"]`). Express buttons register on `window.MerchelloExpressAdapters["{providerAlias}"]` (or `"{providerAlias}:{methodAlias}"`).

```javascript
(function () {
  window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
  let el = null;
  window.MerchelloPaymentAdapters["acme:card"] = {
    async render(container, session, checkout) {
      el = window.AcmeSdk.createCardElement(session.sdkConfiguration.publishableKey);
      el.mount(container);
    },
    async submit(invoiceId, options) {
      const { token, error } = await el.tokenize();
      if (error) return { success: false, errorMessage: error.message };
      const res = await fetch("/api/merchello/checkout/process-payment", {
        method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ invoiceId, providerAlias: "acme", methodAlias: "card", paymentMethodToken: token,
          savePaymentMethod: options.savePaymentMethod, setAsDefaultMethod: options.setAsDefaultMethod, idempotencyKey: options.idempotencyKey })
      });
      return res.json();
    },
    async teardown() { el?.unmount(); el = null; }
  };
})();
```

### Adapters with their own pay button

A widget that charges from its own button or window must tell the checkout, so nothing else can be charged at the same time. The third argument of `render` has these methods:

```javascript
async function onPayClick(checkout) {
  // Saves what the shopper typed and checks the total. False means: do not charge.
  if (!(await checkout.flushPendingCheckoutData())) return;
  if (!checkout.beginExternalSubmit()) return; // Another payment is running
  const paymentId = checkout.externalSubmitId;
  try {
    await openPaymentWindow();
  } catch {
    checkout.endExternalSubmit(paymentId); // The shopper can pay again
  }
}
```

`paymentId` is optional. With it, a window that closes late does nothing when the shopper has started another payment. Without it, the payment that is running ends. Older checkout versions have no `externalSubmitId`; the call then works as before.

Ship adapters as standalone IIFE bundles at stable unhashed URLs (`/_content/YourLib/...` or `/App_Plugins/...`); see [Checkout Frontend Asset Pipeline](../advanced/checkout-asset-pipeline.md).

## Configuration Fields & Reading Settings

Override `GetConfigurationFieldsAsync()` using `ConfigurationFieldType` (`Text`, `Password`, `Textarea`, `Checkbox`, `Select`, `Url`, `Number`, `Currency`, `Percentage`, plus `TaxGroupMapping` for tax). `IsSensitive = true` fields are encrypted at rest via `IProviderSettingsProtector`.

```csharp
public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(CancellationToken ct = default)
    => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
    [
        new() { Key = "secretKey", Label = "Secret Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
        new() { Key = "captureMode", Label = "Capture", FieldType = ConfigurationFieldType.Select, DefaultValue = "automatic",
                Options = [new() { Value = "automatic", Label = "Immediate" }, new() { Value = "manual", Label = "Authorize only" }] }
    ]);
```

`PaymentProviderBase.ConfigureAsync()` populates `Configuration` — override after `await base.ConfigureAsync(configuration, ct)` to initialize clients. Read values via `Configuration?.GetValue("key", default)`, `GetInt("key", 3)`, `GetBool("key", false)`, and `Configuration?.IsTestMode ?? true`.

## Webhooks, Idempotency & Multi-Currency

Inbound webhooks hit `POST /umbraco/merchello/webhooks/payments/{providerAlias}` (or store-scoped `/{providerAlias}/{storeKey}`; [`PaymentWebhookController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentWebhookController.cs)). Merchello rate-limits, calls `ValidateWebhookAsync(payload, headers, ct)`, then `ProcessWebhookAsync(payload, headers, ct)` returning `WebhookProcessingResult.Successful(eventType, transactionId, invoiceId, amount)` (or `.Duplicate(transactionId)`). Return `.Failure(message)` or throw when your side can't process a genuine webhook, for example because a look-up failed: Merchello answers `500` and the gateway sends it again. Returning `false` from `ValidateWebhookAsync` answers `400`, which many gateways never retry. Map refunds that fail after being accepted to `WebhookEventType.RefundFailed`, with the refund's ID as the transaction ID.

!!! warning "Idempotency & Multi-Currency (Critical)"
    - **`Payment.IdempotencyKey`:** `PaymentIdempotencyService` enforces DB-backed dedup + 5-min in-flight markers. Always forward `ProcessPaymentRequest.IdempotencyKey` and `RefundRequest.IdempotencyKey` to your gateway unmodified.
    - **Unknown outcomes:** Return `PaymentResult.TransientFailure(message)` whenever you can't tell whether the customer was charged (timeouts, lost connections, 5xx, unreadable responses). Checkout then keeps gift card holds and tells the customer not to pay again. Use `PaymentResult.Failed(...)` only for a definite decline or a request the gateway rejected.
    - **`Payment.WebhookEventId`:** Controller derives `webhookEventId` from `WebhookProcessingResult.EventId` (fallback `{EventType}:{TransactionId}`) and deduplicates via `GetPaymentByTransactionIdAsync()` and `PaymentService`. Always return a stable `EventId` / `TransactionId`.
    - **Locked invoice currency:** Never charge from display amounts. Charge `PaymentRequest.Amount` in `PaymentRequest.Currency` (using `ICurrencyService.ToMinorUnits()`). If the gateway settles in another currency, set `SettlementCurrency`, `SettlementExchangeRate`, and `SettlementAmount` on `PaymentResult` / `WebhookProcessingResult`.

## Optional Capabilities & Backoffice Testing

Override these virtual methods on `PaymentProviderBase` (and enable matching `Metadata` flags):

| Capability | Methods & Key Result Types |
| --- | --- |
| **Auth & Capture / Void** | `CapturePaymentAsync(string transactionId, decimal? amount, ct)` (plus optional `currencyCode` overload); `VoidPaymentAsync(string transactionId, ct)` → `PaymentVoidResult` |
| **Refunds** | `RefundPaymentAsync(RefundRequest, ct)` → `RefundResult.Successful(refundId, amount)` / `.Failure(msg)` |
| **Express Checkout** | `GetExpressCheckoutClientConfigAsync(methodAlias, amount, currency, ct)` → `ExpressCheckoutClientConfig?`; `ProcessExpressCheckoutAsync(ExpressCheckoutRequest, ct)` |
| **Vaulted Payments** | `CreateVaultSetupSessionAsync(VaultSetupRequest, ct)` → `VaultSetupResult`; `ConfirmVaultSetupAsync(VaultConfirmRequest, ct)`; `ChargeVaultedMethodAsync(ChargeVaultedMethodRequest, ct)` → `PaymentResult`; `DeleteVaultedMethodAsync(providerMethodId, providerCustomerId, ct)` |
| **Payment Links** | `CreatePaymentLinkAsync(PaymentLinkRequest, ct)` → `PaymentLinkResult.Created(url, linkId, expiresUtc)`; `DeactivatePaymentLinkAsync(providerLinkId, ct)` |
| **Webhook Simulation** | `GetWebhookEventTemplatesAsync(ct)` → `IReadOnlyList<WebhookEventTemplate>`; `GenerateTestWebhookPayloadAsync(TestWebhookParameters, ct)` → `(string Payload, IDictionary<string, string> Headers)` |

### Companion Capability Interfaces (Non-Breaking)

To keep `IPaymentProvider` 100% non-breaking for third-party providers, advanced gateway capabilities are opt-in companion interfaces implemented alongside `PaymentProviderBase`:

- **[`ISubscriptionPaymentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Subscriptions/Providers/Interfaces/ISubscriptionPaymentProvider.cs)** (`Merchello.Core.Subscriptions.Providers.Interfaces`): Adds provider-managed recurring billing (`SubscriptionCapabilities`, `CreateSubscriptionAsync`, `CancelSubscriptionAsync`, plus default-interface methods for `PauseSubscriptionAsync`, `ResumeSubscriptionAsync`, `UpdateSubscriptionQuantityAsync`, `GetProviderSubscriptionAsync`, `CreateCustomerPortalSessionAsync`, `SkipNextBillingAsync`, and `UpdateSubscriptionPaymentMethodAsync`). Implemented by Stripe, PayPal, and Braintree.
- **[`IPaymentSessionVaultUpdateProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentSessionVaultUpdateProvider.cs)** (`Merchello.Core.Payments.Providers.Interfaces`): Adds `UpdatePaymentSessionVaultAsync(PaymentSessionVaultUpdateRequest, ct)` so checkout can toggle *"Save this payment method"* on an existing, unconfirmed payment session without reloading the provider's hosted form (and wiping typed card details). Implementations **must** verify the session belongs to `request.InvoiceId`. Implemented by Stripe.

**Backoffice Test Tools (Merchello → Configuration → Providers → Payments):** **Test** runs `CreatePaymentSessionAsync()` + `ProcessPaymentAsync()` against a test amount; **Simulate Webhook** invokes your templates/generator locally without a public tunnel.

## Common Mistakes to Avoid

- **Changing `Metadata.Alias` post-deployment:** Orphans `ProviderConfiguration`, `Payment`, `SavedPaymentMethod`, and webhook routes.
- **Ignoring `Configuration.IsTestMode`:** Always switch endpoints or validate key prefixes so staging never hits live gateways.
- **Charging display amounts / dropping `IdempotencyKey`:** Charge `request.Amount`/`Currency` and forward `IdempotencyKey`.
- **Per-request mutable fields:** Instances are cached across concurrent requests by `PaymentProviderManager`; keep only thread-safe config/clients initialized in `ConfigureAsync()`.

## Reference Implementations & Contracts

- **Built-in providers:** [Manual](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/BuiltIn/ManualPaymentProvider.cs) (`DirectForm`) · [Stripe](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Stripe/StripePaymentProvider.cs) (Elements, Checkout, webhooks, refunds, auth/capture, vaulting, links) · [PayPal](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/PayPal/PayPalPaymentProvider.cs) (Redirect/Widget) · [Braintree](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Braintree/BraintreePaymentProvider.cs) (HostedFields, Express, vaulting) · [WorldPay](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/WorldPay/WorldPayPaymentProvider.cs) (HostedFields, 3DS, Apple/Google Pay) · [Amazon Pay](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/AmazonPay/AmazonPayPaymentProvider.cs) (Checkout Session v2) · [Mollie](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Mollie/MolliePaymentProvider.cs) (EU, classic/Next-Gen webhooks) · [Quickpay](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Quickpay/QuickpayPaymentProvider.cs) (v10 HMAC) · [Revolut](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Revolut/RevolutPaymentProvider.cs) (Merchant API) · [Shop Pay](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/ShopPay/ShopPayPaymentProvider.cs) (Widget/GraphQL)
- **Contracts:** [IPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentProvider.cs) · [PaymentProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/PaymentProviderBase.cs) · [PaymentProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/PaymentProviderMetadata.cs)
- **Related:** [Extension Manager](extension-manager.md) · [Checkout Asset Pipeline](../advanced/checkout-asset-pipeline.md) · [Payment System Overview](../payments/payment-system-overview.md) · [Webhook API](../api/webhook-api.md)
