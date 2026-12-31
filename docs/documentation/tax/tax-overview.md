---
description: Learn how Merchello calculates product tax using Tax Groups, geographic overrides, tax-inclusive vs tax-exclusive display, the tax orchestration pipeline, and the 4 built-in tax providers.
---

# Tax System Overview

Merchello models product tax using **Tax Groups**, geographic **Tax Group Rates**, and a deterministic rate lookup chain, shipping **four built-in tax providers**: **Manual Tax Rates** (`manual`), **Avalara AvaTax** (`avalara`), **Stripe Tax** (`stripe-tax`), and **TaxJar** (`taxjar`).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-provider-tax/edit/tax</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Tax Providers Workspace](../assets/screenshots/backoffice-providers-tax.png){ loading=lazy }

<figcaption><strong>4 Built-In Tax Providers:</strong> Switch cleanly between Manual Tax Rates, Avalara AvaTax, Stripe Tax, and TaxJar with built-in connection testing.</figcaption>
</figure>

## Quick Setup by Region

| Store Scenario | Recommended Provider | How to Configure |
| --- | --- | --- |
| **Single-rate domestic store** | **Manual Tax Rates** (default) | **Merchello → Configuration → Providers → Tax → Manual Tax Rates → Configure**: create one Tax Group (e.g., `"Standard"`) and assign it to every product. |
| **UK / EU VAT store** | **Manual Tax Rates** (or **Stripe Tax** / **Avalara** for multi-country OSS VAT) | Create **Standard**, **Reduced**, and **Zero-Rated** groups; add country rate overrides (`GB` 20%, `DE` 19%, `FR` 20%); enable **Display Prices Including Tax** (or **Prices Include Tax**) in **Merchello → Configuration → Store Settings → General & Policies → Store & Currency**; set shipping tax to **Proportional** ([Shipping Tax](shipping-tax.md)). |
| **US sales tax (multi-state / local)** | **Avalara AvaTax**, **Stripe Tax**, or **TaxJar** | Keep **Display Prices Including Tax** off, enter fallback Manual rates, and map every Tax Group to provider tax codes in [Tax Providers](tax-providers.md). |

## Tax Groups and Geographic Rates

