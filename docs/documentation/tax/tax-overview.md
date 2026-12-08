---
description: Learn how Merchello calculates product tax using Tax Groups, geographic overrides, tax-inclusive vs tax-exclusive display, and the 4 built-in tax providers.
---

# Tax System Overview

Merchello models product tax using **Tax Groups**, geographic **Tax Group Rates**, and a deterministic rate lookup chain. Out of the box it supports **four built-in tax providers** (**Manual Tax Rates** (`manual`), **Avalara AvaTax** (`avalara`), **Stripe Tax** (`stripe-tax`), and **TaxJar** (`taxjar`)), so you can start with simple table rates or delegate rooftop-level compliance to a real-time tax engine.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/providers/tax</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Tax Providers Workspace](../assets/screenshots/backoffice-providers-tax.png){ loading=lazy }

<figcaption><strong>4 Built-In Tax Providers:</strong> Switch cleanly between Manual Tax Rates, Avalara AvaTax, Stripe Tax, and TaxJar with built-in connection testing.</figcaption>
</figure>

## Quick Setup by Region

Choose the starting setup that fits where you collect tax:

| Store Scenario | Recommended Provider | How to Configure |
|----------------|----------------------|------------------|
| **Single-rate domestic store** | **Manual Tax Rates** (default) | Open **Merchello > Providers > Tax > Manual Tax Rates > Configure**, create one Tax Group (e.g., `"Standard"` at your national rate), and assign it to every product. |
| **UK / EU VAT store** | **Manual Tax Rates** (or **Stripe Tax** / **Avalara** for multi-country OSS VAT) | Create Tax Groups for **Standard**, **Reduced**, and **Zero-Rated** goods; add country rate overrides (e.g., `GB` 20%, `DE` 19%, `FR` 20%); enable **Display Prices Including Tax** in **Merchello > Settings**; set shipping tax to **Proportional** (see [Shipping Tax](shipping-tax.md)). |
| **US sales tax (multi-state / county / city)** | **Avalara AvaTax**, **Stripe Tax**, or **TaxJar** | US local county/city/district rates change frequently and cannot be modeled accurately with state-level Manual rates alone. Keep **Display Prices Including Tax** off, enter reasonable fallback Manual rates, and map every Tax Group to provider tax codes in [Tax Providers](tax-providers.md). |

## Tax Groups and Geographic Rates

A **Tax Group** defines a product tax category (e.g., Standard Rate, Reduced Rate, Zero Rate, Exempt) with a fallback rate:

| Property | Description |
| --- | --- |
| `Id` | Unique identifier |
| `Name` | Display name (e.g., `"Standard Rate"`) |
| `TaxPercentage` | Fallback rate (`0`–`100`) used when no geographic rate matches |

Manage Tax Groups and geographic rates in the backoffice under **Merchello > Providers > Tax > Manual Tax Rates > Configure** (Product tab), and assign a group to each product via `ProductRoot.TaxGroupId`.

!!! warning "Preserve `TaxGroupId` end-to-end"
    `TaxGroupId` must flow unchanged from `ProductRoot` → basket `LineItem` → order `LineItem` → `TaxableLineItem` sent to tax providers. Avalara, Stripe Tax, and TaxJar all use this ID to look up your mapped product tax codes.

**Tax Group Rates** override the group's fallback percentage by country or state/province (`TaxGroupId`, ISO `CountryCode`, optional ISO `RegionCode`, `TaxPercentage` `0`–`100`):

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

## Rate Lookup Chain

