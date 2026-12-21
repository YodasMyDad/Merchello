---
description: Configure flat-rate shipping options with destination rates, weight-tier surcharges, postcode rules, common recipes, and troubleshooting steps.
---

# Flat Rate Shipping

Flat-rate shipping calculates checkout costs from database-configured destination rates, **weight tiers**, **order-total price tiers**, **item-quantity tiers**, and **postcode rules** with zero external API calls.

[`FlatRateShippingProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/BuiltIn/FlatRateShippingProvider.cs) (`providerKey: "flat-rate"`) evaluates warehouse `ShippingOption` records via [`ShippingCostResolver`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/ShippingCostResolver.cs) and [`PostcodeMatcher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/PostcodeMatcher.cs):

`Total cost = base cost (price tier / quantity tier / destination rate) + weight-tier surcharge + postcode surcharge` (unless blocked by `excludedRegions` or a `Block` postcode rule). Only `flat-rate` options carry fixed DB costs (for a fixed-price carrier option like `"FedEx Ground $8.99"`, use `providerKey: "flat-rate"`).

## Creating a Shipping Option

Manage options under **Merchello → Logistics → Shipping** (Simple Mode) or **Merchello → Logistics → Warehouses → [Warehouse]** (Advanced Mode; see [Store Settings & Modes](../store-configuration/store-settings.md)), or via `POST /umbraco/api/v1/shipping-options` (`CreateShippingOptionDto`):

| Field | Default | Description |
| --- | --- | --- |
| `name` / `warehouseId` | *(required)* | Customer-facing method name and owning warehouse |
| `providerKey` | `"flat-rate"` | Provider key |
| `fixedCost` | `null` | Fallback cost when no destination rate matches (`0` = free shipping). Only defaults to `0` when the option has zero `ShippingCosts`, zero `PriceTiers`, and zero `QuantityTiers`; otherwise unlisted destinations return `null` (ineligible), not free shipping |
| `daysFrom` / `daysTo` | `3` / `5` | Estimated delivery window shown at checkout |
| `isNextDay` / `nextDayCutOffTime` | `false` / `null` | Next-day delivery flag and optional UTC cutoff `TimeSpan` |
| `allowsDeliveryDateSelection` | `false` | Enables delivery-date picker (`minDeliveryDays`, `maxDeliveryDays`, `allowedDaysOfWeek`, `isDeliveryDateGuaranteed`) |
| `excludedRegions` | `null` | Countries/regions where option is unavailable (`GetTotalShippingCost()` returns `null`) |

### Common Setup Recipes

| Goal | Configuration |
| --- | --- |
| **Free Standard Shipping** | `flat-rate` option with `fixedCost: 0` (optionally add `excludedRegions`). |
| **Free Shipping Over $X** | Add a **Price Tier** (`minOrderTotal: 75`, `rateMode: "FixedPerOrder"`, `rate: 0`) directly on the shipping option—or pair a normal option with an automatic **Free Shipping** discount ([Discounts Overview](../discounts/discounts-overview.md)). |
| **Per-Item / Bulk Freight** | Add **Quantity Tiers** (`minQuantity: 1, maxQuantity: 5, rateMode: "FixedPerItem", rate: 3.50`; `minQuantity: 6, rateMode: "FixedPerOrder", rate: 15.00`). |
| **Click & Collect / Local Pickup** | Use native **Click & Collect** (`pickup:{warehouseId}`), configured under **Merchello → Logistics → Shipping** (Simple Mode) or per warehouse under **Merchello → Logistics → Warehouses → [Warehouse]** (Advanced Mode). **Do not** use a `$0` flat-rate option—it sets `FulfillmentType = Parcel`, bypasses pickup statuses (`ReadyForPickup` / `PickedUp`) and pickup emails, and bypasses the 3PL exclusion guard. |
| **Block Remote Postcodes / PO Boxes** | Postcode rule with `action: "Block"` (`OutcodeRange`, `NumericRange`, or `Prefix`), or `action: "Surcharge"` for remote fees. |

## Destination Costs, Weight, Price & Quantity Tiers, and Postcode Rules

### Destination Costs (`POST /shipping-options/{optionId}/costs`)

`ShippingCostResolver.ResolveBaseCost()` resolves in strict priority: **State/Region** (`US` + `CA` → `$3.99`) → **Country** (`US` → `$5.99`, `GB` → `$12.99`) → **Universal** (`*` → `$19.99`) → **`FixedCost` fallback** (only defaults to `0` when the option has zero `ShippingCosts`, zero `PriceTiers`, and zero `QuantityTiers`; when any costs or tiers are configured and `FixedCost` is `null`, unlisted destinations return `null` and are ineligible rather than free). Payload: `{ "countryCode": "US", "regionCode": "CA", "cost": 3.99 }`.

### Weight Tiers (`POST /shipping-options/{optionId}/weight-tiers`)

Adds a surcharge based on the shipping group's combined package weight (`kg`): `minWeightKg` is **inclusive** (`weight >= minWeightKg`) and `maxWeightKg` is **exclusive** (`weight < maxWeightKg`, unbounded when `null`). Location priority matches destination costs (**State > Country > `*`**). Define non-overlapping ranges per location (e.g., `US` `5–10 kg` `+$2`, `10–20 kg` `+$5`, `20+ kg` `+$10` → a 12 kg US group pays `$5.99 + $5.00 = $10.99`). Payload: `{ "countryCode": "US", "regionCode": null, "minWeightKg": 5.0, "maxWeightKg": 10.0, "surcharge": 2.00 }`.

