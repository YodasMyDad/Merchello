---
description: Build a custom Merchello tax provider extending TaxProviderBase, handle checkout estimates vs committed invoices, configure shipping tax modes, and test in Backoffice.
---

# Creating Custom Tax Providers

Tax providers compute product and shipping tax for checkout and invoices. Extend [`TaxProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/TaxProviderBase.cs), implement `Metadata` and `CalculateOrderTaxAsync()`, and optionally override `GetConfigurationFieldsAsync()`, `ValidateConfigurationAsync()`, and `GetShippingTaxConfigurationAsync()`. Only one tax provider is active at a time (`ITaxProviderManager.SetActiveProviderAsync()` under **Merchello > Providers > Tax**). Discovery, `pluginAssemblies`, and DI follow [Extension Manager](extension-manager.md).

## Minimal Skeleton

```csharp
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Models;

public class AcmeTaxProvider(ICurrencyService currencyService) : TaxProviderBase
{
    public override TaxProviderMetadata Metadata => new(
        Alias: "acme-tax", DisplayName: "Acme Tax Service", Icon: "icon-coin",
        Description: "Real-time tax calculation via Acme",
        SupportsRealTimeCalculation: true, RequiresApiCredentials: true,
        SetupInstructions: "Enter your Acme Tax API key.");

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(CancellationToken ct = default)
        => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
            new() { Key = "taxGroupMappings", Label = "Tax Group Mappings", FieldType = ConfigurationFieldType.TaxGroupMapping },
            new() { Key = "shippingTaxCode", Label = "Shipping Tax Code", FieldType = ConfigurationFieldType.Text }
        ]);

    public override async Task<TaxCalculationResult> CalculateOrderTaxAsync(TaxCalculationRequest request, CancellationToken ct = default)
    {
        if (request.IsTaxExempt) return TaxCalculationResult.ZeroTax(request.LineItems);

        var apiKey = GetRequiredConfigValue("apiKey");
        var country = request.ShippingAddress.CountryCode;
        var state = request.ShippingAddress.CountyState?.RegionCode;
        var lineResults = new List<LineTaxResult>();

        foreach (var item in request.LineItems)
        {
            if (!item.IsTaxable)
            {
                lineResults.Add(new() { LineItemId = item.LineItemId, Sku = item.Sku, TaxRate = 0m, TaxAmount = 0m, IsTaxable = false });
                continue;
            }
            var taxCode = GetTaxCodeForTaxGroup(item.TaxGroupId) ?? item.TaxCode;
            var ratePercent = await LookupRatePercentAsync(apiKey, country, state, taxCode, ct); // 0-100 percentage, NOT 0-1
            var taxAmount = currencyService.Round((item.Amount * item.Quantity) * (ratePercent / 100m), request.CurrencyCode);
            lineResults.Add(new() { LineItemId = item.LineItemId, Sku = item.Sku, TaxRate = ratePercent, TaxAmount = taxAmount,
                IsTaxable = true, TaxJurisdiction = string.IsNullOrWhiteSpace(state) ? country : $"{country}-{state}",
                ExtendedData = taxCode is not null ? new() { ["taxCode"] = taxCode } : null });
        }

        var shippingTax = request.ShippingAmount > 0 ? await CalculateShippingTaxAsync(apiKey, request, ct) : 0m;
        return TaxCalculationResult.Successful(
            totalTax: lineResults.Sum(r => r.TaxAmount) + shippingTax, lineResults: lineResults,
            shippingTax: shippingTax, transactionId: request.IsEstimate ? null : "txn_abc123", isEstimated: false);
    }

    public override async Task<TaxProviderValidationResult> ValidateConfigurationAsync(CancellationToken ct = default)
    {
        try
        {
            var res = await TestApiConnectionAsync(GetRequiredConfigValue("apiKey"), ct);
            return res.Success ? TaxProviderValidationResult.Valid() : TaxProviderValidationResult.Invalid(res.ErrorMessage ?? "Connection failed");
        }
        catch (Exception ex) { return TaxProviderValidationResult.Invalid(ex.Message); }
    }
}
```

## Estimates vs Committed Invoices & Error Fallback

`ITaxOrchestrationService.CalculateAsync()` calls `CalculateOrderTaxAsync()` in two modes:

| Context | `IsEstimate` | `ReferenceNumber` | Required Behavior & Orchestration Fallback |
| --- | --- | --- | --- |
| **Checkout preview** | `true` | `null` / basket ref | Quote only — **never** commit filing transactions. On failure (`TaxCalculationResult.Failed(...)` or exception when `AllowEstimate == true`), `TaxOrchestrationService` falls back to Manual tax rates (`IsEstimated = true`, `EstimationReason = "ProviderUnavailable"`) with a warning. |
| **Invoice creation / recalc** | `false` | Invoice/order ref | Authoritative calculation; handle repeated `ReferenceNumber` calls **idempotently** (upsert/replace). On failure (`AllowEstimate == false`), **fails closed** (`TaxOrchestrationResult.Failure(...)`) so invoices never commit with wrong tax. |

## Contracts, Helpers & Shipping Tax Modes

- **`TaxProviderMetadata`:** `(string Alias, string DisplayName, string? Icon, string? Description, bool SupportsRealTimeCalculation, bool RequiresApiCredentials, string? SetupInstructions = null, string? IconSvg = null)`.
- **`TaxProviderBase` helpers** (backed by volatile `Configuration` and pre-parsed `taxGroupMappings` from `ConfigureAsync()`): `GetConfigValue(key)`, `GetRequiredConfigValue(key)`, `GetConfigBool(key, false)`, `GetConfigInt(key, 0)`, `GetTaxCodeForTaxGroup(Guid? taxGroupId)` (lock-free lookup of `"taxGroupMappings"` JSON from `ConfigurationFieldType.TaxGroupMapping`), `GetShippingTaxCode()` (reads `"shippingTaxCode"`).
- **`TaxCalculationRequest`:** `ShippingAddress` *(required; falls back to `BillingAddress` for digital-only orders)*, `BillingAddress`, `OriginAddress` *(optional warehouse/store ship-from address)*, `CurrencyCode` *(required)*, `LineItems` (`LineItemId`, `Sku`, `Name`, unit `Amount`, `Quantity`, `TaxGroupId`, `TaxCode`, `IsTaxable`, `PricesIncludeTax`, `ExtendedData`), `ShippingAmount`, `CustomerId`, `CustomerEmail`, `TaxExemptionNumber`, `IsTaxExempt`, `IsEstimate` (default `true`), `TransactionDate`, `ReferenceNumber`, `PricesIncludeTax`, `ShippingPricesIncludeTax`, `HomeTaxRate`, `HomeTaxRatesByGroup`, `ExtendedData`.
- **Optional transaction lifecycle (`ITaxTransactionLifecycleProvider`):** Implement [`ITaxTransactionLifecycleProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Interfaces/ITaxTransactionLifecycleProvider.cs) (`CommitTransactionAsync`, `VoidTransactionAsync`, `RefundTransactionAsync`) to automatically commit/record paid invoices, void cancelled invoices, and report full/partial refunds via `TaxTransactionLifecycleHandler`. Return `TaxTransactionLifecycleResult.NotApplicable()` when lifecycle sync is disabled in provider settings, `Refused(...)` when the service certainly recorded nothing (for example a `400` or a missing setting), and `Failed(...)` when that is not known (a timeout or a `5xx`). After `Failed` Merchello sends exactly the same request again, so use the transaction id and `RefundReference` as idempotency keys, and answer a request that the service has already recorded with `Succeeded(...)`. A subscription renewal comes with `IsTaxCollectedWithoutProvider = true` and without a calculation: `TransactionId` can be empty and `TaxAddress` holds the origin address when the store taxes by origin. Record the amounts of the request, never your own, and return `Succeeded(transactionId, providerTax)` with the tax that the service works out itself: staff get a note when it differs.
- **Preserve `TaxGroupId`:** Flows unchanged from `ProductRoot` → `LineItem` → `TaxableLineItem.TaxGroupId`; never mutate or re-derive.