A **Tax Group** defines a product tax category (`Id`, `Name`, fallback `TaxPercentage` `0`–`100`, with up to four decimals such as New York City's `8.875`) managed under **Merchello → Configuration → Providers → Tax → Manual Tax Rates → Configure** (Product tab) and assigned on `ProductRoot.TaxGroupId`.

!!! warning "Preserve `TaxGroupId` end-to-end"
    `TaxGroupId` must flow unchanged from `ProductRoot` → basket `LineItem` → order `LineItem` → `TaxableLineItem` sent to tax providers. Avalara, Stripe Tax, and TaxJar rely on it to resolve mapped product tax codes.

**Tax Group Rates** override the fallback by country or state/province (`TaxGroupId`, ISO `CountryCode`, optional ISO `RegionCode`, `TaxPercentage` `0`–`100`):

```mermaid
flowchart LR
    TG["Tax Group: Standard Rate<br/>Fallback: 20%"]
    TG --> GB["GB (Country): 20%"]
    TG --> DE["DE (Country): 19%"]
    TG --> US["US (Country): 6%"]
    US --> CA["US-CA (State): 7.25%"]
    US --> NY["US-NY (State): 8.0%"]
    US --> TX["US-TX (State): 6.25%"]
```

### Rate Lookup Chain & Caching

[`ITaxService.GetApplicableRateAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Interfaces/ITaxService.cs) resolves rates in strict priority (returning `0m` if `countryCode` is empty): **1. State/province** (`US-CA` → `7.25%`) → **2. Country** (`US`, `RegionCode = null` → `6%`) → **3. `TaxGroup.TaxPercentage` fallback** (`FR` → `20%`, or `0%` if missing).

Resolved rates cache for 5 minutes via `ICacheService` (`merchello:tax-rate:` / `Constants.CacheKeys.TaxRatePrefix`, tag `merchello:tax` / `Constants.CacheTags.Tax`). Creating, updating, or deleting tax groups, rates, or shipping tax overrides invalidates `merchello:tax`.

## Tax-Inclusive (Gross) vs. Tax-Exclusive (Net) Pricing

Configure under **Merchello → Configuration → Store Settings → General & Policies → Store & Currency** (with live Gross/Net calculator preview) or per `Market`:

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-settings-general/edit/general/view/store</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Live Gross Pricing and B2B Tax-Exempt Preview](../assets/screenshots/backoffice-gross-pricing.png){ loading=lazy }

<figcaption><strong>Live Gross / Tax-Inclusive VAT Preview:</strong> Verify exact net back-out (<code>£16.66</code> + 20% VAT <code>£3.33</code> = <code>£19.99</code>), cross-border dynamic VAT, and B2B tax-exempt pricing live in Store Settings.</figcaption>
</figure>

- **Net Base Pricing (`PricesIncludeTax = false`, default):** Prices store net of tax; enable `DisplayPricesIncTax = true` to multiply net prices by the visitor's rate for display.
- **Gross Base Pricing (`PricesIncludeTax = true`):** Enter retail VAT-inclusive prices directly (e.g., `£19.99` @ 20% VAT). `ITaxCalculationService` backs out tax penny-accurately (`net = Round(gross / (1 + rate))`, `tax = gross - net` → Net `£16.66` + VAT `£3.33` = `£19.99`), applies discounts to gross before VAT back-out, and backs out proportional shipping VAT when `ShippingPricesIncludeTax = true`.
- **Both Kinds in One Basket:** A price list can have its own **Tax inclusion override**. Each line keeps the setting of the place its price came from, so trade prices without VAT and retail prices with VAT are both taxed correctly in one basket, invoice, refund and report. Such a basket or invoice counts as tax-inclusive: its subtotal and order discounts include tax. A fixed discount of `£10` then takes `£10` off the price with VAT.
- **B2B Tax-Exempt VAT Stripping:** For `Customer.TaxExempt = true` on a gross catalog, embedded home VAT is stripped first (`net = Round(gross / (1 + homeRate))`, `tax = 0`) so exempt buyers pay true net (`£16.67` on a `£20.00` 20%-VAT item).
- **Cross-Border Dynamic VAT (`EnableCrossBorderDynamicVat`):** Strips home VAT (`HomeTaxCountryCode`) and re-applies destination VAT (EU OSS/IOSS). Product pages, the catalogue API, the cart, checkout, confirmation pages and invoices all show the price with the destination's VAT: `£120.00` at 20% is `£127.00` for a shopper in Hungary (27%). A home rate of `0%` counts as a price without tax, so the destination's tax is added to it. A shopper in the home country always pays the price that is shown: where the tax differs per state or province, the tax of their region is taken out of that price. The same holds everywhere with `TaxCalculationSource = Origin`: prices are not converted, and the tax of the warehouse's address is taken out of them. Views of your own that call `GetDisplayPriceAdjustment` or `GetCatalogPriceDisplayMultiplier` must pass `homeTaxRate` (from `GetCrossBorderHomeTaxRateAsync`).
- **Origin vs. Destination Tax (`TaxCalculationSource`):** Switch between destination-based (default) and warehouse origin-based tax.

Example for a **£100.00** stored net price at **20% VAT**:

| Stage | Tax-Exclusive (`DisplayPricesIncTax = false`) | Tax-Inclusive (`DisplayPricesIncTax = true`) |
| --- | --- | --- |
| Stored `Product.Price` | £100.00 (net) | £100.00 (net) |
| Product page display | **£100.00** | **£120.00** (`100.00 × 1.20`) |
| Checkout subtotal display | Subtotal: £100.00 + Tax: £20.00 | Subtotal: **£120.00** (`TaxInclusiveDisplaySubTotal`, *"Includes £20.00 tax"*) |
| Final invoice total charged | **£120.00** | **£120.00** |

`CheckoutBasketDto` exposes `DisplayPricesIncTax`, `TaxInclusiveDisplaySubTotal`, `FormattedTaxInclusiveDisplaySubTotal`, `TaxInclusiveDisplayDiscount`, `FormattedTaxInclusiveDisplayDiscount`, `TaxIncludedMessage`, `IsTaxEstimated`, and `TaxEstimationReason`.

### `IsTaxEstimated` & `TaxEstimationReason`

When an external provider is active, `IsTaxEstimated = true` signals a temporary Manual-rate estimate:

| `TaxEstimationReason` | Cause | Invoice Creation Behavior |
| --- | --- | --- |
| `"ShippingAddressMissing"` | Shopper has not entered a shipping/billing country yet. | Live provider rate fetched once address is provided. |
| `"ProviderUnavailable"` | External API timed out/errored, or the active provider failed DataProtection decryption/load (`HasFailedActiveProviderAsync() == true`) during checkout browsing (`AllowEstimate = true`); fell back to Manual rates. | Invoice creation/editing runs with `AllowEstimate = false` and **fails closed** so orders never lock unverified tax. |

## Tax Pipeline Flow

1. `ProductRoot.TaxGroupId` is captured by `LineItemFactory` (with default `TaxRate`) on basket line items.
2. [`CheckoutService.CalculateBasketAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/CheckoutService.cs) (or `InvoiceService` / `InvoiceEditService`) builds `TaxableLineItem` inputs (plus optional warehouse `OriginAddress`) and invokes [`ITaxOrchestrationService.CalculateAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Services/Interfaces/ITaxOrchestrationService.cs) ([`TaxOrchestrationService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Services/TaxOrchestrationService.cs)).
3. `TaxProviderManager.GetActiveProviderAsync()` loads the effective active provider for the active store. If a persisted active provider fails DataProtection decryption or `ConfigureAsync()`, `TaxProviderManager` refuses to overwrite it with `manual` and `TaxOrchestrationService` checks `HasFailedActiveProviderAsync()`—falling back to Manual estimates (`"ProviderUnavailable"`) when `AllowEstimate = true`, or **failing closed** (`TaxOrchestrationResult.Failure`) when `AllowEstimate = false`.
4. For `manual`, orchestration delegates to centralized `ITaxCalculationService`; for external providers (`avalara`, `stripe-tax`, `taxjar`), it forwards `OriginAddress` and invokes `provider.CalculateOrderTaxAsync()`.
5. On success, authoritative line and shipping tax amounts apply (`IsTaxEstimated = false`); on external API failure, orchestration falls back to Manual estimates (`AllowEstimate = true`, `IsTaxEstimated = true`) or fails closed (`AllowEstimate = false`).
6. Invoice creation locks tax amounts and provider transaction metadata onto the invoice and order line items. When opt-in transaction lifecycle sync is enabled (`commitTransactions` in Avalara, `recordTransactions` in Stripe Tax / TaxJar), `TaxTransactionLifecycleHandler` commits/records paid invoices, voids cancellations, and records refunds automatically.

