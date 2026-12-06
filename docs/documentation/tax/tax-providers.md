---
description: Compare Merchello's 4 built-in tax providers (Manual, Avalara AvaTax, Stripe Tax, TaxJar), map Tax Groups safely, test credentials, and activate in the backoffice.
---

# Tax Providers

Merchello ships with **four built-in `ITaxProvider` implementations** — **Manual Tax Rates** (`manual`), **Avalara AvaTax** (`avalara`), **Stripe Tax** (`stripe-tax`), and **TaxJar** (`taxjar`) — and auto-discovers custom providers via `ExtensionManager`. Only **one** tax provider can be active at a time.

## Choosing a Tax Provider

| Provider | Best For | Jurisdictions | Origin Address Required | Transaction Recording | Sandbox Mode | Fallback Behavior |
|----------|----------|---------------|-------------------------|-----------------------|--------------|-------------------|
| **[Manual Tax Rates](#built-in-manual-tax-provider-manual)** (`manual`) | Single-rate stores, UK/EU VAT with known rates | Country & state/region table overrides | No | Local Merchello invoices only | N/A | Always available (also serves as fallback for external providers) |
| **[Avalara AvaTax](#built-in-avalara-avatax-avalara)** (`avalara`) | Enterprise US/Canada/EU nexus & automated compliance filing | Rooftop-level US/CA, EU VAT, global | Uses Avalara company / warehouse origin | Yes (`SalesOrder` estimates → idempotent `SalesInvoice` on order creation) | `environment: sandbox` | Checkout → Manual fallback (`ProviderUnavailable`); Invoice → fails closed |
| **[Stripe Tax](#built-in-stripe-tax-stripe-tax)** (`stripe-tax`) | Stores already on Stripe wanting turnkey real-time tax | US, UK, EU, CA & global jurisdictions registered in Stripe Tax | Configured in Stripe Tax Dashboard | Real-time calculation API (exclusive) | Stripe test key (`sk_test_*`) | Checkout → Manual fallback (`ProviderUnavailable`); Invoice → fails closed |
| **[TaxJar](#built-in-taxjar-taxjar)** (`taxjar`) | US & North American sales tax with zero extra NuGet packages | US, CA, EU, AU via TaxJar API v2 | Yes (`fromCountry`, `fromState`, `fromZip`, `fromCity`, `fromStreet` in settings) | Real-time calculation API (`POST /v2/taxes`) | `environment: sandbox` (`api.sandbox.taxjar.com`) | Checkout → Manual fallback (`ProviderUnavailable`); Invoice → fails closed |

## Step-by-Step Setup & Safe Testing

Follow this sequence in **Merchello > Providers > Tax** whenever setting up or switching tax providers:

1. **Keep reasonable Manual rates as a safety net:** Before activating Avalara, Stripe Tax, or TaxJar, create your **Tax Groups** (e.g., Standard, Reduced, Digital, Exempt) and set sensible baseline percentages under **Manual Tax Rates > Configure**. If an external tax API ever suffers an outage while shoppers are browsing checkout, Merchello falls back to your Manual rates as an estimate (`IsTaxEstimated = true`) instead of showing `0%` tax.
2. **Configure your external provider in sandbox/test mode:** Click **Configure** on **Avalara AvaTax**, **Stripe Tax**, or **TaxJar**, enter your sandbox/test credentials (sensitive fields are encrypted at rest via `IProviderSettingsProtector` and masked as `********`), and save.
3. **Map every Tax Group to a provider tax code:** In the same **Configure** modal, map each Merchello Tax Group to the provider's official tax code (for example, digital downloads, clothing, food, or zero-rated books).
4. **Test before switching live traffic:** Click **Test** on the provider card (calls `ValidateConfigurationAsync()` / test calculation) to confirm credentials, registrations, and origin settings pass without affecting live checkout.
5. **Activate the provider:** Click **Set Active** (automatically deactivates the previously active provider). When moving to production, update credentials to live keys, switch `environment` to `production`, and re-run **Test**.

!!! warning "Unmapped Tax Groups fall back to general tangible goods"
    If you leave a Merchello Tax Group unmapped in `taxGroupMappings`, external providers treat those products as **general tangible goods** (`P0000000` in Avalara, `txcd_99999999` in Stripe Tax, or general taxable in TaxJar). Always map reduced-rate, zero-rated, digital, or tax-exempt groups explicitly so customers aren't over-taxed.

## Provider Architecture

`TaxProviderManager` (`ITaxProviderManager`) discovers `ITaxProvider` implementations via `ExtensionManager`, loads settings from `ProviderConfiguration`, and enforces a single active provider:

- Activating a provider automatically deactivates the previously active provider.
- If no provider is explicitly active, `GetActiveProviderAsync()` automatically activates `manual` (or the first discovered provider).
- Provider settings JSON is encrypted at rest via `IProviderSettingsProtector`. Fields marked `IsSensitive = true` are masked (`********`) in API responses and preserve their stored secret when submitted empty or masked.
- Manage providers under **Merchello > Providers > Tax** or via `/umbraco/api/v1/tax-providers` (`GET`, `GET /active`, `GET /{alias}/fields`, `PUT /{alias}/activate`, `PUT /{alias}/settings`, `POST /{alias}/test`).

---

## Built-in: Manual Tax Provider (`manual`)

Default provider using backoffice Tax Groups, Tax Group Rates, and Shipping Tax Overrides — no external credentials required.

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

- **Tax code resolution & defaults:** line items resolve `taxGroupMappings[taxGroupId]` → `item.TaxCode` → `P0000000` (general tangible goods). Non-taxable items send `NT`; shipping sends `shippingTaxCode` (default `FR020100`).
- **Transaction modes & shipping:** returns `ShippingTaxConfigurationResult.ProviderCalculated()`, so Avalara determines shipping taxability from the full transaction. Checkout estimates (`IsEstimate = true`) submit `DocumentType.SalesOrder`; authoritative calls (`IsEstimate = false`) submit `DocumentType.SalesInvoice` using `CreateOrAdjustTransactionAsync` keyed by `ReferenceNumber` for idempotent retries and invoice edits.
- **Fallback behavior on API failure:** Checkout (`AllowEstimate = true`) falls back to centralized Manual rates with `IsEstimated = true` and `EstimationReason = "ProviderUnavailable"`. Invoice creation/editing (`AllowEstimate = false`) fails closed and returns an error so invoices never lock unverified tax.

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

---

## Tax Pipeline Flow

1. `CheckoutService.CalculateBasketAsync()` (or `InvoiceService` / `InvoiceEditService`) builds `TaxableLineItem` inputs.
2. `ITaxOrchestrationService.CalculateAsync()` resolves the active provider.
3. For `manual`, orchestration delegates to centralized calculation (`ITaxCalculationService`).
4. For external providers, orchestration invokes `provider.CalculateOrderTaxAsync()`.
5. On success, provider line rates and shipping tax apply authoritatively; on failure, orchestration falls back to estimates (`AllowEstimate = true`) or fails closed (`AllowEstimate = false`).

!!! warning "Orchestration boundary"
    Never call `ITaxProvider` directly from controllers — always use `ITaxOrchestrationService` or checkout services. Only `Product`, `Custom`, and `Addon` line types are sent to external providers (`Discount` lines are excluded).

## `ITaxProvider` Methods & `TaxProviderBase` Helpers

Extend `TaxProviderBase` to integrate another tax engine — `ExtensionManager` discovers implementations automatically and surfaces them under **Merchello > Providers > Tax**.

| Method / Helper | Purpose |
| --- | --- |
| `CalculateOrderTaxAsync()` | Required. Calculates line item and shipping tax for `TaxCalculationRequest`. |
| `GetShippingTaxConfigurationAsync()` | Optional (defaults to `ProviderCalculated`). Returns shipping tax mode per location. |
| `ValidateConfigurationAsync()` | Optional (defaults to valid). Tests credentials via `POST /tax-providers/{alias}/test`. |
| `GetConfigurationFieldsAsync()` / `ConfigureAsync()` | Declares backoffice fields and receives saved `TaxProviderConfiguration`. |
| `GetConfigValue` / `GetRequiredConfigValue` / `GetConfigBool` / `GetConfigInt` | Typed config accessors on `TaxProviderBase`. |
| `GetTaxCodeForTaxGroup(taxGroupId)` / `GetShippingTaxCode()` | Reads `taxGroupMappings` JSON and `shippingTaxCode` from saved settings. |

See [Creating Tax Providers](../extending/creating-tax-providers.md) for a complete implementation walkthrough.

## Next Steps

- [Tax System Overview](tax-overview.md) — Tax Groups, geographic rates, and inclusive vs exclusive display
- [Shipping Tax](shipping-tax.md) — shipping tax modes, overrides, and proportional VAT
- [Creating Tax Providers](../extending/creating-tax-providers.md) — building a custom tax engine integration
