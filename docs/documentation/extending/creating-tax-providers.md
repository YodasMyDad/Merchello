---
description: Build a custom Merchello tax provider extending TaxProviderBase, handle checkout estimates vs committed invoices, configure shipping tax modes, and test in the backoffice.
---

# Creating Custom Tax Providers

Tax providers calculate product and shipping tax for checkout and invoices. Extend [`TaxProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/TaxProviderBase.cs), implement `Metadata` and `CalculateOrderTaxAsync()`, and optionally override `GetConfigurationFieldsAsync()`, `ValidateConfigurationAsync()`, and `GetShippingTaxConfigurationAsync()`. Only one tax provider is active at a time (selected via `ITaxProviderManager.SetActiveProviderAsync()` under **Merchello > Providers > Tax**).

## Complete Example

```csharp
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Models;

public class AcmeTaxProvider(ICurrencyService currencyService) : TaxProviderBase
{
    public override TaxProviderMetadata Metadata => new(
        Alias: "acme-tax", // Unique, immutable
        DisplayName: "Acme Tax Service",
        Icon: "icon-coin",
        Description: "Real-time tax calculation via Acme",
        SupportsRealTimeCalculation: true,
        RequiresApiCredentials: true,
        SetupInstructions: "Enter your Acme Tax API key to get started.");

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default) => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
    [
        new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
        new() { Key = "taxGroupMappings", Label = "Tax Group Mappings", FieldType = ConfigurationFieldType.TaxGroupMapping, IsRequired = false },
        new() { Key = "shippingTaxCode", Label = "Shipping Tax Code", FieldType = ConfigurationFieldType.Text, IsRequired = false }
    ]);

    public override async Task<TaxCalculationResult> CalculateOrderTaxAsync(
        TaxCalculationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.IsTaxExempt)
            return TaxCalculationResult.ZeroTax(request.LineItems);

        var apiKey = GetRequiredConfigValue("apiKey");
        var country = request.ShippingAddress.CountryCode;
        var state = request.ShippingAddress.CountyState?.RegionCode;
        var lineResults = new List<LineTaxResult>();

        foreach (var item in request.LineItems)
        {
            if (!item.IsTaxable)
            {
                lineResults.Add(new LineTaxResult
                {
                    LineItemId = item.LineItemId,
                    Sku = item.Sku,
                    TaxRate = 0m,
                    TaxAmount = 0m,
                    IsTaxable = false
                });
                continue;
            }

            // Map ProductRoot.TaxGroupId -> provider tax code
            var taxCode = GetTaxCodeForTaxGroup(item.TaxGroupId) ?? item.TaxCode;

            // TaxRate is a 0-100 percentage (e.g. 8m for 8%), NOT a 0-1 decimal
            var ratePercent = await LookupRatePercentAsync(apiKey, country, state, taxCode, cancellationToken);
            var lineTotal = item.Amount * item.Quantity; // item.Amount is unit price
            var taxAmount = currencyService.Round(lineTotal * (ratePercent / 100m), request.CurrencyCode);

            lineResults.Add(new LineTaxResult
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                TaxRate = ratePercent,
                TaxAmount = taxAmount,
                IsTaxable = true,
                TaxJurisdiction = string.IsNullOrWhiteSpace(state) ? country : $"{country}-{state}",
                ExtendedData = taxCode is not null ? new() { ["taxCode"] = taxCode } : null
            });
        }

        var shippingTax = request.ShippingAmount > 0
            ? await CalculateShippingTaxAsync(apiKey, request, cancellationToken)
            : 0m;

        // TotalTax includes both line item tax and shippingTax
        return TaxCalculationResult.Successful(
            totalTax: lineResults.Sum(r => r.TaxAmount) + shippingTax,
            lineResults: lineResults,
            shippingTax: shippingTax,
            transactionId: request.IsEstimate ? null : "txn_abc123",
            isEstimated: request.IsEstimate);
    }
}
```

## Checkout Estimates vs Finalized Invoices (`IsEstimate` & `ReferenceNumber`)

`ITaxOrchestrationService.CalculateAsync()` invokes `CalculateOrderTaxAsync()` in two distinct modes controlled by `request.IsEstimate`:

| Call Context | `request.IsEstimate` | `request.ReferenceNumber` | Required Provider Behavior |
| --- | --- | --- | --- |
| **Basket / Checkout preview** | `true` | `null` (or basket reference) | Calculate quote only. **Never** create, record, or commit a permanent filing transaction in your tax service (customers update addresses, quantities, and shipping repeatedly during checkout). |
| **Invoice creation / recalculation** | `false` | Invoice number / order reference | Perform an authoritative tax calculation (and commit/record a transaction if your provider requires it). Handle repeated calls with the same `ReferenceNumber` **idempotently** (upsert/replace rather than creating duplicate tax filings). |

!!! warning "Never Commit Filing Transactions When `IsEstimate == true`"
    Creating committed tax transactions during checkout previews pollutes your tax compliance ledger with abandoned carts and triggers unnecessary per-transaction API fees. Check `request.IsEstimate` before committing or posting documents to external tax services.

## Error Handling & Fallback Behavior

Return `TaxCalculationResult.Failed("reason")` when an external API fails or rejects a request. [`TaxOrchestrationService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Services/TaxOrchestrationService.cs) handles failed results and unhandled exceptions differently depending on whether estimates are allowed:

