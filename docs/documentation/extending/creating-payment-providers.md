---
description: Build a custom Merchello payment provider by extending PaymentProviderBase, integrating HostedFields or Widget adapters, handling webhooks idempotently, and testing in the backoffice.
---

# Creating Custom Payment Providers

Extend [`PaymentProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/PaymentProviderBase.cs) and implement 4 abstract members (`Metadata`, `GetAvailablePaymentMethods()`, `CreatePaymentSessionAsync()`, `ProcessPaymentAsync()`). Merchello discovers your provider via [Extension Manager](extension-manager.md) (pass `pluginAssemblies` to `AddMerchello()` if the provider lives in a separate class library).

## Provider Lifecycle

Every checkout payment follows this sequence across server and browser:

```text
1. ConfigureAsync(configuration)
     -> Merchello loads saved backoffice settings (decrypted) and initializes the provider.
2. GetAvailablePaymentMethods()
     -> Returns the method definitions shown in backoffice settings and checkout.
3. CreatePaymentSessionAsync(PaymentRequest)
     -> Called when checkout starts a payment session for an invoice (amount & currency already locked).
     -> Returns PaymentSessionResult (Redirect, HostedFields, Widget, or DirectForm).
4. Client UI / Gateway Interaction
     -> Redirect: browser navigates to RedirectUrl and returns to /checkout/return.
     -> HostedFields / Widget: PaymentHost loads JavaScriptSdkUrl + AdapterUrl and renders the UI.
     -> DirectForm: PaymentHost renders FormFields inline.
5. Confirmation (Synchronous and/or Asynchronous)
     -> ProcessPaymentAsync(ProcessPaymentRequest): confirms redirect params, token, or form data.
     -> ValidateWebhookAsync() + ProcessWebhookAsync(): confirms async gateway webhooks safely.
```

!!! tip "Synchronous confirmation + webhooks"
    For card and wallet gateways, treat webhooks as the authoritative fallback in case a customer closes their browser tab before returning. Merchello deduplicates `ProcessPaymentAsync()` and webhook recording via `TransactionId` and `WebhookEventId`.

## Minimal Example

```csharp
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Microsoft.Extensions.Logging;

public class AcmePaymentProvider(ILogger<AcmePaymentProvider> logger) : PaymentProviderBase
{
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = "acme", // Unique, immutable identifier
        DisplayName = "Acme Payments",
        Description = "Accept payments via Acme gateway",
        Icon = "icon-credit-card",
        SupportsRefunds = false,
        SupportsPartialRefunds = false,
        RequiresWebhook = false
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "card",
            DisplayName = "Credit Card",
            IntegrationType = PaymentIntegrationType.Redirect,
            MethodType = PaymentMethodTypes.Cards,
            DefaultSortOrder = 10,
            ShowInCheckoutByDefault = true
        }
    ];

    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        // request.Amount & request.Currency are already in invoice currency
        var baseUrl = (Configuration?.IsTestMode ?? true)
            ? "https://sandbox.acme.com"
            : "https://pay.acme.com";

        var redirectUrl = $"{baseUrl}/checkout?amount={request.Amount}&currency={request.Currency}&returnUrl={Uri.EscapeDataString(request.ReturnUrl)}";
        return Task.FromResult(PaymentSessionResult.Redirect(redirectUrl, Guid.NewGuid().ToString("N")));
    }

    public override Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        // Redirect return query params arrive in request.RedirectParams
        var txId = request.RedirectParams?.GetValueOrDefault("transactionId") ?? "";
        return Task.FromResult(PaymentResult.Completed(txId, request.Amount ?? 0m));
    }
}
```

## Metadata and Payment Methods

### `PaymentProviderMetadata`

| Property | Default | Purpose |
| --- | --- | --- |
| `Alias` *(required)* | — | Unique, immutable key used for storage, routing, and `WebhookPath` (`/umbraco/merchello/webhooks/payments/{Alias}`) |
| `DisplayName` *(required)* | — | Shown in backoffice UI |
| `Icon` / `IconHtml` | `null` | Umbraco icon class or custom SVG markup (`IconHtml` takes precedence) |
| `Description` / `SetupInstructions` | `null` | Provider list summary and Markdown setup guide in backoffice |
| `SupportsRefunds` / `SupportsPartialRefunds` | `true` / `true` | Refund capabilities |
| `SupportsAuthAndCapture` | `false` | Enables `CapturePaymentAsync()` |
| `RequiresWebhook` | `false` | Indicates webhook setup is required |
| `SupportsPaymentLinks` | `false` | Enables `CreatePaymentLinkAsync()` / `DeactivatePaymentLinkAsync()` |
| `SupportsVaultedPayments` | `false` | Enables saving and off-session charging of payment methods |
| `RequiresProviderCustomerId` | `false` | True if vaulting requires a gateway-side customer ID (e.g., Stripe, Braintree) |

### Payment Methods and Integration Types

Return one or more `PaymentMethodDefinition` entries from `GetAvailablePaymentMethods()`. Set `MethodType` using constants in `PaymentMethodTypes` (`Cards`, `ApplePay`, `GooglePay`, `AmazonPay`, `PayPal`, `Link`, `BuyNowPayLater`, `BankTransfer`, `Venmo`, `Manual`) so duplicate methods across enabled providers deduplicate cleanly by `SortOrder` (leave `null` or use a unique string to skip deduplication).

| `PaymentIntegrationType` | Checkout UI | `ProcessPaymentRequest` Input | `PaymentSessionResult` Helper |
| --- | --- | --- | --- |
| `Redirect` | External hosted page | `RedirectParams` | `PaymentSessionResult.Redirect(...)` |
| `HostedFields` | Provider SDK iframes | `PaymentMethodToken` | `PaymentSessionResult.HostedFields(...)` |
| `Widget` | Embedded SDK widget/button | `AuthorizationToken` | `PaymentSessionResult.Widget(...)` |
| `DirectForm` | Inline HTML form fields | `FormData` | `PaymentSessionResult.DirectForm(...)` |

## Frontend Integration (`HostedFields` & `Widget` Adapters)

When a method uses `PaymentIntegrationType.HostedFields` or `PaymentIntegrationType.Widget`, Merchello's checkout `PaymentHost` dynamically loads your provider's third-party SDK and your adapter script at runtime.

### 1. Return adapter metadata from `CreatePaymentSessionAsync()`

Populate `AdapterUrl`, `JavaScriptSdkUrl`, and `SdkConfiguration` using `PaymentSessionResult.HostedFields(...)` or `PaymentSessionResult.Widget(...)`:

```csharp
return PaymentSessionResult.HostedFields(
    providerAlias: Metadata.Alias,
    methodAlias: "card",
    adapterUrl: "/App_Plugins/AcmePayments/acme-payment-adapter.js",
    jsSdkUrl: "https://js.acme.com/v2/sdk.js",
    sdkConfig: new Dictionary<string, object>
    {
        ["publishableKey"] = Configuration?.GetValue("publishableKey") ?? "",
        ["isTestMode"] = Configuration?.IsTestMode ?? true
    },
    clientSecret: gatewaySession.ClientSecret,
    sessionId: gatewaySession.Id);