!!! warning "Orchestration boundary"
    Controllers must never call `ITaxProvider` directly — always go through `ITaxOrchestrationService` or checkout services. Only `Product`, `Custom`, and `Addon` line types are sent to external tax providers (`Discount` lines are excluded).

## Customer Tax Exemptions

Set `Customer.TaxExempt = true` and optional certificate/VAT ID in `Customer.TaxExemptionNumber` under **Merchello → Sales → Customers** or `POST/PUT /umbraco/api/v1/customers`:

- `BasketCalculationService`, `InvoiceService`, and `InvoiceEditService` set `TaxOrchestrationRequest.IsTaxExempt = true` and forward `TaxExemptionNumber` (e.g., Avalara `exemptionNo`).
- Product and shipping tax resolve to `0` (`TaxableShipping = 0`, `Tax = 0`), and under Gross Pricing embedded home VAT is stripped cleanly (`gross / (1 + homeRate)`).
- **Storefront Authentication Security Invariant:** On storefront checkout, Merchello grants `Customer.TaxExempt` **only** to authenticated Umbraco Member-linked customers (`MemberKey != null && basket.CustomerId == customer.Id`) so anonymous guests cannot claim tax-exempt status merely by typing a B2B email address. Backoffice manual orders and Draft Orders are unaffected and honor the assigned customer's exemption directly.
- GDPR erasure scrubs `TaxExemptionNumber` as PII while preserving historical invoice totals and tax jurisdiction codes.

## Admin API, Service & Notifications

Admin API (`/umbraco/api/v1`): `GET /tax-groups`, `GET /tax-groups/{id}`, `POST /tax-groups` (`{ name, taxPercentage }`), `PUT /tax-groups/{id}`, `DELETE /tax-groups/{id}` (fails while products, the tax on delivery of any store, or a payment fee use the group; the message says which), `GET/POST /tax-groups/{taxGroupId}/rates` (`{ countryCode, regionCode, taxPercentage }`), `PUT/DELETE /tax-groups/rates/{rateId}`.

`TaxGroup` mutations publish cancelable before / after notifications (`TaxGroupCreating`/`Created`, `TaxGroupSaving`/`Saved`, `TaxGroupDeleting`/`Deleted`); `TaxGroupRate` mutations invalidate cache without separate notifications. Key `ITaxService` methods: `GetApplicableRateAsync()`, `GetTaxGroups()`, `GetTaxGroup()`, `CreateTaxGroup()`, `UpdateTaxGroup()`, `DeleteTaxGroup()`, `GetRatesForTaxGroup()`, `CreateTaxGroupRate()`, `UpdateTaxGroupRate()`, `DeleteTaxGroupRate()`.

## Next Steps

- [Shipping Tax](shipping-tax.md): shipping tax modes, regional overrides, and proportional VAT math
- [Tax Providers](tax-providers.md): comparing and configuring Manual, Avalara AvaTax, Stripe Tax, and TaxJar
- [Price Display](../storefront/price-display.md): rendering tax-inclusive prices in Razor views