[`ITaxService.GetApplicableRateAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Interfaces/ITaxService.cs) resolves product tax rates in strict priority order (returning `0m` if `countryCode` is empty):

1. **State/province rate** (`CountryCode` + `RegionCode`): e.g., `US-CA` → `7.25%`
2. **Country rate** (`CountryCode`, `RegionCode = null`): e.g., `US-FL` (no state override) → `6%`
3. **`TaxGroup.TaxPercentage` fallback:** e.g., `FR` (no overrides) → `20%` (`0%` if the group does not exist)

!!! tip "Caching"
    Resolved rates are cached for 5 minutes via `ICacheService` under prefix `merchello:tax-rate:` (`Constants.CacheKeys.TaxRatePrefix`) and tag `merchello:tax` (`Constants.CacheTags.Tax`). Creating, updating, or deleting tax groups, rates, or shipping tax overrides automatically invalidates `merchello:tax`.

## Tax-Inclusive (Gross) vs. Tax-Exclusive (Net) Pricing

Merchello supports **both** Tax-Exclusive (Net) catalog pricing (default, ideal for US/CA stores) **and** native **Tax-Inclusive (Gross) Base Catalog Pricing** (`MerchelloStore.PricesIncludeTax` + optional per-`Market` override, ideal for UK/EU/AU/NZ retail stores):

- **Net Base Pricing (`PricesIncludeTax = false`, default):** Product prices are stored net of tax. Enable **Display Prices Including Tax** (`DisplayPricesIncTax = true`) to multiply net prices by the visitor's rate for storefront display.
- **Gross Base Pricing (`PricesIncludeTax = true`):** Enter retail VAT-inclusive prices directly (e.g., `£19.99` @ 20% VAT). `ITaxCalculationService` backs out tax penny-accurately (`net = Round(gross / (1 + rate))`, `tax = gross - net` → Net `£16.66` + VAT `£3.33` = `£19.99`), applies discounts cleanly to gross amounts, and backs out proportional shipping VAT when `ShippingPricesIncludeTax = true`.
- **B2B Tax-Exempt VAT Stripping:** When a `Customer.TaxExempt = true` buyer checks out against a gross-priced catalog, Merchello strips embedded home VAT first (`net = Round(gross / (1 + homeRate))`, `tax = 0`) so B2B buyers pay the true net price (`£16.67` on a `£20.00` 20%-VAT item).
- **Cross-Border Dynamic VAT (`EnableCrossBorderDynamicVat`):** Optionally strips home VAT (`HomeTaxCountryCode`) and re-applies the buyer's destination VAT rate (ideal for EU OSS/IOSS).
- **Origin vs. Destination Tax (`TaxCalculationSource`):** Choose between destination-based tax (default) or warehouse origin-based tax in **Merchello &gt; Settings &gt; Store**.

Configure all gross/net toggles and preview live VAT calculations directly in **Merchello &gt; Settings &gt; Store** (live Gross/Net calculator preview).

Suppose a jacket has a stored net price of **£100.00** (in Net mode) and belongs to a **20% VAT** Tax Group:

| Stage | Tax-Exclusive (`DisplayPricesIncTax = false`, e.g. US) | Tax-Inclusive (`DisplayPricesIncTax = true`, e.g. UK/EU) |
|-------|--------------------------------------------------------|----------------------------------------------------------|
| Stored DB price (`Product.Price`) | £100.00 (net) | £100.00 (net) |
| Product page display | **£100.00** | **£120.00** (`100.00 × 1.20`) |
| Checkout subtotal display | Subtotal: £100.00 + Tax: £20.00 | Subtotal: **£120.00** (`TaxInclusiveDisplaySubTotal`, *"Includes £20.00 tax"*) |
| Final invoice total charged | **£120.00** | **£120.00** |

`CheckoutBasketDto` exposes these fields directly so your frontend never has to guess: `DisplayPricesIncTax`, `TaxInclusiveDisplaySubTotal`, `FormattedTaxInclusiveDisplaySubTotal`, `TaxInclusiveDisplayDiscount`, `FormattedTaxInclusiveDisplayDiscount`, `TaxIncludedMessage`, `IsTaxEstimated`, and `TaxEstimationReason`.

### Understanding `IsTaxEstimated` and `TaxEstimationReason`

When an external tax provider (Avalara, Stripe Tax, or TaxJar) is active, Merchello sets `IsTaxEstimated = true` whenever checkout is displaying a temporary Manual-rate estimate instead of a live provider response. Use this flag to show an *"Estimated tax"* label until the final rate is confirmed:

| `TaxEstimationReason` | What Happened | What Happens at Invoice Creation |
|-----------------------|---------------|----------------------------------|
| `"ShippingAddressMissing"` | The shopper hasn't entered a shipping (or billing) country yet, so Merchello cannot call the external provider. | Once the shopper enters an address, Merchello fetches authoritative live rates. |
| `"ProviderUnavailable"` | The external tax API timed out or returned an error during checkout browsing (`AllowEstimate = true`), so Merchello fell back to Manual rates so checkout stays responsive. | Invoice creation and editing run with `AllowEstimate = false` and **fail closed** (return an error) so an order never locks unverified tax. |

## Tax Pipeline Flow

1. `ProductRoot.TaxGroupId` is assigned on the product root.
2. `LineItemFactory` captures `TaxGroupId` and default `TaxRate` when creating basket line items.
3. [`CheckoutService.CalculateBasketAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/CheckoutService.cs) resolves rates and invokes [`ITaxOrchestrationService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Services/Interfaces/ITaxOrchestrationService.cs) ([`TaxOrchestrationService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Services/TaxOrchestrationService.cs)).
4. The active provider (Manual centralized math, Avalara, Stripe Tax, or TaxJar) returns line and shipping tax amounts.
5. Invoice creation locks tax amounts on the invoice and order line items.