```

### 2. Register the adapter in JavaScript

When the shopper selects the method, `PaymentHost` loads `javaScriptSdkUrl` (if provided), loads `adapterUrl`, and looks up your adapter on `window.MerchelloPaymentAdapters["{providerAlias}:{methodAlias}"]` (falling back to `window.MerchelloPaymentAdapters["{providerAlias}"]`). Express checkout buttons register on `window.MerchelloExpressAdapters["{providerAlias}"]` or `window.MerchelloExpressAdapters["{providerAlias}:{methodAlias}"]`.

```javascript
(function () {
  window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};

  let mountedWidget = null;

  window.MerchelloPaymentAdapters["acme:card"] = {
    async render(container, session, checkout) {
      // session contains clientSecret, clientToken, sdkConfiguration, invoiceId, etc.
      mountedWidget = window.AcmeSdk.createCardElement(session.sdkConfiguration.publishableKey);
      mountedWidget.mount(container);
    },

    async submit(invoiceId, options) {
      const { token, error } = await mountedWidget.tokenize();
      if (error) {
        return { success: false, errorMessage: error.message };
      }

      const response = await fetch("/api/merchello/checkout/process-payment", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          invoiceId,
          providerAlias: "acme",
          methodAlias: "card",
          paymentMethodToken: token,
          savePaymentMethod: options.savePaymentMethod,
          setAsDefaultMethod: options.setAsDefaultMethod,
          idempotencyKey: options.idempotencyKey
        })
      });

      return response.json();
    },

    async teardown() {
      mountedWidget?.unmount();
      mountedWidget = null;
    }
  };
})();
```

!!! tip "Keep adapter URLs unhashed and self-contained"
    Ship your adapter as a standalone IIFE bundle at a stable, unhashed URL (such as `/_content/YourLibrary/acme-payment-adapter.js` or `/App_Plugins/YourPlugin/acme-payment-adapter.js`). See [Checkout Frontend Asset Pipeline](../advanced/checkout-asset-pipeline.md) for how Merchello compiles and loads its 10 built-in adapters.

## Configuration Fields and Reading Settings

Override `GetConfigurationFieldsAsync()` to render backoffice fields. Available `ConfigurationFieldType` values: `Text`, `Password`, `Textarea`, `Checkbox`, `Select`, `Url`, `Number`, `Currency`, `Percentage` (plus `TaxGroupMapping` for tax providers). Sensitive values are encrypted via `IProviderSettingsProtector`.

```csharp
public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
    CancellationToken cancellationToken = default) => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
