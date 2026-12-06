# Tax Providers

Merchello ships with four built-in `ITaxProvider` implementations—**Manual Tax Rates** (`manual`), **Avalara AvaTax** (`avalara`), **Stripe Tax** (`stripe-tax`), and **TaxJar** (`taxjar`)—and supports custom providers discovered by `ExtensionManager`. Only one tax provider can be active at a time.

## Provider Architecture

`TaxProviderManager` (`ITaxProviderManager`) discovers `ITaxProvider` implementations via `ExtensionManager`, loads settings from `ProviderConfiguration`, and enforces a single active provider:

- Activating a provider automatically deactivates the previously active provider.
- If no provider is explicitly active, `GetActiveProviderAsync()` automatically activates `manual` (or the first discovered provider).
- Provider settings JSON is encrypted at rest via `IProviderSettingsProtector`. Fields marked `IsSensitive = true` are masked (`********`) in API responses and preserve their stored secret when submitted empty or masked.
- Manage providers in the backoffice under **Providers > Tax** or via `/umbraco/api/v1/tax-providers` (`GET`, `GET /active`, `GET /{alias}/fields`, `PUT /{alias}/activate`, `PUT /{alias}/settings`, `POST /{alias}/test`).

## Built-in: Manual Tax Provider (`manual`)

Default provider using backoffice Tax Groups, Tax Group Rates, and Shipping Tax Overrides—no external credentials required.

- **Line items:** resolves each taxable item's rate via `ITaxService.GetApplicableRateAsync(taxGroupId, countryCode, stateCode)` and rounds `(unitPrice * quantity) * (rate / 100)`.
- **Shipping tax:** follows the 5-tier priority in [Shipping Tax](shipping-tax.md).

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `isShippingTaxable` | Checkbox | `false` | Tax shipping globally (overridden by regional `ShippingTaxOverride` rules). |
| `shippingTaxGroupId` | Text | *(empty)* | Tax group GUID for fixed shipping tax. Empty uses `Proportional` mode. |

## Built-in: Avalara AvaTax (`avalara`)

Real-time tax calculation via the Avalara AvaTax REST API (US state/county/city sales tax, Canadian GST/HST/PST, EU VAT, product-specific rules).

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `accountId` | Text (required) | — | Numeric Avalara Account ID. |
| `licenseKey` | Password (required, sensitive) | — | Avalara License Key. |
| `companyCode` | Text (required) | `DEFAULT` | Avalara company code. |
| `environment` | Select (required) | `sandbox` | `sandbox` or `production`. |
| `enableLogging` | Checkbox | `false` | Logs API traffic to `%TEMP%/avalara-merchello.log` (debugging only). |
| `taxGroupMappings` | TaxGroupMapping | — | JSON map of Merchello `TaxGroupId` → Avalara tax code. |
| `shippingTaxCode` | Text | `FR020100` | Avalara freight/shipping tax code. |

**Tax code resolution & defaults:** line items resolve `taxGroupMappings[taxGroupId]` → `item.TaxCode` → `P0000000` (general tangible goods). Non-taxable items send `NT`; shipping sends `shippingTaxCode` (default `FR020100`).

**Transaction modes & shipping:**
- Returns `ShippingTaxConfigurationResult.ProviderCalculated()`, so Avalara determines shipping taxability from the full transaction.
- Checkout estimates (`IsEstimate = true`) submit `DocumentType.SalesOrder`; authoritative calls (`IsEstimate = false`) submit `DocumentType.SalesInvoice` using `CreateOrAdjustTransactionAsync` keyed by `ReferenceNumber` for idempotent retries and invoice edits.

**Fallback behavior on API failure:**
- **Checkout (`AllowEstimate = true`):** falls back to centralized Manual rates with `IsEstimated = true` and `EstimationReason = "ProviderUnavailable"`.
- **Invoice creation / editing (`AllowEstimate = false`):** fails closed and returns an error so invoices never lock unverified tax.

## Built-in: Stripe Tax (`stripe-tax`)

Real-time tax calculation via Stripe Tax (`Stripe.Tax.CalculationService` and `Stripe.Tax.SettingsService` using the bundled `Stripe.net` SDK). Supports US sales tax, EU/UK VAT, Canadian GST/HST/PST, and international jurisdictions configured in your Stripe Tax registrations.

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `apiKey` | Password (required, sensitive) | — | Stripe secret API key (`sk_test_*` or `sk_live_*`). |
| `taxGroupMappings` | TaxGroupMapping | — | JSON map of Merchello `TaxGroupId` → Stripe product tax code (`txcd_*`). |
| `defaultTaxCode` | Text | `txcd_99999999` | Fallback Stripe product tax code (General - Tangible Goods). |
| `shippingTaxCode` | Text | `txcd_92010001` | Stripe shipping tax code (`txcd_92010001`). |
| `enableLogging` | Checkbox | `false` | Enables debug-level diagnostic logging. |