!!! warning "Orchestration boundary"
    Controllers must never call `ITaxProvider` directly. Always go through `ITaxOrchestrationService` or checkout services. Only `Product`, `Custom`, and `Addon` line item types are sent to external tax providers; `Discount` lines are excluded.

## Customer Tax Exemptions

For B2B or tax-exempt buyers, configure `Customer.TaxExempt = true` and an optional certificate or VAT registration ID in `Customer.TaxExemptionNumber` (editable under **Merchello > Customers** or via `POST/PUT /umbraco/api/v1/customers`):

- **Authenticated checkout & invoicing:** When a basket or invoice is linked to a tax-exempt `Customer`, `BasketCalculationService`, `InvoiceService`, and `InvoiceEditService` set `TaxOrchestrationRequest.IsTaxExempt = true` and forward `TaxExemptionNumber` to the active tax provider (for example, Avalara AvaTax `exemptionNo`).
- **Zero-tax calculation:** Both product tax and shipping tax resolve to `0` (`TaxableShipping = 0`, `Tax = 0`) for verified tax-exempt customers so net line prices and net shipping remain authoritative.
- **Audit preservation:** When GDPR erasure anonymizes a customer, `TaxExemptionNumber` is scrubbed as PII while historical invoice totals and tax jurisdiction codes remain preserved.

## Admin API (`/umbraco/api/v1`)

| Method & Route | Purpose |
| --- | --- |
| `GET /umbraco/api/v1/tax-groups` / `/{id}` | List or get tax groups |
| `POST /umbraco/api/v1/tax-groups` | Create tax group (`name`, `taxPercentage`) |
| `PUT /umbraco/api/v1/tax-groups/{id}` | Update tax group (`name`, `taxPercentage`) |
| `DELETE /umbraco/api/v1/tax-groups/{id}` | Delete tax group (fails if referenced by any `ProductRoot`) |
| `GET / POST /umbraco/api/v1/tax-groups/{taxGroupId}/rates` | List or add geographic rate (`countryCode`, `regionCode`, `taxPercentage`) |
| `PUT / DELETE /umbraco/api/v1/tax-groups/rates/{rateId}` | Update (`taxPercentage`) or delete geographic rate |

```http
POST /umbraco/api/v1/tax-groups
Content-Type: application/json

{ "name": "Standard Rate", "taxPercentage": 20 }
```

```http
POST /umbraco/api/v1/tax-groups/{taxGroupId}/rates
Content-Type: application/json

{ "countryCode": "US", "regionCode": "CA", "taxPercentage": 7.25 }
```

## Notifications and Key Service Methods

`TaxGroup` mutations publish CRUD notifications (`TaxGroupRate` mutations invalidate cache without separate notifications):

| Operation | Before (Cancelable) | After |
| --- | --- | --- |
| Create | `TaxGroupCreatingNotification` | `TaxGroupCreatedNotification` |
| Update | `TaxGroupSavingNotification` | `TaxGroupSavedNotification` |
| Delete | `TaxGroupDeletingNotification` | `TaxGroupDeletedNotification` |

Key `ITaxService` methods: `GetApplicableRateAsync()`, `GetTaxGroups()`, `GetTaxGroup()`, `CreateTaxGroup()`, `UpdateTaxGroup()`, `DeleteTaxGroup()`, `GetRatesForTaxGroup()`, `CreateTaxGroupRate()`, `UpdateTaxGroupRate()`, `DeleteTaxGroupRate()`.

## Next Steps

- [Shipping Tax](shipping-tax.md): shipping tax modes, regional overrides, and proportional VAT math
- [Tax Providers](tax-providers.md): comparing and configuring Manual, Avalara AvaTax, Stripe Tax, and TaxJar
- [Price Display](../storefront/price-display.md): rendering tax-inclusive prices cleanly in Razor views