[
    new() { Key = "secretKey", Label = "Secret Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true, Placeholder = "sk_live_..." },
    new() { Key = "publishableKey", Label = "Publishable Key", FieldType = ConfigurationFieldType.Text, IsRequired = true, Placeholder = "pk_live_..." },
    new()
    {
        Key = "captureMode", Label = "Payment Capture", FieldType = ConfigurationFieldType.Select, DefaultValue = "automatic",
        Options = [new() { Value = "automatic", Label = "Capture immediately" }, new() { Value = "manual", Label = "Authorize only" }]
    }
]);
```

`PaymentProviderBase.ConfigureAsync()` stores the `PaymentProviderConfiguration` in `Configuration` (override to initialize SDK clients after `await base.ConfigureAsync(configuration, cancellationToken)`):

```csharp
var secretKey = Configuration?.GetValue("secretKey");
var isTestMode = Configuration?.IsTestMode ?? true;
var captureMode = Configuration?.GetValue("captureMode", "automatic");
var maxRetries = Configuration?.GetInt("maxRetries", 3);
var enableLogging = Configuration?.GetBool("enableLogging", false);
```

## Webhooks, Idempotency, and Multi-Currency

Incoming webhooks hit `POST /umbraco/merchello/webhooks/payments/{providerAlias}` ([`PaymentWebhookController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentWebhookController.cs)). Merchello rate-limits requests, calls `ValidateWebhookAsync()` first, then `ProcessWebhookAsync()`.

```csharp
public override Task<bool> ValidateWebhookAsync(
    string payload, IDictionary<string, string> headers, CancellationToken cancellationToken = default)
{
    var signature = headers.GetValueOrDefault("X-Acme-Signature", "");
    var secret = Configuration?.GetValue("webhookSecret") ?? "";
    return Task.FromResult(VerifySignature(payload, signature, secret));
}

public override Task<WebhookProcessingResult> ProcessWebhookAsync(
    string payload, IDictionary<string, string> headers, CancellationToken cancellationToken = default)
{
    var evt = JsonSerializer.Deserialize<AcmeWebhookEvent>(payload)!;

    return Task.FromResult(WebhookProcessingResult.Successful(
        eventType: MapEventType(evt.Status),
        transactionId: evt.TransactionId, // Must be stable & non-empty for dedup
        invoiceId: evt.InvoiceId,
        amount: evt.Amount));
}
```

!!! warning "Idempotency and Webhook Deduplication (Critical)"
    - **`Payment.IdempotencyKey`:** [`PaymentIdempotencyService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/PaymentIdempotencyService.cs) provides permanent database-backed deduplication on `Payment.IdempotencyKey` (survives restarts) plus a 5-minute in-flight marker. Always forward `ProcessPaymentRequest.IdempotencyKey` and `RefundRequest.IdempotencyKey` to your gateway and never strip or regenerate them.
    - **`Payment.WebhookEventId`:** `PaymentWebhookController` derives `webhookEventId` from `WebhookProcessingResult.EventId` (falling back to `{EventType}:{TransactionId}`), checks `GetPaymentByTransactionIdAsync()`, and [`PaymentService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/PaymentService.cs) deduplicates on `Payment.WebhookEventId`. Always return a stable `EventId` / `TransactionId` (or `WebhookProcessingResult.Duplicate(transactionId)` if your provider detects a repeat).