- **During checkout previews (`AllowEstimate == true`):** Falls back gracefully to Merchello's centralized Manual tax rates, marks the result `IsEstimated = true` (`EstimationReason = "ProviderUnavailable"`), and attaches a warning so shoppers are never blocked from browsing or entering addresses.
- **During invoice creation (`AllowEstimate == false`):** **Fails closed** — returns `TaxOrchestrationResult.Failure(...)` so Merchello never silently creates an invoice with wrong tax when your external tax authority is unreachable.

## Metadata and Configuration Helpers

`TaxProviderMetadata` is a positional record:
`(string Alias, string DisplayName, string? Icon, string? Description, bool SupportsRealTimeCalculation, bool RequiresApiCredentials, string? SetupInstructions = null, string? IconSvg = null)`.

`TaxProviderBase` stores `TaxProviderConfiguration` in `Configuration` during `ConfigureAsync()` and exposes:

| Helper | Behavior |
| --- | --- |
| `GetConfigValue(key)` | Returns `string?` (`null` if missing) |
| `GetRequiredConfigValue(key)` | Returns `string` or throws `InvalidOperationException` |
| `GetConfigBool(key, defaultValue = false)` | Parses boolean setting |
| `GetConfigInt(key, defaultValue = 0)` | Parses integer setting |
| `GetTaxCodeForTaxGroup(Guid? taxGroupId)` | Reads `"taxGroupMappings"` JSON (`Dictionary<string, string>` keyed by `taxGroupId.Value.ToString()`) |
| `GetShippingTaxCode()` | Reads `"shippingTaxCode"` config key |

Using `ConfigurationFieldType.TaxGroupMapping` renders a backoffice table mapping each Merchello `TaxGroup` to a provider-specific tax code.

!!! warning "Preserve `TaxGroupId` End-to-End"
    `TaxGroupId` (`Guid?`) flows unchanged from `ProductRoot` through `LineItem` into `TaxableLineItem.TaxGroupId`. Never mutate or re-derive it; external providers rely on the canonical mapping.

## `TaxCalculationRequest` Fields

| Property | Description |
| --- | --- |
| `ShippingAddress` *(required)* / `BillingAddress` | Destination address (and optional billing/origin address; for digital-only orders without a shipping country, `TaxOrchestrationService` falls back to `BillingAddress`) |
| `CurrencyCode` *(required)* | ISO currency code (e.g., `"USD"`, `"GBP"`) |
| `LineItems` *(required)* | `List<TaxableLineItem>` (`LineItemId`, `Sku`, `Name`, unit `Amount`, `Quantity`, `TaxGroupId`, `TaxCode`, `IsTaxable`, `ExtendedData`) |
| `ShippingAmount` | Shipping amount to tax if applicable |
| `CustomerId`, `CustomerEmail`, `TaxExemptionNumber`, `IsTaxExempt` | Customer & exemption context |
| `IsEstimate` | `true` (default) for checkout preview; `false` for finalized orders/invoices |
| `TransactionDate`, `ReferenceNumber`, `ExtendedData` | Historical date, order reference, and custom metadata |

## Validating Credentials

Override `ValidateConfigurationAsync()` so admins can test credentials in the backoffice:

```csharp
public override async Task<TaxProviderValidationResult> ValidateConfigurationAsync(
    CancellationToken cancellationToken = default)
{
    try
    {
        var apiKey = GetRequiredConfigValue("apiKey");
        var res = await TestApiConnectionAsync(apiKey, cancellationToken);
        return res.Success
            ? TaxProviderValidationResult.Valid()
            : TaxProviderValidationResult.Invalid(res.ErrorMessage ?? "Connection failed");
    }
    catch (Exception ex)
    {
        return TaxProviderValidationResult.Invalid(ex.Message);
    }
}
```

