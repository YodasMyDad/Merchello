---
description: Compare Merchello's 4 built-in tax providers (Manual, Avalara AvaTax, Stripe Tax, TaxJar), map Tax Groups safely, test credentials, and activate in the backoffice.
---

# Tax Providers

Merchello ships **four built-in `ITaxProvider` implementations** (`manual`, `avalara`, `stripe-tax`, `taxjar`) and auto-discovers custom providers via `ExtensionManager`. Only **one** tax provider is active at a time. For how providers run inside checkout and invoicing (including `AllowEstimate` fallback vs fail-closed rules), see [Tax Pipeline Flow](tax-overview.md#tax-pipeline-flow).

## Comparing Built-in Providers

| Provider | Best For | Jurisdictions | Origin Address | Transaction Lifecycle | Sandbox Mode |
| --- | --- | --- | --- | --- | --- |
| **[Manual](#manual-tax-provider-manual)** (`manual`) | Single-rate stores, known UK/EU VAT tables | Country & state/region overrides | Not required | Local Merchello invoices only | N/A *(also fallback for external providers)* |
| **[Avalara AvaTax](#avalara-avatax-avalara)** (`avalara`) | Enterprise US/CA/EU nexus & Managed Returns filing | Rooftop US/CA, EU VAT, global | Forwards warehouse `OriginAddress` (`shipFrom`); falls back to Avalara company location | `SalesOrder` estimates → idempotent `SalesInvoice` (`CreateOrAdjust`); opt-in commit, void & refund | `environment: sandbox` |
| **[Stripe Tax](#stripe-tax-stripe-tax)** (`stripe-tax`) | Stores on Stripe wanting turnkey live tax | Registered Stripe Tax jurisdictions | Forwards warehouse `OriginAddress` (`ship_from_details`); falls back to Stripe Head Office | Real-time calculation API (exclusive & inclusive); opt-in `create_from_calculation` & `create_reversal` | Test key (`sk_test_*` / `rk_test_*`) |
| **[TaxJar](#taxjar-taxjar)** (`taxjar`) | US/North American sales tax, zero extra NuGet packages | US, CA, EU, AU (API v2 `2022-01-24`) | Forwards warehouse `OriginAddress`, falling back to configured `fromCountry`/`State`/`Zip`/`City`/`Street` | Real-time `POST /v2/taxes`; opt-in order & refund reporting (`/v2/transactions/*`) | `environment: sandbox` (`api.sandbox.taxjar.com`) |

## Setup, Activation & Architecture

Manage providers under **Merchello → Configuration → Providers → Tax** or via `/umbraco/api/v1/tax-providers` (`GET`, `GET /active`, `GET /{alias}/fields`, `PUT /{alias}/activate`, `PUT /{alias}/settings`, `POST /{alias}/test`):

1. **Configure Manual fallback rates first:** Create Tax Groups and baseline percentages under **Manual Tax Rates → Configure** so checkout degrades gracefully (`IsTaxEstimated = true`, `ProviderUnavailable`) instead of `0%` during external outages.
2. **Enter sandbox/test credentials:** Click **Configure** on the target provider. Settings persist encrypted at rest via `IProviderSettingsProtector`; fields marked `IsSensitive = true` mask as `********` and preserve stored secrets when submitted empty/masked.
3. **Map every Tax Group (`taxGroupMappings`):** Map each Merchello Tax Group to the provider's official tax code.
4. **Test before switching traffic:** Click **Test** (`ValidateConfigurationAsync()`) to verify credentials, active company/registrations/nexus regions, and origin settings without affecting checkout.
5. **Activate:** Click **Set Active** (deactivates the previously active provider). If no provider is persisted as active yet, `TaxProviderManager.GetActiveProviderAsync()` auto-activates **only** the built-in `manual` provider—it **never** auto-activates a third-party tax provider if `manual` is unavailable.

!!! danger "DataProtection Key Loss & Fail-Closed Protection"
    If an active tax provider is persisted in the database (`TaxProviderManager.HasFailedActiveProviderAsync() == true`) but fails DataProtection decryption or `ConfigureAsync()` on load (for example, after migrating databases without preserving ASP.NET Core DataProtection keys):

    - `TaxProviderManager` logs an error and returns `null` **without** overwriting your persisted active provider with `manual`.
    - `TaxOrchestrationService` falls back to Manual estimated rates (`IsTaxEstimated = true`, `TaxEstimationReason = "ProviderUnavailable"`) during checkout browsing (`AllowEstimate = true`), and **fails closed** (`TaxOrchestrationResult.Failure`) on authoritative invoice creation and editing (`AllowEstimate = false`) so orders are never locked with unverified tax.
    - Re-enter and save your provider credentials (or restore your DataProtection key ring) to resume authoritative tax calculations.

!!! warning "Unmapped Tax Groups default to general tangible goods"
    Unmapped groups fall back to general tangible goods (`P0000000` in Avalara, `txcd_99999999` in Stripe Tax, general taxable in TaxJar). Always map reduced-rate, zero-rated, digital, or tax-exempt groups explicitly.

---

## Manual Tax Provider (`manual`)

Uses backoffice Tax Groups, Tax Group Rates, and Shipping Tax Overrides with zero external credentials. Resolves line rates via `ITaxService.GetApplicableRateAsync(taxGroupId, countryCode, stateCode)` (memoized per `TaxGroupId` per request) and supports both tax-exclusive and tax-inclusive (`PricesIncludeTax` / `ShippingPricesIncludeTax`) calculations; shipping tax follows the 5-tier priority in [Shipping Tax](shipping-tax.md).

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `isShippingTaxable` | Checkbox | `false` | Tax shipping globally (overridden by regional `ShippingTaxOverride` rules) |
| `shippingTaxGroupId` | Text | *(empty)* | Tax group GUID for fixed shipping tax; empty uses `Proportional` mode |

## Avalara AvaTax (`avalara`)

Real-time tax via the Avalara AvaTax REST v2 API (`Avalara.AvaTax` 26.11.1 SDK with pooled `IHttpClientFactory`). Supports US rooftop state/county/city sales tax, Canadian GST/HST/PST, and EU/global VAT.

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `accountId` | Text (required) | - | Positive numeric Avalara Account ID |
| `licenseKey` | Password (required, sensitive) | - | Avalara License Key |
| `companyCode` | Text (required) | `DEFAULT` | Avalara company code (verified active during **Test**) |
| `environment` | Select (required) | `sandbox` | `sandbox` or `production` |
| `enableLogging` | Checkbox | `false` | Emits Debug-level diagnostic logs via `ILogger` (debugging only) |
| `taxGroupMappings` | TaxGroupMapping | - | JSON map of Merchello `TaxGroupId` → Avalara tax code |
| `shippingTaxCode` | Text | `FR020100` | Avalara freight/shipping tax code |
| `commitTransactions` | Checkbox | `false` | Opt-in lifecycle sync: commits `SalesInvoice` on payment, voids on cancellation, and records `ReturnInvoice` on refunds |

- **Validation & origin:** `ValidateConfigurationAsync()` checks both `PingAsync()` and `QueryCompaniesAsync()` to verify the configured `companyCode` exists and is active. When a warehouse `OriginAddress` is supplied, it is forwarded as `addresses.shipFrom`.
- **Tax codes & B2B VAT:** `taxGroupMappings[taxGroupId]` → `item.TaxCode` → `P0000000`; non-taxable items send `NT`; shipping sends `shippingTaxCode`. International/EU VAT IDs in `TaxExemptionNumber` map to `businessIdentificationNo` (enabling EU reverse charge), while US/CA exemption certificates map to `exemptionNo` (when `IsTaxExempt = true`, `exemptionNo` is also populated so Avalara's ledger stays `$0` alongside Merchello's tax-exempt invoice).
- **Transactions & lifecycle:** Estimates (`IsEstimate = true`) submit `DocumentType.SalesOrder`; authoritative calls (`IsEstimate = false`) submit `DocumentType.SalesInvoice` via `CreateOrAdjustTransactionAsync` (`AdjustmentReason.Other`) keyed by a deterministic ≤50-char document code so invoice retries and edits adjust cleanly. When `commitTransactions` is enabled, `TaxTransactionLifecycleHandler` commits paid invoices (skipping exempt/zero-line orders with no `TransactionId`), voids unrefunded cancellations (or issues only a remainder refund if partially refunded to prevent double-crediting), and records full/percentage refunds.

## Stripe Tax (`stripe-tax`)

Real-time tax via `Stripe.Tax.CalculationService`, `SettingsService`, `RegistrationService`, and `TransactionService` (`Stripe.net` 53.2.1 SDK with pooled `IHttpClientFactory`).

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `apiKey` | Password (required, sensitive) | - | Stripe secret (`sk_test_*` / `sk_live_*`) or restricted (`rk_*`) API key (publishable `pk_*` keys are rejected) |
| `taxGroupMappings` | TaxGroupMapping | - | JSON map of Merchello `TaxGroupId` → Stripe tax code (`txcd_*`) |
| `defaultTaxCode` | Text | `txcd_99999999` | Fallback Stripe product tax code (General - Tangible Goods) |
| `shippingTaxCode` | Text | `txcd_92010001` | Stripe shipping tax code |
| `recordTransactions` | Checkbox | `false` | Opt-in lifecycle sync: calls `create_from_calculation` when paid and `create_reversal` on cancellations/refunds (leave off if Stripe Checkout/Billing automatic tax is already recording transactions) |
| `enableLogging` | Checkbox | `false` | Debug-level diagnostic logging |

- **Validation & registrations:** `ValidateConfigurationAsync()` checks `GET /v1/tax/settings` for `active` status and best-effort inspects `GET /v1/tax/registrations?status=active` (surfacing a warning if zero jurisdictions are registered).
- **Pricing, origin, B2B VAT & pagination:** Sends `inclusive` or `exclusive` `tax_behavior` matching `PricesIncludeTax` / `ShippingPricesIncludeTax` (when `EnableCrossBorderDynamicVat` or `IsTaxExempt` is active, Merchello strips embedded home VAT before calling Stripe Tax). Forwards `OriginAddress` via `ship_from_details` (including US postal code validation), strictly validates recognized international VAT/GST IDs (`eu_vat` with Greek `GR` → `EL` normalization, `gb_vat`, `ch_vat`, `no_vat`, `au_abn`, `nz_gst`, `ca_bn`, `sg_gst`, `jp_cn`, `za_vat` — omitting US state resale permits so Stripe never returns `tax_id_invalid`), guards Stripe's ±31-day `tax_date` window when editing historical invoices, paginates `CalculationLineItemService.ListAsync` beyond 10 lines, handles Stripe zero-/three-decimal currency rules (`UGX`, `ISK`, `KWD`, etc.), and caps partial reversals to the Stripe-covered order total with deterministic `IdempotencyKey`s.

## TaxJar (`taxjar`)

Real-time tax via TaxJar SmartCalcs REST API v2 (`x-api-version: 2022-01-24`) with zero extra NuGet packages and pooled `IHttpClientFactory`.

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `apiToken` | Password (required, sensitive) | - | TaxJar API token (`Bearer` auth) |
| `environment` | Select (required) | `sandbox` | `sandbox` (`api.sandbox.taxjar.com`) or `production` (`api.taxjar.com`) |
| `fromCountry` | Text (required) | Store default (`US`) | Default 2-letter ISO ship-from country code |
| `fromState` / `fromZip` / `fromCity` / `fromStreet` | Text | - | Default ship-from origin address fields (overridden by warehouse `OriginAddress` when present) |
| `taxGroupMappings` | TaxGroupMapping | - | JSON map of `TaxGroupId` → TaxJar `product_tax_code` (e.g., `20010`) |
| `defaultTaxCode` | Text | - | Optional fallback `product_tax_code` (blank = general taxable) |
| `recordTransactions` | Checkbox | `false` | Opt-in lifecycle sync: reports paid orders (`POST`/`PUT /v2/transactions/orders`), deletes cancelled orders, and submits negative refunds (`POST /v2/transactions/refunds`) |
| `enableLogging` | Checkbox | `false` | Debug-level diagnostic logging |

- **Validation, USD conversion & behavior:** `ValidateConfigurationAsync()` calls `GET /v2/categories` and best-effort inspects `GET /v2/nexus/regions` (surfacing a warning if zero nexus regions are configured). Because TaxJar API v2 is USD-denominated, non-USD calculations, order commits, and refunds automatically convert via `IExchangeRateCache` (`currencyCode → USD`) and fail closed if no USD exchange rate is available. Forwards warehouse `OriginAddress` and `customer_id`, supports optional `taxjar:exemption_type` overrides, backs out embedded home VAT when `PricesIncludeTax`/`ShippingPricesIncludeTax = true` (including net-weighted shipping fallback and line-level discounts), parses US, Canadian (`gst`/`pst`/`qst`), and EU/AU (`country_tax_rate`/`country_tax_collectable`) breakdowns, formats `429` rate-limit responses with `Retry-After` guidance, and reconciles `TotalTax` to `tax.amount_to_collect`.

## When the Provider Does Not Answer

With transaction recording on, a sale, change, refund or cancellation can fail at the provider, for example by a timeout. The order goes on as normal and Merchello:

1. Marks the invoice and adds a staff note to it.
2. Sends it again after 5 minutes, 15 minutes, 1 hour, 4 hours, 12 hours and then once a day. For an invoice that is more than 10 days old this can be up to an hour later.
3. Stops after 12 attempts. A last staff note then asks you to correct the records at the provider. The reason of every failure is in the log.

A request without an answer may have been recorded all the same. So Merchello first repeats exactly that request, with the same reference and amount, also when the order has changed since. The provider then records it only once. After its answer Merchello sends the difference: the change of the sale and then its refunds in order, or the cancellation. Until then nothing else is sent for that invoice. If the provider never answers, the last staff note tells you which sale, refund or cancellation to look for there, with its amount and reference. The next change of the invoice makes Merchello try again.

When the provider answers that a request is not valid, it has recorded nothing. Merchello then sends the amounts of the order as they are at the next attempt.

While the order is on hold, or while the provider cannot be used, nothing can be sent. Merchello then looks again every hour, and this does not count as an attempt. A provider cannot be used when it is no longer installed, or when its saved settings cannot be read, for example after the data protection keys were lost. A staff note on the invoice then tells you: nothing is recorded until somebody enters the settings again. Every attempt compares the order with what the provider has confirmed, so an order that was cancelled or refunded in the meantime ends up right.

The sale at the provider, less its refunds, ends at what you keep:

- A refund of money that the customer paid above the invoice total, for example after you lowered the order, is not sent. The provider already has the lower amount. When a refund goes further than that, only the part below the invoice total is sent.
- When you raise a paid order, the higher amount is sent once the customer has paid the rest.
- When you lower a partly paid order to what was paid, the sale is sent then.
- A provider cannot take a refund back. When the customer pays again after a refund that was sent, or you change the tax of such an order, a staff note asks you to correct the sale at the provider.

An order that is on hold and partly refunded is recorded when it is released: the sale first, then the refund.

### Returns Settled With Store Credit

When goods come back and you settle the return with store credit, the provider gets a return for that amount, as for a refund of money. It is sent once, and it stays when you cancel the gift card later: the goods are still back. A gift card that you give away without a return is not a tax return, so nothing is sent for it. Returns that were settled with store credit before you installed the first version that does this are not sent: correct those at the provider by hand.

### Subscription Renewals

Your payment gateway charges a renewal without asking the tax provider. With transaction recording on, Merchello sends the sale a few minutes after the renewal, with the amounts that were paid. The charge never changes because of it. Refunds and cancellations of a renewal follow as for any order.

- **Rate:** the renewal holds tax at the rate that the provider gave when the subscription was sold, also when that was 0%. When you sold it with your own rates and chose the provider later, your own rate of today counts.
- **Avalara** records the tax that was paid with a [tax override](https://developer.avalara.com/products/avatax/api/models/TaxOverrideModel/). **TaxJar** records the amounts that it is sent. **Stripe Tax** only records its own calculations, so it gets the total that was paid with the tax inside it.
- When the provider works out another tax than the customer paid, a staff note on the invoice says so. Nothing is changed.
- When Stripe Billing itself calculates the tax of a subscription (automatic tax), Stripe [files the renewal and its refunds](https://docs.stripe.com/tax/reports). Merchello then sends nothing.
- When the provider cannot be loaded at that moment, the sale is sent later. If Merchello cannot tell which provider it is, a staff note asks you to enter the sale by hand.
- Renewals from before you installed the first version that does this are never sent.

### When the Site Stops Right After a Payment

The site can stop after it saved a payment and before it told the provider. So once an hour Merchello looks at new payments that are more than 15 minutes old, and sends the sales that the provider was never told about, at most 50 at a time. If there are more, it goes on after 5 minutes. Payments for invoices that are more than 2 days old are looked at once a day. It starts with payments made after you installed the first version that does this, so older sales are never sent. It also leaves out sales that were paid while `recordTransactions` was off, and payments from an order import, because your old shop has reported those.

This check does not find:

- A refund, a cancellation or the release of an order on hold that was lost because the site stopped at that moment.
- A payment for an invoice that is more than 180 days old, or a payment that was made more than 180 days before the check, for example because the site was off.
- A payment that was made in the first moments after the upgrade, before Merchello stored the starting time.

Compare the records at your provider with your orders when the site stopped unexpectedly.

## `ITaxProvider`, `ITaxTransactionLifecycleProvider` & `TaxProviderBase` Helpers

Extend `TaxProviderBase` to add a custom engine (`ExtensionManager` auto-discovers it), and optionally implement `ITaxTransactionLifecycleProvider` to participate in post-payment commit, cancellation void, and refund reporting:

| Method / Helper | Purpose |
| --- | --- |
| `CalculateOrderTaxAsync()` | Required. Calculates line item and shipping tax for `TaxCalculationRequest` (including optional `OriginAddress`). |
| `GetShippingTaxConfigurationAsync()` | Optional (defaults to `ProviderCalculated`). Returns shipping tax mode per location. |
| `ValidateConfigurationAsync()` | Optional (defaults to valid). Tests credentials via `POST /tax-providers/{alias}/test`. |
| `CommitTransactionAsync()` / `VoidTransactionAsync()` / `RefundTransactionAsync()` | Optional (`ITaxTransactionLifecycleProvider`). Invoked by `TaxTransactionLifecycleHandler` on paid, cancelled, and refunded invoices. Return `Failed(...)` or throw when it is not certain that the provider recorded the change: it is then sent again with the same references, so a change that the provider already has must return `Succeeded(...)`. When `IsTaxCollectedWithoutProvider` is true, for a subscription renewal, there is no calculation and `TransactionId` can be empty: record the amounts of the request, and return your own tax in `ProviderTax` with `Succeeded(transactionId, providerTax)`, so that staff hear about a difference. |
| `GetConfigurationFieldsAsync()` / `ConfigureAsync()` | Declares backoffice fields and receives saved `TaxProviderConfiguration`. |
| `GetConfigValue` / `GetRequiredConfigValue` / `GetConfigBool` / `GetConfigInt` | Typed config accessors on `TaxProviderBase`. |
| `GetTaxCodeForTaxGroup(taxGroupId)` / `GetShippingTaxCode()` | Lock-free lookup of pre-parsed `taxGroupMappings` and `shippingTaxCode`. |

## Next Steps

- [Tax System Overview](tax-overview.md): Tax Groups, geographic rates, pipeline flow, and inclusive vs exclusive display
- [Shipping Tax](shipping-tax.md): shipping tax modes, overrides, and proportional VAT
- [Creating Tax Providers](../extending/creating-tax-providers.md): building a custom tax engine integration