!!! warning "Multi-Currency and Rate Locking"
    - Never charge from display amounts. `PaymentRequest.Amount` and `PaymentRequest.Currency` are already in the invoice's locked currency (`PricingExchangeRate`, `PricingExchangeRateSource`, `PricingExchangeRateTimestampUtc`); use `ICurrencyService.ToMinorUnits()` when converting to minor units.
    - If your gateway settles in another currency, populate `SettlementCurrency`, `SettlementExchangeRate`, and `SettlementAmount` on `PaymentResult` / `WebhookProcessingResult`.

## Optional Capabilities

Override any of these virtual methods on `PaymentProviderBase` and set the corresponding `Metadata` flags:

| Capability | Methods to Override |
| --- | --- |
| **Auth & Capture** | `CapturePaymentAsync(string transactionId, decimal? amount, CancellationToken)` |
| **Refunds** | `RefundPaymentAsync(RefundRequest request, CancellationToken)` |
| **Express Checkout** | `GetExpressCheckoutClientConfigAsync(methodAlias, amount, currency, ct)`, `ProcessExpressCheckoutAsync(ExpressCheckoutRequest, ct)` |
| **Vaulted Payments** | `CreateVaultSetupSessionAsync(VaultSetupRequest, ct)`, `ConfirmVaultSetupAsync(VaultConfirmRequest, ct)`, `ChargeVaultedMethodAsync(ChargeVaultedMethodRequest, ct)`, `DeleteVaultedMethodAsync(providerMethodId, providerCustomerId, ct)` |
| **Payment Links** | `CreatePaymentLinkAsync(PaymentLinkRequest, ct)`, `DeactivatePaymentLinkAsync(providerLinkId, ct)` |

### Refunds

```csharp
public override async Task<RefundResult> RefundPaymentAsync(
    RefundRequest request, CancellationToken cancellationToken = default)
{
    var res = await _client.RefundAsync(request.TransactionId, request.Amount, cancellationToken);
    return res.Succeeded
        ? RefundResult.Successful(res.RefundId, request.Amount ?? res.Amount)
        : RefundResult.Failure(res.ErrorMessage ?? "Refund failed");
}
```

### Express Checkout

```csharp
public override Task<ExpressCheckoutClientConfig?> GetExpressCheckoutClientConfigAsync(
    string methodAlias, decimal amount, string currency, CancellationToken cancellationToken = default)
{
    if (methodAlias != "applepay") return Task.FromResult<ExpressCheckoutClientConfig?>(null);

    return Task.FromResult<ExpressCheckoutClientConfig?>(new ExpressCheckoutClientConfig
    {
        ProviderAlias = Metadata.Alias,
        MethodAlias = methodAlias,
        MethodType = PaymentMethodTypes.ApplePay,
        SdkUrl = "https://js.acme.com/sdk.js",
        SdkConfig = new Dictionary<string, object>
        {
            ["publishableKey"] = Configuration?.GetValue("publishableKey") ?? "",
            ["amount"] = amount,
            ["currency"] = currency
        }
    });
}
```

### Vaulted Payments & Payment Links

```csharp
public override Task<VaultSetupResult> CreateVaultSetupSessionAsync(
    VaultSetupRequest request, CancellationToken cancellationToken = default)
    => /* create zero-amount setup session */ ...;

public override Task<PaymentResult> ChargeVaultedMethodAsync(
    ChargeVaultedMethodRequest request, CancellationToken cancellationToken = default)
    => /* off-session charge without CVV */ ...;

public override Task<PaymentLinkResult> CreatePaymentLinkAsync(
    PaymentLinkRequest request, CancellationToken cancellationToken = default)
    => Task.FromResult(PaymentLinkResult.Created(
        "https://pay.acme.com/link/abc123", "abc123", DateTime.UtcNow.AddDays(7)));
```

## Testing Your Custom Provider

Merchello includes two built-in test workflows under **Merchello > Providers > Payments**:

1. **Test modal (`Test`):** Exercises `CreatePaymentSessionAsync()`, renders your redirect/hosted-fields/widget/direct-form flow against a test amount, and runs `ProcessPaymentAsync()` without needing a full storefront basket.
2. **Simulate Webhook modal (`Simulate Webhook`):** Lets admins trigger realistic webhook payloads locally without setting up a public tunnel. Override `GetWebhookEventTemplatesAsync()` and `GenerateTestWebhookPayloadAsync()` to opt in:

