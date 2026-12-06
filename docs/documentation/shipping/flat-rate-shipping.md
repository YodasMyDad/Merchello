---
description: Configure flat-rate shipping options with destination rates, weight-tier surcharges, postcode rules, common recipes, and troubleshooting steps.
---

# Flat Rate Shipping

Flat-rate shipping calculates checkout costs from database-configured destination rates, weight-tier surcharges, and postcode rules — with zero external carrier API calls.

## How It Works

[`FlatRateShippingProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/BuiltIn/FlatRateShippingProvider.cs) (key: `flat-rate`) evaluates `ShippingOption` records assigned to a warehouse. Base destination lookup and weight-tier calculation live in [`ShippingCostResolver`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/ShippingCostResolver.cs), while postcode evaluation lives in [`PostcodeMatcher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/PostcodeMatcher.cs).

Total flat-rate cost = **base destination cost** + **weight-tier surcharge** + **postcode surcharge** (unless excluded by destination exclusion or a `Block` postcode rule).

!!! important "Flat-rate vs dynamic provider keys"
    Only `flat-rate` options carry fixed costs in the database. Dynamic providers (`UsesLiveRates = true`) must not use fixed-cost entries — to offer a fixed-price carrier option (e.g., `"FedEx Ground $8.99"`), create it with `providerKey: "flat-rate"`.

## Creating a Shipping Option

Where you create flat-rate options in the backoffice depends on your store mode (see [Store Settings & Modes](../store-configuration/store-settings.md)):

- **Simple Mode:** go to **Merchello > Shipping** and add or edit shipping options directly.
- **Advanced Mode:** go to **Merchello > Warehouses > [Warehouse]** and manage shipping options on each warehouse.

You can also create options via the Admin API (`POST /umbraco/api/v1/shipping-options`):

```json
{
  "name": "Standard Shipping",
  "providerKey": "flat-rate",
  "warehouseId": "...",
  "fixedCost": 5.99,
  "daysFrom": 3,
  "daysTo": 5,
  "isNextDay": false
}
```

Key fields on `CreateShippingOptionDto`:

| Field | Default | Description |
| ----- | ------- | ----------- |
| `name` | *(required)* | Customer-facing method name |
| `warehouseId` | *(required)* | Owning warehouse (only options on the fulfilling warehouse appear at checkout) |
| `providerKey` | `"flat-rate"` | Provider key |
| `fixedCost` | `null` | Fallback cost when no destination rate matches (`null` normalizes to `0` for `flat-rate`; `0` = free shipping) |
| `daysFrom` / `daysTo` | `3` / `5` | Estimated delivery window shown at checkout |
| `isNextDay` / `nextDayCutOffTime` | `false` / `null` | Next-day delivery flag and optional UTC cutoff `TimeSpan` |
| `allowsDeliveryDateSelection` | `false` | Enables customer delivery-date picker (with optional `minDeliveryDays`, `maxDeliveryDays`, `allowedDaysOfWeek`, `isDeliveryDateGuaranteed`) |
| `excludedRegions` | `null` | Countries/regions where this option is unavailable (`GetTotalShippingCost()` returns `null`) |

## Common Setup Recipes

