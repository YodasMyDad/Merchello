# Tax System Overview

Merchello models tax using **Tax Groups**, geographic **Tax Group Rates**, and a deterministic rate lookup chain, supporting both built-in manual rates and external real-time providers (Avalara AvaTax, Stripe Tax, and TaxJar).

## Tax Groups and Geographic Rates

A **Tax Group** defines a tax category (e.g., Standard Rate, Reduced Rate, Zero Rate, Exempt) with a fallback rate:

| Property | Description |
| --- | --- |
| `Id` | Unique identifier |
| `Name` | Display name (e.g., `"Standard Rate"`) |
| `TaxPercentage` | Fallback rate (`0`–`100`) used when no geographic rate matches |

Products reference a tax group via `ProductRoot.TaxGroupId`.

!!! warning "Invariant"
    `TaxGroupId` must flow unchanged from `ProductRoot` → basket `LineItem` → order `LineItem` → `TaxableLineItem` sent to tax providers. External providers rely on this ID to map provider tax codes.

**Tax Group Rates** override the default percentage by country or state/province (`TaxGroupId`, ISO `CountryCode`, optional ISO `RegionCode`, `TaxPercentage` `0`–`100`):

```text
Tax Group: "Standard Rate" (default: 20%)
├── GB (country): 20%
├── DE (country): 19%
└── US (country: 6%)
    ├── US-CA (state): 7.25%
    ├── US-NY (state): 8.0%
    └── US-TX (state): 6.25%
```

## Rate Lookup Chain

[`ITaxService.GetApplicableRateAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Interfaces/ITaxService.cs) resolves product tax rates in strict priority order (returning `0m` if `countryCode` is empty):

1. **State/province rate** (`CountryCode` + `RegionCode`) — e.g., `US-CA` → `7.25%`
2. **Country rate** (`CountryCode`, `RegionCode = null`) — e.g., `US-FL` (no state override) → `6%`
3. **`TaxGroup.TaxPercentage` fallback** — e.g., `FR` (no overrides) → `20%` (`0%` if the group does not exist)

!!! tip "Caching"
    Resolved rates are cached for 5 minutes via `ICacheService` under prefix `merchello:tax-rate:` (`Constants.CacheKeys.TaxRatePrefix`) and tag `merchello:tax` (`Constants.CacheTags.Tax`). Mutations to tax groups, rates, or shipping tax overrides automatically invalidate the `merchello:tax` tag.

## Tax-Inclusive vs Tax-Exclusive Pricing

Controlled by store settings:

- **Tax-exclusive (default):** Prices display net; tax is added at checkout.
- **Tax-inclusive:** Displayed prices include tax; tax is backed out from the displayed amount.

`CheckoutBasketDto` exposes tax-inclusive and estimate display fields: `DisplayPricesIncTax`, `TaxInclusiveDisplaySubTotal`, `FormattedTaxInclusiveDisplaySubTotal`, `TaxInclusiveDisplayDiscount`, `FormattedTaxInclusiveDisplayDiscount`, `TaxIncludedMessage`, `IsTaxEstimated`, and `TaxEstimationReason`.

## Tax Pipeline Flow

1. `ProductRoot.TaxGroupId` is assigned on the product root.
2. `LineItemFactory` captures `TaxGroupId` and default `TaxRate` when creating basket line items.
3. [`CheckoutService.CalculateBasketAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/CheckoutService.cs) resolves rates and invokes [`ITaxOrchestrationService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Services/Interfaces/ITaxOrchestrationService.cs) ([`TaxOrchestrationService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Tax/Services/TaxOrchestrationService.cs)).
4. The active provider (centralized manual math or external API) returns line and shipping tax amounts.
5. Invoice creation locks tax amounts on the invoice and order line items.

!!! warning "Orchestration boundary"
    Controllers must never call `ITaxProvider` directly—always go through `ITaxOrchestrationService` or checkout services. Only `Product`, `Custom`, and `Addon` line item types are sent to external tax providers; `Discount` lines are excluded.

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

- [Shipping Tax](shipping-tax.md) — shipping tax modes, regional overrides, and proportional VAT math
- [Tax Providers](tax-providers.md) — built-in Manual, Avalara AvaTax, Stripe Tax, and TaxJar providers, plus custom provider authoring
