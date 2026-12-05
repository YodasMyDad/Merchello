# Shipping Tax

Jurisdictions tax shipping differently: exempt, fixed rate, EU/UK proportional VAT, or determined dynamically by an external tax engine. Merchello centralizes shipping tax configuration through `ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)`.

## Shipping Tax Modes

`GetShippingTaxConfigurationAsync` returns a `ShippingTaxConfigurationResult` containing a `ShippingTaxMode` and optional `Rate`:

| `ShippingTaxMode` | `Rate` | Behavior |
| --- | --- | --- |
| `NotTaxed` | `0m` | Shipping is explicitly non-taxable. |
| `FixedRate` | `0`–`100` | Applies the returned fixed percentage (resolved from the configured tax group for that destination). |
| `Proportional` | `null` | Computes a weighted average from taxable line items via `ITaxCalculationService.CalculateProportionalShippingTax()`. Required for mixed-rate EU/UK VAT baskets. |
| `ProviderCalculated` | `null` | External provider (e.g., Avalara) determines shipping tax from full order context; centralized fallback uses proportional calculation. |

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

`ITaxCalculationService.CalculateProportionalShippingTax(shippingAmount, lineItemTax, taxableSubtotal, currencyCode)` computes:

```text
effectiveRate = lineItemTax / taxableSubtotal
shippingTax   = Round(shippingAmount * effectiveRate, currencyCode)
```

Returns `0m` if `shippingAmount`, `lineItemTax`, or `taxableSubtotal` is `<= 0`.

**Example** (Product A: `50.00` @ 20% = `10.00` tax; Product B: `30.00` @ 5% = `1.50` tax; Shipping: `8.00`):

```text
effectiveRate = (10.00 + 1.50) / (50.00 + 30.00) = 0.14375 (14.375%)
shippingTax   = Round(8.00 * 0.14375)            = 1.15
```

!!! warning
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