```csharp
public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
    CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(
[
    new()
    {
        EventType = "payment.succeeded",
        DisplayName = "Payment Succeeded",
        Description = "Simulates a completed payment webhook from Acme.",
        Category = WebhookEventCategory.Payment,
        MerchelloEventType = WebhookEventType.PaymentCompleted
    }
]);

public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
    TestWebhookParameters parameters,
    CancellationToken cancellationToken = default)
{
    var payload = JsonSerializer.Serialize(new
    {
        status = "succeeded",
        transactionId = parameters.TransactionId ?? $"tx_test_{Guid.NewGuid():N}",
        invoiceId = parameters.InvoiceId,
        amount = parameters.Amount,
        currency = parameters.Currency
    });

    var headers = new Dictionary<string, string>
    {
        ["X-Acme-Signature"] = ComputeTestSignature(payload)
    };

    return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
}
```

## Common Mistakes to Avoid

- **Mutating `Metadata.Alias` after deployment:** `Alias` is persisted in `ProviderConfiguration`, `Payment`, `SavedPaymentMethod`, and webhook routes. Changing it orphans existing records and breaks webhooks.
- **Ignoring `Configuration.IsTestMode`:** Always branch API endpoints (sandbox vs live) or validate key prefixes against `IsTestMode` so staging stores never accidentally hit production gateways.
- **Charging display amounts instead of `request.Amount`:** Always charge `request.Amount` in `request.Currency` — never re-convert from display currency or read basket totals directly.
- **Dropping `IdempotencyKey`:** Forward `request.IdempotencyKey` to the gateway API on payment and refund calls so retries never double-charge customers.
- **Storing per-request mutable state in provider fields:** Configured provider instances are cached across concurrent requests by `PaymentProviderManager`. Only cache thread-safe config/clients initialized in `ConfigureAsync()`; keep request state local.
- **Forgetting `pluginAssemblies` for a class library:** If your provider lives in its own `.csproj`, register it via `AddMerchello(pluginAssemblies: [typeof(AcmePaymentProvider).Assembly])`.

## Built-in Providers for Reference

| Provider | Source | Notes |
| --- | --- | --- |
| Manual Payment | [ManualPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/BuiltIn/ManualPaymentProvider.cs) | Minimal `DirectForm` provider |
| Stripe | [StripePaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Stripe/StripePaymentProvider.cs) | Elements, Checkout, webhooks, refunds, auth/capture, vaulting, payment links |
| PayPal | [PayPalPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/PayPal/PayPalPaymentProvider.cs) | Redirect and widget flows |
| Braintree | [BraintreePaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Braintree/BraintreePaymentProvider.cs) | Hosted Fields, express checkout, vaulting |
| WorldPay | [WorldPayPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/WorldPay/WorldPayPaymentProvider.cs) | Access Worldpay hosted fields, 3DS, Apple Pay, Google Pay |
| Amazon Pay | [AmazonPayPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/AmazonPay/AmazonPayPaymentProvider.cs) | Redirect-based Checkout Session v2 |
| Mollie | [MolliePaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Mollie/MolliePaymentProvider.cs) | Redirect checkout, EU methods, captures, refunds, payment links, classic & Next-Gen webhooks |
| Quickpay | [QuickpayPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Quickpay/QuickpayPaymentProvider.cs) | API v10 redirect Payment Window, captures, refunds, payment links, HMAC callbacks |
| Revolut | [RevolutPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Revolut/RevolutPaymentProvider.cs) | Merchant API Hosted Checkout, captures, refunds, payment links, signed webhooks |
| Shop Pay | [ShopPayPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/ShopPay/ShopPayPaymentProvider.cs) | Shopify Commerce Components Widget (`shoppay-payment-adapter.ts`), GraphQL sessions & refunds |

Contracts: [IPaymentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentProvider.cs) · [PaymentProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/PaymentProviderBase.cs) · [PaymentProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/PaymentProviderMetadata.cs)

## Related Guides

- [Extension Manager](extension-manager.md)
- [Checkout Frontend Asset Pipeline](../advanced/checkout-asset-pipeline.md)
- [Payment System Overview](../payments/payment-system-overview.md)
- [Webhook API](../api/webhook-api.md)
