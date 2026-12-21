---
description: Configure shipping tax for UK/EU VAT, US states, or external tax engines using Merchello's centralized shipping tax modes and regional overrides.
---

# Shipping Tax

Tax rules for shipping vary widely by jurisdiction: exempt in some states, taxed at a fixed VAT rate in others, proportionally blended across mixed-rate baskets in the UK/EU, or evaluated dynamically by an external tax engine. Merchello centralizes shipping tax configuration through `ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)`.

## Which Shipping Tax Setup Fits Your Region?

| Region / Scenario | Recommended Mode | How to Configure |
|-------------------|------------------|------------------|
| **UK / EU mixed-rate VAT** (e.g., selling 20% standard items alongside 0% books or 5% reduced-rate goods) | `Proportional` | Open **Merchello → Configuration & Developer → Providers → Tax → Manual Tax Rates → Configure → Shipping**, check **Shipping is taxable** (`isShippingTaxable`), and leave **Shipping Tax Group** blank. |
| **UK / EU single flat VAT rate** (all shipping taxed at Standard VAT regardless of items) | `FixedRate` | In **Manual Tax Rates → Configure → Shipping**, check **Shipping is taxable** and choose your Standard Rate tax group (or add a country override for `GB`, `DE`, etc.). |
| **US exempt or mixed states** (shipping exempt in certain states like Montana/California standalone delivery, taxable in others) | External engine (`ProviderCalculated`) or Manual + state overrides | For multi-state US nexus, activate **Avalara**, **Stripe Tax**, or **TaxJar**. If using Manual rates, add state-level **Shipping Tax Overrides** with **No Tax (`null`)** for exempt states. |
| **Avalara, Stripe Tax, or TaxJar active** | `ProviderCalculated` | Handled automatically; ensure your provider's `shippingTaxCode` is set (Avalara `FR020100`, Stripe Tax `txcd_92010001`; TaxJar uses `freight_taxable` automatically). |

## Configuring Shipping Tax in the Backoffice

When **Manual Tax Rates** is active:

1. Navigate to **Merchello → Configuration & Developer → Providers → Tax**.
2. Click **Configure** on **Manual Tax Rates** and switch to the **Shipping** tab.
3. Set the global defaults:
   - **Shipping is taxable (`isShippingTaxable`):** unchecked (`NotTaxed`) by default.
   - **Shipping Tax Group (`shippingTaxGroupId`):** leave empty for **Proportional** VAT weighting, or pick a Tax Group for a **Fixed Rate**.
4. Under **Regional Shipping Tax Overrides**, add country or state/province exceptions (regional rules always override the global defaults).

## Shipping Tax Modes

`GetShippingTaxConfigurationAsync` returns a `ShippingTaxConfigurationResult` containing a `ShippingTaxMode` and optional `Rate`:

| `ShippingTaxMode` | `Rate` | Behavior |
| --- | --- | --- |
| `NotTaxed` | `0m` | Shipping is explicitly non-taxable. |
| `FixedRate` | `0`–`100` | Applies the returned fixed percentage (resolved from the configured tax group for that destination). |
| `Proportional` | `null` | Computes a weighted average from taxable line items via `ITaxCalculationService.CalculateProportionalShippingTax()`. Required for mixed-rate EU/UK VAT baskets. |
| `ProviderCalculated` | `null` | Active external provider (Avalara AvaTax, Stripe Tax, or TaxJar) determines shipping tax from full order context; centralized fallback uses proportional calculation. |

## Manual Provider Priority (5 Tiers)

`ManualTaxProvider.GetShippingTaxConfigurationAsync()` evaluates rules in strict order:

1. **State-specific `ShippingTaxOverride`** (`CountryCode` + `RegionCode`): `ShippingTaxGroupId == null` → `NotTaxed`; otherwise `FixedRate` using `ITaxService.GetApplicableRateAsync(groupId, countryCode, stateCode)`.
2. **Country-level `ShippingTaxOverride`** (`CountryCode`, `RegionCode == null`): same `NotTaxed` or `FixedRate` resolution.
3. **Global `isShippingTaxable == false`** (default) → `NotTaxed`.
4. **Global `isShippingTaxable == true` + `shippingTaxGroupId` set** → `FixedRate` using `ITaxService.GetApplicableRateAsync(groupId, countryCode, stateCode)`.
5. **Global `isShippingTaxable == true` + no `shippingTaxGroupId`** → `Proportional`.

Regional overrides always beat global settings, allowing global taxable shipping with state/country exemptions (or vice versa).

## Shipping Tax Overrides

Each `ShippingTaxOverride` defines a location rule:

| Property | Description |
| --- | --- |
| `CountryCode` | Required ISO 3166-1 alpha-2 code (normalized uppercase) |
| `RegionCode` | Optional ISO 3166-2 state/province code (`null` = country-wide) |
| `ShippingTaxGroupId` | Tax group whose geographic rate applies to shipping (`null` = shipping not taxed) |

### Admin API (`/umbraco/api/v1/shipping-tax-overrides`)

Supports `GET`, `GET /{id}`, `POST`, `PUT /{id}`, and `DELETE /{id}`:

```http
POST /umbraco/api/v1/shipping-tax-overrides
Content-Type: application/json

{ "countryCode": "GB", "shippingTaxGroupId": "guid-of-standard-rate-group" }
```

Exempt a specific state by setting `shippingTaxGroupId` to `null`:

```http
POST /umbraco/api/v1/shipping-tax-overrides
Content-Type: application/json

{ "countryCode": "US", "regionCode": "MT", "shippingTaxGroupId": null }
```

## Proportional Shipping Tax

`ITaxCalculationService.CalculateProportionalShippingTax` provides two overloads supporting both net (tax-exclusive) and gross (tax-inclusive) shipping prices:

- **Net shipping:** `CalculateProportionalShippingTax(shippingAmount, lineItemTax, taxableSubtotal, currencyCode)`
  ```text
  effectiveRate = lineItemTax / taxableSubtotal
  shippingTax   = Round(shippingAmount * effectiveRate, currencyCode)
  ```
- **Gross (tax-inclusive) shipping:** `CalculateProportionalShippingTax(shippingAmount, lineItemTax, taxableSubtotal, currencyCode, bool shippingPricesIncludeTax)` — when `shippingPricesIncludeTax` is `true`, backs out embedded VAT from the gross shipping charge instead of adding tax on top:
  ```text
  effectiveRate = lineItemTax / taxableSubtotal
  shippingTax   = Round(shippingAmount * (effectiveRate / (1 + effectiveRate)), currencyCode)
  ```

Both overloads return `0m` if `shippingAmount`, `lineItemTax`, or `taxableSubtotal` is `<= 0`.

**Example (Net shipping)** (Product A: `50.00` @ 20% = `10.00` tax; Product B: `30.00` @ 5% = `1.50` tax; Shipping: `8.00`):

```text
effectiveRate = (10.00 + 1.50) / (50.00 + 30.00) = 0.14375 (14.375%)
shippingTax   = Round(8.00 * 0.14375)            = 1.15
```

**Example (Gross shipping, `shippingPricesIncludeTax = true`)** (same `14.375%` weighted rate on `8.00` gross shipping):

```text
shippingTax   = Round(8.00 * (0.14375 / 1.14375)) = 1.01   (Net shipping: 6.99 + Tax: 1.01 = 8.00)
```

!!! warning "Single source of truth"
    Never duplicate proportional shipping tax math or hardcode shipping tax rates outside `ITaxCalculationService` and `ITaxProviderManager.GetShippingTaxConfigurationAsync()`.

## Required Entry Points

Shipping tax configuration is queried at three entry points:

1. **Checkout totals:** `CheckoutService.CalculateBasketAsync()`
2. **Storefront display:** `StorefrontContextService.GetDisplayContextAsync()` (populates `StorefrontDisplayContext.IsShippingTaxable`, `ShippingTaxRate`, and `ShippingTaxMode`)
3. **Invoice recalculation:** `InvoiceService` and `InvoiceEditService` when creating or editing invoices

## Notifications

| Operation | Before (Cancelable) | After |
| --- | --- | --- |
| Create | `ShippingTaxOverrideCreatingNotification` | `ShippingTaxOverrideCreatedNotification` |
| Update | `ShippingTaxOverrideSavingNotification` | `ShippingTaxOverrideSavedNotification` |
| Delete | `ShippingTaxOverrideDeletingNotification` | `ShippingTaxOverrideDeletedNotification` |

## Best Practices

- Configure country/state overrides for primary markets rather than relying solely on global flags.
- Leave `shippingTaxGroupId` empty for EU/UK VAT stores so mixed-rate baskets use `Proportional` shipping tax.
- Test checkout and invoice edits with mixed-rate baskets (e.g., standard + reduced + zero-rated items).

## Next Steps

- [Tax System Overview](tax-overview.md): Tax Groups, geographic lookup priority, and inclusive vs exclusive display
- [Tax Providers](tax-providers.md): configuring Manual, Avalara AvaTax, Stripe Tax, and TaxJar
- [Shipping Overview](../shipping/shipping-overview.md): how shipping costs flow into checkout tax