- **Validation:** `ValidateConfigurationAsync()` calls `GET /v1/tax/settings` and verifies Stripe Tax status is `active`.
- **Tax behavior:** Always calculates tax as `exclusive` (added on top of net product and shipping prices) to match Merchello's order total calculation and prevent double taxation.
- **Tax code resolution:** `taxGroupMappings[taxGroupId]` → `item.TaxCode` → `defaultTaxCode` (`txcd_99999999`). Non-taxable items send `txcd_00000000`.
- **Shipping tax:** Returns `ShippingTaxConfigurationResult.ProviderCalculated()` and sends `ShippingCost` directly to Stripe Tax.

## Built-in: TaxJar (`taxjar`)

Real-time tax calculation via the TaxJar REST API v2 (`POST /v2/taxes` and `GET /v2/categories`) with zero extra NuGet dependencies.

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `apiToken` | Password (required, sensitive) | — | TaxJar API token (`Bearer` auth). |
| `environment` | Select (required) | `sandbox` | `sandbox` (`api.sandbox.taxjar.com`) or `production` (`api.taxjar.com`). |
| `fromCountry` | Text (required) | `US` | Ship-from origin ISO country code. |
| `fromState` | Text | — | Ship-from origin state/region code. |
| `fromZip` | Text | — | Ship-from origin postal/ZIP code. |
| `fromCity` | Text | — | Ship-from origin city. |
| `fromStreet` | Text | — | Ship-from origin street address. |
| `taxGroupMappings` | TaxGroupMapping | — | JSON map of Merchello `TaxGroupId` → TaxJar `product_tax_code` (e.g., `20010`). |
| `defaultTaxCode` | Text | — | Optional fallback TaxJar `product_tax_code` (blank = general taxable). |
| `enableLogging` | Checkbox | `false` | Enables debug-level diagnostic logging. |

- **Validation:** `ValidateConfigurationAsync()` calls `GET /v2/categories` with `x-api-version: 2022-01-24`.
- **Non-taxable items & shipping:** Non-taxable items are excluded from TaxJar taxable totals and receive `0` tax; returns `ShippingTaxConfigurationResult.ProviderCalculated()` and maps `breakdown.shipping.tax_collectable` (with `freight_taxable` residual fallback).

## Tax Pipeline Flow

1. `CheckoutService.CalculateBasketAsync()` (or `InvoiceService` / `InvoiceEditService`) builds `TaxableLineItem` inputs.
2. `ITaxOrchestrationService.CalculateAsync()` resolves the active provider.
3. For `manual`, orchestration delegates to centralized calculation (`ITaxCalculationService`).
4. For external providers, orchestration invokes `provider.CalculateOrderTaxAsync()`.
5. On success, provider line rates and shipping tax apply authoritatively; on failure, orchestration falls back to estimates (`AllowEstimate = true`) or fails closed (`AllowEstimate = false`).

!!! warning
    Never call `ITaxProvider` directly from controllers—always use `ITaxOrchestrationService` or checkout services. Only `Product`, `Custom`, and `Addon` line types are sent to external providers (`Discount` lines are excluded).

## Building a Custom Tax Provider

Extend `TaxProviderBase` in a class library referencing `Merchello.Core`. If your provider assembly is not already loaded at startup, pass it to `builder.AddMerchello(pluginAssemblies)`.

```csharp
public class MyTaxProvider : TaxProviderBase
{
    public override TaxProviderMetadata Metadata => new(
        Alias: "my-tax-provider",
        DisplayName: "My Tax Service",
        Icon: "icon-cloud",
        Description: "Tax calculation via My Tax Service API",
        SupportsRealTimeCalculation: true,
        RequiresApiCredentials: true,
        SetupInstructions: "Enter your API key from mytaxservice.com"
    );

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "apiKey",
                Label = "API Key",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true
            }
        ]);

    public override async Task<TaxCalculationResult> CalculateOrderTaxAsync(
        TaxCalculationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.IsTaxExempt)
        {
            return TaxCalculationResult.ZeroTax(request.LineItems);
        }

        var apiKey = GetRequiredConfigValue("apiKey");
        // Call external API and build LineTaxResult entries...
        return TaxCalculationResult.Successful(totalTax, lineResults, shippingTax);
    }
}
```

### `ITaxProvider` Methods & `TaxProviderBase` Helpers

| Method / Helper | Purpose |
| --- | --- |
| `CalculateOrderTaxAsync()` | Required. Calculates line item and shipping tax for `TaxCalculationRequest`. |
| `GetShippingTaxConfigurationAsync()` | Optional (defaults to `ProviderCalculated`). Returns shipping tax mode per location. |
| `ValidateConfigurationAsync()` | Optional (defaults to valid). Tests credentials via `POST /tax-providers/{alias}/test`. |
| `GetConfigurationFieldsAsync()` / `ConfigureAsync()` | Declares backoffice fields and receives saved `TaxProviderConfiguration`. |
| `GetConfigValue` / `GetRequiredConfigValue` / `GetConfigBool` / `GetConfigInt` | Typed config accessors on `TaxProviderBase`. |
| `GetTaxCodeForTaxGroup(taxGroupId)` / `GetShippingTaxCode()` | Reads `taxGroupMappings` JSON and `shippingTaxCode` from saved settings. |

See [Creating Tax Providers](../extending/creating-tax-providers.md) for a full implementation walkthrough.