### Price Tiers (`POST /shipping-options/{optionId}/price-tiers`)

Sets shipping cost based on order subtotal brackets (`ShippingPriceTier`, persisted in `ShippingPriceTiersJson`). Supports **State > Country > `*`** location matching and two `ShippingPriceTierRateMode` modes:

- `FixedPerOrder` (`0`): flat charge for orders within `[minOrderTotal, maxOrderTotal)` (set `rate: 0` for free shipping over a threshold).
- `PercentageOfSubtotal` (`10`): charges a percentage of the group subtotal (e.g., `rate: 8` = 8% freight fee).
- `includeTaxInThreshold` (`bool`): controls whether tax is included when evaluating the bracket threshold.

```json
{
  "countryCode": "GB",
  "regionCode": null,
  "minOrderTotal": 75.00,
  "maxOrderTotal": null,
  "rateMode": "FixedPerOrder",
  "rate": 0.00,
  "includeTaxInThreshold": true
}
```

### Quantity Tiers (`POST /shipping-options/{optionId}/quantity-tiers`)

Sets shipping cost based on total shippable item count (`ShippingQuantityTier`, persisted in `ShippingQuantityTiersJson`). Supports **State > Country > `*`** location matching and two `ShippingQuantityTierRateMode` modes:

- `FixedPerOrder` (`0`): single flat cost for the matching item-count bracket.
- `FixedPerItem` (`10`): multiplies `rate * itemCount` (ideal for per-box or per-bottle shipping).

```json
{
  "countryCode": "*",
  "regionCode": null,
  "minQuantity": 1,
  "maxQuantity": 5,
  "rateMode": "FixedPerItem",
  "rate": 3.50
}
```

### Postcode Rules (`POST /shipping-options/{optionId}/postcode-rules`)

[`IPostcodeMatcher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/PostcodeMatcher.cs) evaluates country-scoped rules to **block** (`Action = "Block"`) or add a **surcharge** (`Action = "Surcharge"`). Postcodes normalize uppercase with spaces/hyphens stripped (except numeric ranges):

| `matchType` | Value | Pattern Example | Behavior | Specificity |
| --- | --- | --- | --- | --- |
| `Exact` | `30` | `SW1A 1AA` | Exact normalized postcode match | `100` (highest) |
| `OutcodeRange` | `10` | `IV21-IV28` | UK outcode numeric range (same letter prefix) | `50` |
| `NumericRange` | `20` | `90001-90099` | Numeric ZIP/postal range (handles `ZIP+4`) | `50` |
| `Prefix` | `0` | `SW1` | Starts-with match (no `*` wildcard) | `10 + pattern.Length` |

Most specific rule wins; ties break with `Block` before `Surcharge`. Payload: `{ "countryCode": "GB", "pattern": "IV21-IV28", "matchType": "OutcodeRange", "action": "Surcharge", "surcharge": 15.00, "description": "Scottish Highlands surcharge" }`.

### Currency Conversion & Troubleshooting

All flat-rate base costs, weight surcharges, and postcode surcharges persist in **store currency** and convert on display via `IExchangeRateCache` (multiply) + `ICurrencyService.Round()` (and tax-inclusive adjustment if configured).

If a flat-rate option does not appear at checkout, verify: **warehouse service regions** include the destination; every physical item is assigned to that warehouse with available stock (`Stock - Reserved >= qty` or `TrackStock = false`); no **`excludedRegions`** or **`Block` postcode rule** hides it; no product **`ShippingRestrictionMode`** (`AllowList`/`ExcludeList`) filters it out; and `providerKey` is `"flat-rate"`.

## Backoffice API Reference (`/umbraco/api/v1`)

Source: [`ShippingOptionsApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ShippingOptionsApiController.cs):

| Resource | Endpoints |
| --- | --- |
| **Options** | `GET /shipping-options`, `GET /shipping-options/{id}`, `POST /shipping-options`, `PUT /shipping-options/{id}`, `DELETE /shipping-options/{id}` |
| **Destination costs** | `POST /shipping-options/{optionId}/costs`, `PUT /shipping-costs/{costId}`, `DELETE /shipping-costs/{costId}` |
| **Weight tiers** | `POST /shipping-options/{optionId}/weight-tiers`, `PUT /shipping-weight-tiers/{tierId}`, `DELETE /shipping-weight-tiers/{tierId}` |
| **Price tiers** | `POST /shipping-options/{optionId}/price-tiers`, `PUT /shipping-price-tiers/{tierId}`, `DELETE /shipping-price-tiers/{tierId}` |
| **Quantity tiers** | `POST /shipping-options/{optionId}/quantity-tiers`, `PUT /shipping-quantity-tiers/{tierId}`, `DELETE /shipping-quantity-tiers/{tierId}` |
| **Postcode rules** | `POST /shipping-options/{optionId}/postcode-rules`, `PUT /shipping-postcode-rules/{ruleId}`, `DELETE /shipping-postcode-rules/{ruleId}` |

## Next Steps

- [Shipping Overview](shipping-overview.md): warehouse allocation, package weights, order grouping, and selection keys
- [Dynamic Shipping Providers](dynamic-shipping-providers.md): live rates from FedEx, UPS, DHL Express, EasyPost, and Shipmondo
- [Discounts Overview](../discounts/discounts-overview.md): creating "Free Shipping over $X" promotions
- [Shipping Tax](../tax/shipping-tax.md): how shipping costs are taxed
