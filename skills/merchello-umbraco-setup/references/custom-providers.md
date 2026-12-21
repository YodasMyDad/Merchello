# Custom Provider Templates & Assembly Registration

Merchello auto-discovers 18 plugin interfaces via `ExtensionManager`. If custom plugins live in an external class library not yet loaded at startup, pass an `IEnumerable<Assembly>` in `Program.cs` (or register it from a companion `IComposer` via `AssemblyManager.AddAssembly(assembly)`):

```csharp
builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello([typeof(AcmePaymentProvider).Assembly])
    .Build();
```

## Security Rule for Provider Configuration Fields

Always set `IsSensitive = true` on API keys, client secrets, passwords, and webhook signing secrets returned by `GetConfigurationFieldsAsync()`. Merchello automatically encrypts them at rest via `IProviderSettingsProtector` (`dp::v1::`), masks them in Backoffice/MCP reads, and routes them through the Backoffice-only **Secure Provider Handoff** modal.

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
            new() { Key = "publishableKey", Label = "Publishable Key", FieldType = ConfigurationFieldType.Text, IsRequired = true },
            new() { Key = "secretKey", Label = "Secret API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
            new() { Key = "webhookSecret", Label = "Webhook Signing Secret", FieldType = ConfigurationFieldType.Password, IsSensitive = true }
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

## Other Provider & Extension Interfaces

- **Shipping (`IShippingProvider` / `ShippingProviderBase`):** Implement `IsAvailableFor` and `GetRatesAsync` (`UsesLiveRates = true` for dynamic carriers); honor `ProductRoot.AllowExternalCarrierShipping`.
- **Tax (`ITaxProvider` / `TaxProviderBase`):** Implement `CalculateOrderTaxAsync` and `GetShippingTaxConfigurationAsync` — never hardcode shipping tax rates.
- **Fulfilment (`IFulfilmentProvider` / `FulfilmentProviderBase`):** Implement `SubmitOrderAsync`, `CancelOrderAsync`, `ValidateWebhookAsync`, and `ProcessWebhookAsync`; webhook deduplication is handled via `IFulfilmentService.TryLogWebhookAsync(...)`.
- **Discount Rules (`IDiscountRuleProvider`):** Implement `Evaluate(DiscountRuleEvaluationContext)` (set `IsLineItemRule = true` for sequential `FUNNEL` filtering) to add custom predicates to composable `ALL`/`ANY`/`FUNNEL` discount trees.
- **Price & Amount Adjusters (`IPriceAdjuster` / `IAmountAdjuster`):** Implement `ApplyPriceAdjustmentsAsync` (pre-tax line/subtotal) or `ApplyAmountAdjustmentsAsync` (post-tax payable total) with audit metadata in `IPriceAdjusterPipeline`.
- **Search (`ISearchProvider` / `SearchProviderBase`):** Implement `SearchAsync`, `SuggestAsync`, `IndexProductAsync`, `RemoveProductAsync`, `RebuildIndexAsync`, and `GetStatsAsync` to plug in Algolia, Meilisearch, Typesense, or Azure AI Search (Merchello ships Database, Lucene BM25, and optional `Umbraco.Community.Merchello.Search`).
- **Reviews (`IReviewProvider` / `ReviewProviderBase`):** Implement `GetProductSummaryAsync`, `GetProductReviewsAsync`, `GetStoreReviewsAsync`, `SendInvitationAsync`, and `TestConnectionAsync` to plug in third-party review platforms alongside the 4 built-in providers (`merchello`, `trustpilot`, `reviews-io`, `feefo`).
- **DataSync Import (`IImportSourceAdapter`):** Implement `CanDetect`, `SuggestMappings`, and optional `PullFromApiAsync` to ingest external platform exports or APIs into Merchello's staged DataSync workbench (5 built-in adapters across 6 entities: Products, Inventory, Customers, Orders, Shipping, Reviews).