## Shipping Tax Configuration

`ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)` delegates to the active provider's `GetShippingTaxConfigurationAsync()` (default in `TaxProviderBase`: `ProviderCalculated()`). Required callers are `CheckoutService.CalculateBasketAsync()`, `StorefrontContextService.GetDisplayContextAsync()`, and invoice shipping tax recalculation.

| `ShippingTaxMode` | Factory Call | Behavior |
| --- | --- | --- |
| `NotTaxed` | `ShippingTaxConfigurationResult.NotTaxed()` | Shipping is not taxed (`Rate = 0m`) |
| `FixedRate` | `ShippingTaxConfigurationResult.FixedRate(8m)` | Fixed **0–100 percentage** rate applied to shipping |
| `Proportional` | `ShippingTaxConfigurationResult.Proportional()` | Weighted average of product tax rates via `ITaxCalculationService.CalculateProportionalShippingTax()` |
| `ProviderCalculated` | `ShippingTaxConfigurationResult.ProviderCalculated()` | External provider computes shipping tax inside `CalculateOrderTaxAsync()` |

!!! warning "Orchestration Boundary and DI"
    - Never hardcode shipping tax rates or invoke `ITaxProvider` directly from controllers/views — always go through `ITaxOrchestrationService.CalculateAsync()` and `ITaxProviderManager.GetShippingTaxConfigurationAsync()`.
    - Use **constructor injection only** (see [Extension Manager](extension-manager.md)).

## Testing & Activating Your Provider

1. Register your assembly via `AddMerchello(pluginAssemblies: [typeof(AcmeTaxProvider).Assembly])` if it is in a separate class library.
2. Open **Merchello > Providers > Tax** in the backoffice.
3. Click **Configure** on your provider, enter credentials, and map each Merchello **Tax Group** to its provider tax code (plus optional `shippingTaxCode`).
4. Click **Test** to execute `ValidateConfigurationAsync()` and verify connectivity before going live.
5. Click **Activate** to make it the single active tax provider for the store.

## Common Mistakes to Avoid

- **Returning a 0–1 decimal instead of a 0–100 percentage for `TaxRate`:** `LineTaxResult.TaxRate` and `ShippingTaxConfigurationResult.FixedRate(...)` expect percentages (`20m` for 20%, `8.25m` for 8.25%), **not** `0.20m` or `0.0825m`.
- **Forgetting to multiply `item.Amount * item.Quantity`:** `TaxableLineItem.Amount` is the **unit price**, not the extended line total.
- **Omitting `shippingTax` from `totalTax`:** `TaxCalculationResult.TotalTax` must equal `lineResults.Sum(r => r.TaxAmount) + shippingTax`. Omitting `shippingTax` causes basket and invoice totals to under-collect tax.
- **Returning tax-inclusive prices instead of exclusive tax amounts:** Merchello stores net/exclusive product prices and computes tax-inclusive display prices on the fly. Always return the calculated **tax amount** (exclusive) in `LineTaxResult.TaxAmount`, `ShippingTax`, and `TotalTax`.
- **Committing filings on checkout previews:** Check `request.IsEstimate` so estimates never write permanent transactions to your tax platform.

## Built-in Providers for Reference

| Provider | Source | Notes |
| --- | --- | --- |
| Manual Tax | [ManualTaxProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/BuiltIn/ManualTaxProvider.cs) | `TaxGroup`/`TaxGroupRate` + 5-tier shipping tax resolution (`ShippingTaxOverride` → global config → proportional) |
| Avalara | [AvalaraTaxProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/BuiltIn/AvalaraTaxProvider.cs) | Live AvaTax calculation, `TaxGroupMapping` + `shippingTaxCode` |
| Stripe Tax | [StripeTaxProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/BuiltIn/StripeTaxProvider.cs) | Live Stripe Tax calculations (`Stripe.Tax.CalculationService`), `TaxGroupMapping` + `shippingTaxCode` |
| TaxJar | [TaxJarTaxProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/BuiltIn/TaxJarTaxProvider.cs) | Live TaxJar REST API v2 (`/v2/taxes`), origin address config + `TaxGroupMapping` |

Contracts: [ITaxProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/Interfaces/ITaxProvider.cs) · [TaxProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Providers/TaxProviderBase.cs)

## Related Guides

- [Extension Manager](extension-manager.md)
- [Tax Overview](../tax/tax-overview.md)
- [Shipping Tax](../tax/shipping-tax.md)
- [Built-in Tax Providers](../tax/tax-providers.md)