### Shipping Tax Configuration (`GetShippingTaxConfigurationAsync`)

Queried via `ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)` at `CheckoutService.CalculateBasketAsync()`, `StorefrontContextService.GetDisplayContextAsync()`, and invoice shipping tax recalculation (default: `ProviderCalculated()`). Never hardcode shipping tax rates or call `ITaxProvider` directly from controllers/views.

| `ShippingTaxMode` | Factory | Behavior |
| --- | --- | --- |
| `NotTaxed` | `ShippingTaxConfigurationResult.NotTaxed()` | `Rate = 0m` |
| `FixedRate` | `ShippingTaxConfigurationResult.FixedRate(8m)` | Fixed **0–100 percentage** rate on shipping |
| `Proportional` | `ShippingTaxConfigurationResult.Proportional()` | Weighted product-rate average via `ITaxCalculationService.CalculateProportionalShippingTax()` |
| `ProviderCalculated` | `ShippingTaxConfigurationResult.ProviderCalculated()` | Provider computes shipping tax inside `CalculateOrderTaxAsync()` |

## Activation & Common Mistakes

Activate in **Merchello > Providers > Tax** (**Configure** → map Tax Groups + optional `shippingTaxCode` → **Test** → **Activate**).

- **`TaxRate` is 0–100, not 0–1:** Pass `20m` for 20% (`LineTaxResult.TaxRate` and `FixedRate(8m)`), never `0.20m`.
- **Unit price vs line total:** `TaxableLineItem.Amount` is the unit price — multiply `item.Amount * item.Quantity`.
- **Include `shippingTax` in `TotalTax`:** `TotalTax` must equal `lineResults.Sum(r => r.TaxAmount) + shippingTax`.
- **Respect `PricesIncludeTax` / `ShippingPricesIncludeTax`:** Handle tax-inclusive inputs natively (or back out embedded home VAT via `HomeTaxRatesByGroup`/`HomeTaxRate`) so gross-catalog stores are never double-taxed.
- **Orders that hold prices with and without tax:** By default your provider never sees both in one request. Merchello removes the tax first and sends every line with `PricesIncludeTax = false`. When your provider returns other rates than the store uses, it gets the request a second time with its own rates removed. If your vendor accepts the setting per line, read `TaxableLineItem.PricesIncludeTax ?? request.PricesIncludeTax` for each line and set `SupportsMixedTaxInclusion = true` on your metadata: `new TaxProviderMetadata(...) { SupportsMixedTaxInclusion = true }`.
- **Set `isEstimated: false` on live calculation success:** Reserve `IsEstimated = true` for degraded/fallback estimates so the checkout UI does not label verified live tax quotes as `"Estimated tax"`.
- **Never commit filings when `IsEstimate == true`.**

## Reference Implementations & Contracts

- **Built-in providers:** [Manual Tax](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/BuiltIn/ManualTaxProvider.cs) (`TaxGroup`/`TaxGroupRate` + 5-tier shipping tax) · [Avalara](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/BuiltIn/AvalaraTaxProvider.cs) · [Stripe Tax](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/BuiltIn/StripeTaxProvider.cs) · [TaxJar](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/BuiltIn/TaxJarTaxProvider.cs)
- **Contracts:** [ITaxProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Interfaces/ITaxProvider.cs) · [TaxProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/TaxProviderBase.cs)
- **Related:** [Extension Manager](extension-manager.md) · [Tax Overview](../tax/tax-overview.md) · [Shipping Tax](../tax/shipping-tax.md) · [Built-in Tax Providers](../tax/tax-providers.md)
