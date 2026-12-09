---
description: Compare Merchello's 4 built-in tax providers (Manual, Avalara AvaTax, Stripe Tax, TaxJar), map Tax Groups safely, test credentials, and activate in the backoffice.
---

# Tax Providers

Merchello ships **four built-in `ITaxProvider` implementations** (`manual`, `avalara`, `stripe-tax`, `taxjar`) and auto-discovers custom providers via `ExtensionManager`. Only **one** tax provider is active at a time. For how providers run inside checkout and invoicing (including `AllowEstimate` fallback vs fail-closed rules), see [Tax Pipeline Flow](tax-overview.md#tax-pipeline-flow).

## Comparing Built-in Providers

| Provider | Best For | Jurisdictions | Origin Address Required | Transaction Recording | Sandbox Mode |
| --- | --- | --- | --- | --- | --- |
| **[Manual](#manual-tax-provider-manual)** (`manual`) | Single-rate stores, known UK/EU VAT tables | Country & state/region overrides | No | Local Merchello invoices only | N/A *(also fallback for external providers)* |
| **[Avalara AvaTax](#avalara-avatax-avalara)** (`avalara`) | Enterprise US/CA/EU nexus & compliance filing | Rooftop US/CA, EU VAT, global | Avalara company / warehouse origin | `SalesOrder` estimates → idempotent `SalesInvoice` on order creation | `environment: sandbox` |
| **[Stripe Tax](#stripe-tax-stripe-tax)** (`stripe-tax`) | Stores on Stripe wanting turnkey live tax | Registered Stripe Tax jurisdictions | Configured in Stripe Tax Dashboard | Real-time calculation API (exclusive) | Test key (`sk_test_*`) |
| **[TaxJar](#taxjar-taxjar)** (`taxjar`) | US/North American sales tax, zero extra NuGet packages | US, CA, EU, AU (API v2) | Yes (`fromCountry`/`State`/`Zip`/`City`/`Street`) | Real-time calculation API (`POST /v2/taxes`) | `environment: sandbox` (`api.sandbox.taxjar.com`) |

## Setup, Activation & Architecture

Manage providers under **Merchello > Providers > Tax** or via `/umbraco/api/v1/tax-providers` (`GET`, `GET /active`, `GET /{alias}/fields`, `PUT /{alias}/activate`, `PUT /{alias}/settings`, `POST /{alias}/test`):

1. **Configure Manual fallback rates first:** Create Tax Groups and baseline percentages under **Manual Tax Rates > Configure** so checkout degrades gracefully (`IsTaxEstimated = true`, `ProviderUnavailable`) instead of `0%` during external outages.
2. **Enter sandbox/test credentials:** Click **Configure** on the target provider. Settings persist encrypted at rest via `IProviderSettingsProtector`; fields marked `IsSensitive = true` mask as `********` and preserve stored secrets when submitted empty/masked.
3. **Map every Tax Group (`taxGroupMappings`):** Map each Merchello Tax Group to the provider's official tax code.
4. **Test before switching traffic:** Click **Test** (`ValidateConfigurationAsync()`) to verify credentials, registrations, and origin settings without affecting checkout.
5. **Activate:** Click **Set Active** (deactivates the previously active provider; `TaxProviderManager.GetActiveProviderAsync()` auto-activates `manual` or the first discovered provider if none is active).

!!! warning "Unmapped Tax Groups default to general tangible goods"
    Unmapped groups fall back to general tangible goods (`P0000000` in Avalara, `txcd_99999999` in Stripe Tax, general taxable in TaxJar). Always map reduced-rate, zero-rated, digital, or tax-exempt groups explicitly.

---

## Manual Tax Provider (`manual`)

Uses backoffice Tax Groups, Tax Group Rates, and Shipping Tax Overrides with zero external credentials. Resolves line rates via `ITaxService.GetApplicableRateAsync(taxGroupId, countryCode, stateCode)` and rounds `(unitPrice * quantity) * (rate / 100)`; shipping tax follows the 5-tier priority in [Shipping Tax](shipping-tax.md).

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `isShippingTaxable` | Checkbox | `false` | Tax shipping globally (overridden by regional `ShippingTaxOverride` rules) |
| `shippingTaxGroupId` | Text | *(empty)* | Tax group GUID for fixed shipping tax; empty uses `Proportional` mode |

## Avalara AvaTax (`avalara`)

Real-time tax via the Avalara AvaTax REST API (US state/county/city sales tax, Canadian GST/HST/PST, EU VAT).

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `accountId` | Text (required) | - | Numeric Avalara Account ID |
| `licenseKey` | Password (required, sensitive) | - | Avalara License Key |
| `companyCode` | Text (required) | `DEFAULT` | Avalara company code |
| `environment` | Select (required) | `sandbox` | `sandbox` or `production` |
| `enableLogging` | Checkbox | `false` | Logs API traffic to `%TEMP%/avalara-merchello.log` (debugging only) |
| `taxGroupMappings` | TaxGroupMapping | - | JSON map of Merchello `TaxGroupId` → Avalara tax code |
| `shippingTaxCode` | Text | `FR020100` | Avalara freight/shipping tax code |

- **Tax codes:** `taxGroupMappings[taxGroupId]` → `item.TaxCode` → `P0000000`; non-taxable items send `NT`; shipping sends `shippingTaxCode`.
- **Transactions & shipping:** Returns `ShippingTaxConfigurationResult.ProviderCalculated()`. Estimates (`IsEstimate = true`) submit `DocumentType.SalesOrder`; authoritative calls (`IsEstimate = false`) submit `DocumentType.SalesInvoice` via `CreateOrAdjustTransactionAsync` keyed by `ReferenceNumber` for idempotent retries and edits.

## Stripe Tax (`stripe-tax`)

Real-time tax via `Stripe.Tax.CalculationService` and `Stripe.Tax.SettingsService` (bundled `Stripe.net` SDK).

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `apiKey` | Password (required, sensitive) | - | Stripe secret API key (`sk_test_*` or `sk_live_*`) |
| `taxGroupMappings` | TaxGroupMapping | - | JSON map of Merchello `TaxGroupId` → Stripe tax code (`txcd_*`) |
| `defaultTaxCode` | Text | `txcd_99999999` | Fallback Stripe product tax code (General - Tangible Goods) |
| `shippingTaxCode` | Text | `txcd_92010001` | Stripe shipping tax code |
| `enableLogging` | Checkbox | `false` | Debug-level diagnostic logging |

- **Validation & behavior:** `ValidateConfigurationAsync()` checks `GET /v1/tax/settings` for `active` status. Always calculates `exclusive` tax on net product and shipping prices to prevent double taxation.
- **Tax codes & shipping:** `taxGroupMappings[taxGroupId]` → `item.TaxCode` → `defaultTaxCode`; non-taxable items send `txcd_00000000`; returns `ShippingTaxConfigurationResult.ProviderCalculated()` and forwards `ShippingCost`.

## TaxJar (`taxjar`)

Real-time tax via TaxJar REST API v2 (`POST /v2/taxes` and `GET /v2/categories`) with zero extra NuGet packages.

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `apiToken` | Password (required, sensitive) | - | TaxJar API token (`Bearer` auth) |
| `environment` | Select (required) | `sandbox` | `sandbox` (`api.sandbox.taxjar.com`) or `production` (`api.taxjar.com`) |
| `fromCountry` | Text (required) | `US` | Ship-from origin ISO country code |
| `fromState` / `fromZip` / `fromCity` / `fromStreet` | Text | - | Ship-from origin address fields |
| `taxGroupMappings` | TaxGroupMapping | - | JSON map of `TaxGroupId` → TaxJar `product_tax_code` (e.g., `20010`) |
| `defaultTaxCode` | Text | - | Optional fallback `product_tax_code` (blank = general taxable) |
| `enableLogging` | Checkbox | `false` | Debug-level diagnostic logging |

- **Validation & behavior:** `ValidateConfigurationAsync()` calls `GET /v2/categories` (`x-api-version: 2022-01-24`). Non-taxable items are excluded from taxable totals (`0` tax); returns `ShippingTaxConfigurationResult.ProviderCalculated()` and maps `breakdown.shipping.tax_collectable` (with `freight_taxable` residual fallback).

## `ITaxProvider` & `TaxProviderBase` Helpers

Extend `TaxProviderBase` to add a custom engine (`ExtensionManager` auto-discovers it):

| Method / Helper | Purpose |
| --- | --- |
| `CalculateOrderTaxAsync()` | Required. Calculates line item and shipping tax for `TaxCalculationRequest`. |
| `GetShippingTaxConfigurationAsync()` | Optional (defaults to `ProviderCalculated`). Returns shipping tax mode per location. |
| `ValidateConfigurationAsync()` | Optional (defaults to valid). Tests credentials via `POST /tax-providers/{alias}/test`. |
| `GetConfigurationFieldsAsync()` / `ConfigureAsync()` | Declares backoffice fields and receives saved `TaxProviderConfiguration`. |
| `GetConfigValue` / `GetRequiredConfigValue` / `GetConfigBool` / `GetConfigInt` | Typed config accessors on `TaxProviderBase`. |
| `GetTaxCodeForTaxGroup(taxGroupId)` / `GetShippingTaxCode()` | Reads `taxGroupMappings` JSON and `shippingTaxCode`. |

## Next Steps

- [Tax System Overview](tax-overview.md): Tax Groups, geographic rates, pipeline flow, and inclusive vs exclusive display
- [Shipping Tax](shipping-tax.md): shipping tax modes, overrides, and proportional VAT
- [Creating Tax Providers](../extending/creating-tax-providers.md): building a custom tax engine integration
