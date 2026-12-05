# Basket Storefront API

[`StorefrontApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontApiController.cs) exposes cookie-backed REST endpoints at `/api/merchello/storefront` for headless and JavaScript-driven storefronts. No authentication is required — anonymous baskets are identified by the `MerchBasketId` cookie.

For the underlying service contract, see [Basket Service](./basket-service.md).

## Basket Mutation Endpoints

All four basket mutations return `BasketOperationResultDto` (summary count and store-currency total, **not** the full line-item list). Call `GET /basket` when you need updated line items and display amounts.

```json
{
  "success": true,
  "message": "Added to basket",
  "itemCount": 1,
  "total": 29.99,
  "formattedTotal": "$29.99"
}
```

### Add to Basket — `POST /basket/add`

Validates the product variant, `AvailableForPurchase`, and add-ons, adds product + linked add-on line items, and applies an active Google auto-discount if present.

```json
{
  "productId": "variant-guid",
  "quantity": 1,
  "addons": [
    { "optionId": "option-guid", "valueId": "value-guid" }
  ]
}
```

- `productId`: product **variant** ID (not `ProductRoot.Id`).
- `quantity`: defaults to `1` (must be `> 0`).
- `addons`: optional non-variant option selections.

On validation failure, returns **`400 Bad Request`** with `BasketOperationResultDto`:

```json
{
  "success": false,
  "message": "This product is currently out of stock",
  "itemCount": 0,
  "total": 0,
  "formattedTotal": "$0.00"
}
```

### Update Quantity — `POST /basket/update`

```json
{
  "lineItemId": "line-item-guid",
  "quantity": 3
}
```

Setting `quantity <= 0` removes that line item. Returns `200 OK` with `BasketOperationResultDto` (`"Quantity updated"`).

### Remove Item — `DELETE /basket/{lineItemId}`

Removes the line item and any linked add-on or product discount line items. Returns `200 OK` with `BasketOperationResultDto` (`"Item removed"`).

### Clear Basket — `POST /basket/clear`

Deletes the current basket if one exists. Returns `200 OK` with `BasketOperationResultDto` (`"Basket cleared"`, `itemCount: 0`, `total: 0`).

## Basket Read Endpoints

### Get Basket — `GET /basket`

Returns `StorefrontBasketDto` with line items, store-currency totals, display-currency totals, tax-inclusive display totals (when `DisplayPricesIncTax` is enabled), `isTaxEstimated`, and optional per-item availability.

| Query Param | Type | Default | Purpose |
|-------------|------|---------|---------|
| `includeAvailability` | `bool` | `false` | Include `allItemsAvailable` and `itemAvailability` (keyed by line item ID) in the same call |
| `countryCode` | `string?` | Current location | Country override for availability check |
| `regionCode` | `string?` | Current location | Region/state override for availability check |

### Get Basket Count — `GET /basket/count`

Lightweight mini-cart endpoint returning `BasketCountDto` (`{ itemCount, total, formattedTotal }`).

### Estimated Shipping — `GET /basket/estimated-shipping`

Query params: `countryCode?`, `regionCode?` (defaults to current customer location). Auto-selects the cheapest option per warehouse group and returns `200 OK` with `EstimatedShippingDto`:

- **Success:** `success: true`, store/display/tax-inclusive shipping, updated `displayTax`, updated `displayTotal` (use directly rather than adding shipping to a previous total), and `groupCount`.
- **Failure:** `200 OK` with `{ "success": false, "message": "No shipping location available" }` (or `"Basket is empty"` / grouping error).

## Availability Endpoints

### Product Availability — `GET /products/{productId}/availability`

Query params: `countryCode?`, `regionCode?`, `quantity` (default `1`). Returns `404 Not Found` (`{ "message": "Product not found" }`) if the variant does not exist, or `200 OK` with `ProductAvailabilityDto`:

```json
{
  "canShipToLocation": true,
  "hasStock": true,
  "availableStock": 15,
  "message": "In Stock",
  "showStockLevels": true
}
```

### Basket Availability — `GET /basket/availability`

Query params: `countryCode?`, `regionCode?`. Returns `BasketAvailabilityDto` (`{ allItemsAvailable, items: [{ lineItemId, productId, canShipToLocation, hasStock, message }] }`).

## Context, Country, and Currency Endpoints

| Method | Endpoint | Request / Behavior | Response DTO |
|--------|----------|--------------------|--------------|
| `GET` | `/context` | Single-call storefront bootstrap | `StorefrontContextDto` (`country`, `regionCode`, `regionName`, `currency`, `basket`) |
| `GET` | `/shipping/countries` | Available shipping countries + current selection | `ShippingCountriesDto` (`countries`, `current`, `currentRegionCode`, `currentRegionName`, `currency`) |
| `GET` | `/shipping/country` | Current shipping country preference | `CountryDto` (`code`, `name`) |
| `POST` | `/shipping/country` | `{ countryCode, regionCode? }`; sets location & mapped currency cookies and updates basket currency preference | `SetCountryResultDto` (`countryCode`, `countryName`, `currencyCode`, `currencySymbol`) |
| `GET` | `/shipping/countries/{countryCode}/regions` | Available shipping regions for a country | `RegionDto[]` (`countryCode`, `regionCode`, `name`) |
| `GET` | `/currency` | Current display currency | `StorefrontCurrencyDto` (`currencyCode`, `currencySymbol`, `decimalPlaces`) |
| `POST` | `/currency` | `{ currencyCode }`; updates basket display currency preference and writes `Merchello.Currency` cookie | `StorefrontCurrencyDto` |

> **Note:** `POST /shipping/country` and `POST /currency` update the basket's display currency preference (`Basket.Currency` / `CurrencySymbol`) after verifying an exchange rate exists — stored basket amounts always remain in store currency.

```javascript
const ctx = await fetch('/api/merchello/storefront/context').then(r => r.json());
// ctx.country   -> { code: "GB", name: "United Kingdom" }
// ctx.currency  -> { currencyCode: "GBP", currencySymbol: "£", decimalPlaces: 2 }
// ctx.basket    -> { itemCount: 3, total: 45.00, formattedTotal: "£45.00" }
```

## Status Codes

| Status | When | Body Shape |
|--------|------|------------|
| `200 OK` | Request succeeded (or `basket/estimated-shipping` soft failure) | Endpoint-specific DTO (`BasketOperationResultDto` and `EstimatedShippingDto` include `success` and `message`) |
| `400 Bad Request` | `POST /basket/add`, `POST /shipping/country`, or `POST /currency` failed validation or rate lookup | `BasketOperationResultDto` for `basket/add`; `{ "message": "..." }` for country/currency |
| `404 Not Found` | Unknown `productId` on `GET /products/{productId}/availability` | `{ "message": "Product not found" }` |