| Goal | How to Configure It |
|------|---------------------|
| **Free Standard Shipping** | Create a `flat-rate` option named `"Free Standard Shipping"` with `fixedCost: 0` (leave destination costs empty, or add `excludedRegions` for territories you don't subsidize). |
| **Free Shipping Over $X** | Create your normal paid option (e.g., `"Standard Shipping"` at `$5.99`), then create an automatic **Free Shipping** discount in **Merchello > Discounts** with a minimum order subtotal threshold. See [Discount Engine](../discounts/discounts-overview.md). |
| **Click & Collect / Store Pickup** | Create a `flat-rate` option named `"Click & Collect"` with `fixedCost: 0`. Optionally restrict it to local postcodes or enable `allowsDeliveryDateSelection` so buyers pick a collection day. |
| **Block Remote Postcodes / PO Boxes** | Add a Postcode Rule on the option with `action: "Block"` (using `OutcodeRange`, `NumericRange`, or `Prefix`) to hide the option for restricted zones — or use `action: "Surcharge"` to recover remote courier fees. |

## Destination-Based Costs

`ShippingCostResolver.ResolveBaseCost()` resolves costs in priority order:

1. **State/Region** — exact `countryCode` + `regionCode` (e.g., `US` + `CA`)
2. **Country** — `countryCode` with no `regionCode` (e.g., `US`)
3. **Universal** — wildcard `*` with no `regionCode`
4. **Fixed cost fallback** — `ShippingOption.FixedCost` (`0` when `null` on `flat-rate`)

| Country | Region | Cost | Matches |
| ------- | ------ | ---- | ------- |
| `US` | `CA` | $3.99 | California |
| `US` | *(empty)* | $5.99 | All other US states |
| `GB` | *(empty)* | $12.99 | United Kingdom |
| `*` | *(empty)* | $19.99 | All other countries (catch-all) |

Add via `POST /umbraco/api/v1/shipping-options/{optionId}/costs`:

```json
{
  "countryCode": "US",
  "regionCode": "CA",
  "cost": 3.99
}
```

## Weight Tiers

Weight tiers add a surcharge on top of the base destination cost based on the shipping group's combined package weight (in kilograms). `minWeightKg` is **inclusive** (`weight >= minWeightKg`) and `maxWeightKg` is **exclusive** (`weight < maxWeightKg`, or unbounded when `null`). Location priority matches destination costs: **State > Country > Universal (`*`)**.

Define non-overlapping ranges per location so the intended tier matches cleanly:

| Country | Region | `minWeightKg` | `maxWeightKg` | Surcharge |
| ------- | ------ | ------------- | ------------- | --------- |
| `US` | | `5.0` | `10.0` | $2.00 |
| `US` | | `10.0` | `20.0` | $5.00 |
| `US` | | `20.0` | `null` | $10.00 |
| `*` | | `5.0` | `10.0` | $3.00 |
| `*` | | `10.0` | `null` | $7.00 |

Example: a 12 kg US group pays $5.99 base + $5.00 (`10.0 <= 12 < 20.0`) = **$10.99**.

Add via `POST /umbraco/api/v1/shipping-options/{optionId}/weight-tiers`:

```json
{
  "countryCode": "US",
  "regionCode": null,
  "minWeightKg": 5.0,
  "maxWeightKg": 10.0,
  "surcharge": 2.00
}
```

## Postcode Rules

[`IPostcodeMatcher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/PostcodeMatcher.cs) evaluates country-scoped postcode rules to either **block** delivery (`Action = "Block"`) or add a **flat surcharge** (`Action = "Surcharge"`) on top of base + weight costs. Postcodes are normalized (uppercase, spaces/hyphens stripped except numeric ranges).

| `matchType` | Value | Pattern Example | Behavior | Specificity |
| ----------- | ----- | --------------- | -------- | ----------- |
| `Exact` | `30` | `SW1A 1AA` | Exact normalized postcode match | `100` (highest) |
| `OutcodeRange` | `10` | `IV21-IV28` | UK outcode numeric range (same letter prefix) | `50` |
| `NumericRange` | `20` | `90001-90099` | Numeric ZIP/postal code range (handles `ZIP+4`) | `50` |
| `Prefix` | `0` | `SW1` | Starts-with match (no `*` wildcard) | `10 + pattern.Length` |

When multiple rules match, the **most specific** rule wins; ties break with `Block` before `Surcharge`.

Add via `POST /umbraco/api/v1/shipping-options/{optionId}/postcode-rules`:

```json
{
  "countryCode": "GB",
  "pattern": "IV21-IV28",
  "matchType": "OutcodeRange",
  "action": "Surcharge",
  "surcharge": 15.00,
  "description": "Scottish Highlands surcharge"
}
```

## Currency Conversion

All flat-rate costs, weight surcharges, and postcode surcharges are stored in the **store currency**. When quoting or displaying in another currency, rates are fetched from `IExchangeRateCache`, multiplied by the display rate, rounded via `ICurrencyService`, and adjusted for tax-inclusive display if configured.

## Troubleshooting Missing Flat-Rate Options

If a flat-rate option you created does not appear at checkout, check these common causes:

- **Warehouse service regions:** Confirm the warehouse has the customer's shipping country/state enabled in its **Service Regions** (**Merchello > Shipping** in Simple Mode, or **Merchello > Warehouses > [Warehouse]** in Advanced Mode).
- **Product warehouse & stock:** Verify every physical item in the basket is assigned to that warehouse and has available stock (`Stock - Reserved >= qty`, or `TrackStock = false`).
- **Excluded regions or `Block` postcode rules:** Check the option's **Excluded Regions** and **Postcode Rules** — a `Block` match hides the option completely for that destination.
- **Product-level allow/exclude lists:** Check whether any product in the basket uses `ShippingRestrictionMode` (`AllowList` or `ExcludeList`) that filters out this option.
- **Wrong `providerKey`:** Ensure the option uses `providerKey: "flat-rate"` rather than a dynamic carrier key.

## Backoffice API Reference

All routes are relative to `/umbraco/api/v1` (see [`ShippingOptionsApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/ShippingOptionsApiController.cs)):

| Method | Endpoint | Description |
| ------ | -------- | ----------- |
| `GET` | `/shipping-options` | List all shipping options |
| `GET` | `/shipping-options/{id}` | Get option detail (costs, tiers, postcode rules, exclusions) |
| `POST` | `/shipping-options` | Create a shipping option |
| `PUT` | `/shipping-options/{id}` | Update a shipping option |
| `DELETE` | `/shipping-options/{id}` | Delete a shipping option |
| `POST` | `/shipping-options/{optionId}/costs` | Add a destination cost |
| `PUT` | `/shipping-costs/{costId}` | Update a destination cost |
| `DELETE` | `/shipping-costs/{costId}` | Delete a destination cost |
| `POST` | `/shipping-options/{optionId}/weight-tiers` | Add a weight tier |
| `PUT` | `/shipping-weight-tiers/{tierId}` | Update a weight tier |
| `DELETE` | `/shipping-weight-tiers/{tierId}` | Delete a weight tier |
| `POST` | `/shipping-options/{optionId}/postcode-rules` | Add a postcode rule |
| `PUT` | `/shipping-postcode-rules/{ruleId}` | Update a postcode rule |
| `DELETE` | `/shipping-postcode-rules/{ruleId}` | Delete a postcode rule |

## Next Steps

- [Shipping Overview](shipping-overview.md) — warehouse allocation and selection keys
- [Dynamic Shipping Providers](dynamic-shipping-providers.md) — live rates from FedEx, UPS, DHL Express, EasyPost, and Shipmondo
- [Package Configuration](package-configuration.md) — product weights for weight-tier calculations
- [Discount Engine](../discounts/discounts-overview.md) — creating "Free Shipping over $X" promotions
- [Shipping Tax](../tax/shipping-tax.md) — how shipping costs are taxed
