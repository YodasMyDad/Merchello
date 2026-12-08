# Custom Provider Templates & Assembly Registration

Merchello discovers 17 plugin interfaces automatically via `ExtensionManager`. If your custom providers live in a separate class library not yet loaded at startup, pass that assembly in `Program.cs`:

```csharp
builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello(typeof(AcmePaymentProvider).Assembly)
    .Build();
```

## Security Rule for Provider Configuration Fields

Always set `IsSensitive = true` on API keys, client secrets, passwords, and webhook signing secrets returned by `GetConfigurationFieldsAsync()`. Merchello automatically:
- Encrypts those values at rest via `IProviderSettingsProtector` (`dp::v1::`),
- Masks them in Backoffice and MCP read responses, and
- Forces them through the Backoffice-only **Secure Provider Handoff** modal when configured via AI/MCP.

## Custom Payment Provider (`PaymentProviderBase`)

```csharp
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Shared.Providers;

public class AcmePaymentProvider : PaymentProviderBase
{
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = "acme",
        DisplayName = "Acme Payments",
        Description = "Accept card payments via Acme",
        Icon = "icon-credit-card",
        SupportsRefunds = true,
        RequiresWebhook = true
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>([
            new()
            {
                Key = "publishableKey",
                Label = "Publishable Key",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                IsSensitive = false
            },
            new()
            {
                Key = "secretKey",
                Label = "Secret API Key",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Signing Secret",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = false,
                IsSensitive = true
            }
        ]);

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new()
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
        var baseUrl = (Configuration?.IsTestMode ?? true)
            ? "https://sandbox.acme.example"
            : "https://pay.acme.example";
        var url = $"{baseUrl}/checkout?amount={request.Amount}&currency={request.Currency}&returnUrl={Uri.EscapeDataString(request.ReturnUrl)}";
        return Task.FromResult(PaymentSessionResult.Redirect(url, Guid.NewGuid().ToString("N")));
    }

    public override Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var txId = request.RedirectParams?.GetValueOrDefault("transactionId") ?? Guid.NewGuid().ToString("N");
        return Task.FromResult(PaymentResult.Completed(txId, request.Amount ?? 0m));
    }
}
```

## Other Provider Base Classes

- **Shipping (`IShippingProvider` / `ShippingProviderBase`):** Implement `GetRatesAsync` for live carrier quotes (`UsesLiveRates = true`) or flat-rate logic; honor `ProductRoot.AllowExternalCarrierShipping`.
- **Tax (`ITaxProvider` / `TaxProviderBase`):** Implement `CalculateOrderTaxAsync` and `GetShippingTaxConfigurationAsync` — never hardcode shipping tax rates.
- **Fulfilment (`IFulfilmentProvider` / `FulfilmentProviderBase`):** Implement `SubmitOrderAsync`, `CancelOrderAsync`, and webhook handlers with `TryLogWebhookAsync()` deduplication.
