---
description: Complete Storefront API reference for Merchello baskets, location and currency cookies, product availability, upsells, and customer saved payment methods.
---

# Storefront API Reference

Public JSON API for server-rendered and headless storefronts: baskets, location/currency preferences, stock availability, upsells, and saved payment methods.

**Base URL:** `/api/merchello/storefront`  
**Authentication:** Anonymous by default unless noted.

## Sessions, Cookies & Headless Usage

Merchello tracks shopper context across requests using cookies (or the authenticated Umbraco member record when signed in):

| Cookie | Purpose |
| --- | --- |
| `MerchBasketId` | `HttpOnly` basket identifier for guest shoppers (30-day sliding expiry). Automatically merged when a guest signs in. |
| `Merchello.ShippingCountry` | Selected ISO alpha-2 shipping country (drives tax display, warehouse availability, and default currency). |
| `Merchello.ShippingRegion` | Selected state/province/region code (when applicable). |
| `Merchello.Currency` | Explicit display currency override (basket amounts always remain stored in store currency). |

!!! warning "Headless / SPA Fetch Calls Must Include Cookies"
    Always pass `credentials: "include"` on `fetch()` requests (or `withCredentials: true` in Axios) so `MerchBasketId` and location/currency cookies persist across calls. If your storefront runs on a separate origin from Umbraco, configure ASP.NET Core CORS with explicit origins and `.AllowCredentials()` (never `AllowAnyOrigin()` with credentials) and set `"Merchello:Cookies": { "SameSite": "None" }` in `appsettings.json`. See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md) for the complete setup.

## Typical 5-Step Storefront Flow

1. **Bootstrap context on page load:** Call `GET /context` once to fetch country, region, currency, and basket badge count in a single round-trip.
2. **Switch location or currency (optional):** Call `POST /shipping/country` (auto-updates display currency) or `POST /currency` (explicit currency override).
3. **Check variant availability on product pages:** Call `GET /products/{productId}/availability` before enabling "Add to Basket".
4. **Mutate the basket:** Call `POST /basket/add`, `POST /basket/update`, or `DELETE /basket/{lineItemId}` and update your header badge from the returned `itemCount` and `formattedTotal`.
5. **Render the cart & enter checkout:** Call `GET /basket?includeAvailability=true` to review items, display totals, and stock/shipping eligibility, then transition to the [Checkout API](checkout-api.md).

---

## Storefront Context

### GET `/context`

Bootstrap endpoint returning the customer's shipping location, currency, tax-inclusive display preference, member authentication status, and multi-currency basket summary in a single request (avoids separate `/shipping/country`, `/currency`, and `/basket/count` calls).

```json
{
  "country": { "code": "GB", "name": "United Kingdom" },
  "regionCode": null,
  "regionName": null,
  "currency": { "currencyCode": "GBP", "currencySymbol": "£", "decimalPlaces": 2 },
  "displayPricesIncTax": true,
  "isLoggedIn": true,
  "memberEmail": "shopper@example.com",
  "basket": {
    "itemCount": 3,
    "total": 89.97,
    "formattedTotal": "£89.97",
    "displayTotal": 89.97,
    "formattedDisplayTotal": "£89.97",
    "displayCurrencyCode": "GBP",
    "displayCurrencySymbol": "£"
  }
}
```

---

## Basket

### POST `/basket/add`

Add a product variant (and optional non-variant add-ons) to the basket. If a matching [Google Auto Discount](../advanced/google-auto-discount.md) cookie is active, it is applied automatically.

**Request:**

```json
{
  "productId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "quantity": 2,
  "addons": [{ "optionId": "...", "valueId": "..." }]
}
```

**Response (`200` — `BasketOperationResultDto`):**

```json
{
  "success": true,
  "message": "Added to basket",
  "itemCount": 3,
  "total": 89.97,
  "formattedTotal": "£89.97",
  "displayTotal": 89.97,
  "formattedDisplayTotal": "£89.97",
  "displayCurrencyCode": "GBP",
  "displayCurrencySymbol": "£"
}
```

Returns `400` (same shape with `success: false`) if the product is missing, out of stock, or add-on selections are invalid.

### GET `/basket`

Get full basket line items, store-currency and display-currency totals, tax-inclusive display amounts, and optional stock/shipping availability.

| Query parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `includeAvailability` | bool | `false` | Include per-item stock and location eligibility |
| `countryCode` | string | null | Override country for availability check |
| `regionCode` | string | null | Override region for availability check |

**Response (`200` — `StorefrontBasketDto`):**

```json
{
  "items": [
    {
      "id": "...",
      "sku": "WIDGET-01",
      "name": "Widget",
      "productRootName": "Widget",
      "selectedOptions": [{ "optionName": "Size", "valueName": "M" }],
      "quantity": 2,
      "unitPrice": 29.99,
      "lineTotal": 59.98,
      "displayUnitPrice": 29.99,
      "displayLineTotal": 59.98,
      "formattedDisplayLineTotal": "£59.98",
      "taxRate": 20,
      "isTaxable": true,
      "lineItemType": "Product",
      "dependentLineItemSku": null,
      "parentLineItemId": null
    }
  ],
  "subTotal": 89.97,
  "discount": 0,
  "tax": 18.00,
  "shipping": 5.99,
  "total": 113.96,
  "isTaxEstimated": false,
  "currencySymbol": "£",
  "displaySubTotal": 89.97,
  "displayDiscount": 0,
  "displayTax": 18.00,
  "displayShipping": 5.99,
  "displayTotal": 113.96,
  "formattedDisplayTotal": "£113.96",
  "displayCurrencyCode": "GBP",
  "displayCurrencySymbol": "£",
  "exchangeRate": 1.0,
  "displayPricesIncTax": false,
  "itemCount": 3,
  "isEmpty": false,
  "allItemsAvailable": true,
  "itemAvailability": {
    "<lineItemId>": { "canShipToLocation": true, "hasStock": true, "message": null }
  }
}
```

### GET `/basket/count`

Lightweight badge/header summary (`BasketCountDto`, includes both store-currency and display-currency totals):

```json
{
  "itemCount": 3,
  "total": 89.97,
  "formattedTotal": "£89.97",
  "displayTotal": 89.97,
  "formattedDisplayTotal": "£89.97",
  "displayCurrencyCode": "GBP",
  "displayCurrencySymbol": "£"
}
```

### POST `/basket/update`

Update a line item's quantity.

**Request:** `{ "lineItemId": "3fa85f64-5717-4562-b3fc-2c963f66afa6", "quantity": 3 }`  
**Response (`200`):** `BasketOperationResultDto` (`success`, `message`, `itemCount`, `total`, `formattedTotal`).

### DELETE `/basket/{lineItemId}`

Remove a line item (`lineItemId`: Guid).  
**Response (`200`):** `BasketOperationResultDto`.

### POST `/basket/clear`

Delete the current basket.  
**Response (`200`):** `BasketOperationResultDto` (`itemCount: 0`, `total: 0`).

### GET `/basket/availability`

Check stock and shipping eligibility for every item in the basket.

| Query parameter | Type | Description |
| --- | --- | --- |
| `countryCode` | string | Destination country (uses storefront location if omitted) |
| `regionCode` | string | Destination region |

**Response (`200` — `BasketAvailabilityDto`):**

```json
{
  "allItemsAvailable": true,
  "items": [
    {
      "lineItemId": "...",
      "productId": "...",
      "canShipToLocation": true,
      "hasStock": true,
      "message": null
    }
  ]
}
```

### GET `/basket/estimated-shipping`

Estimate shipping cost by selecting the cheapest option per warehouse group.

| Query parameter | Type | Description |
| --- | --- | --- |
| `countryCode` | string | Destination country (defaults to current storefront location) |
| `regionCode` | string | Destination region |

**Response (`200` — `EstimatedShippingDto`):**

```json
{
  "success": true,
  "estimatedShipping": 5.99,
  "formattedEstimatedShipping": "£5.99",
  "displayEstimatedShipping": 5.99,
  "formattedDisplayEstimatedShipping": "£5.99",
  "displayTotal": 113.96,
  "formattedDisplayTotal": "£113.96",
  "displayTax": 18.00,
  "formattedDisplayTax": "£18.00",
  "displayPricesIncTax": false,
  "groupCount": 1,
  "message": null
}
```

When estimation is unavailable (empty basket or no location), returns `200` with `success: false` and `message`. Also includes `taxInclusiveDisplaySubTotal`, `taxInclusiveDisplayShipping`, `taxInclusiveDisplayDiscount`, and `taxIncludedMessage` when `displayPricesIncTax` is enabled.

---

## Shipping & Location

### GET `/shipping/countries`

Available shipping countries (derived from active warehouse service regions), current selection, and currency (`ShippingCountriesDto`):

```json
{
  "countries": [
    { "code": "GB", "name": "United Kingdom" },
    { "code": "US", "name": "United States" }
  ],
  "current": { "code": "GB", "name": "United Kingdom" },
  "currentRegionCode": null,
  "currentRegionName": null,
  "currency": { "currencyCode": "GBP", "currencySymbol": "£", "decimalPlaces": 2 }
}
```

### GET `/shipping/country`

Current shipping country (`CountryDto`): `{ "code": "GB", "name": "United Kingdom" }`.

### POST `/shipping/country`

Set the customer's shipping country/region. Updates the currency cookie automatically from country-to-currency mapping and validates that an exchange rate exists for the basket's display currency.

**Request:** `{ "countryCode": "US", "regionCode": "CA" }`  
**Response (`200` — `SetCountryResultDto`):**

```json
{ "countryCode": "US", "countryName": "United States", "currencyCode": "USD", "currencySymbol": "$" }
```

Returns `400` if the country code is invalid or no exchange rate is available.

!!! note "Store Currency vs Display Currency"
    Basket amounts always remain stored in **store currency**. Changing country or currency updates the display currency preference; display amounts are calculated on-the-fly at the current exchange rate.

### GET `/shipping/countries/{countryCode}/regions`

Available regions for an ISO country code (e.g., `US`, `CA`). Returns a JSON array (`RegionDto[]`):

```json
[
  { "countryCode": "US", "regionCode": "CA", "name": "California" },
  { "countryCode": "US", "regionCode": "NY", "name": "New York" }
]
```

---

## Currency

### GET `/currency`

Current storefront display currency (`StorefrontCurrencyDto`):

```json
{ "currencyCode": "GBP", "currencySymbol": "£", "decimalPlaces": 2 }
```

### POST `/currency`

Override the display currency preference (sets the currency cookie and updates `Basket.Currency`; stored basket amounts remain in store currency).

**Request:** `{ "currencyCode": "EUR" }`  
**Response (`200`):** `StorefrontCurrencyDto`. Returns `400` if the currency is invalid or no exchange rate is available.

---

## Product Availability

### GET `/products/{productId}/availability`

Check stock and shipping eligibility for a product variant (`productId`: Guid).

| Query parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `countryCode` | string | null | Destination country (uses storefront location if omitted) |
| `regionCode` | string | null | Destination region |
| `quantity` | int | `1` | Quantity to check |

**Response (`200` — `ProductAvailabilityDto`):**

```json
{
  "canShipToLocation": true,
  "hasStock": true,
  "availableStock": 12,
  "message": null,
  "showStockLevels": true
}
```

Returns `404` if the product is not found.

---

## Upsells

**Base URL:** `/api/merchello/storefront/upsells`

### GET `/`

Get upsell suggestions for the current basket at a display location. Automatically records basket session impressions for conversion attribution.

| Query parameter | Type | Description |
| --- | --- | --- |
| `location` | `UpsellDisplayLocation` | Bitwise flags enum: `Checkout` (`1`), `Basket` (`2`), `ProductPage` (`4`), `Email` (`8`), `Confirmation` (`16`), `All` (`31`) |
| `countryCode` | string | Optional override for tax/availability |
| `regionCode` | string | Optional override for tax/availability |

**Response (`200` — `UpsellSuggestionDto[]`):**

```json
[
  {
    "upsellRuleId": "...",
    "heading": "You might also like",
    "message": "Customers also bought...",
    "checkoutMode": "Inline",
    "defaultChecked": false,
    "displayStyles": null,
    "products": [
      {
        "productId": "...",
        "productRootId": "...",
        "name": "Widget Pro",
        "sku": "WIDGET-PRO",
        "price": 29.99,
        "formattedPrice": "£29.99",
        "priceIncludesTax": false,
        "taxRate": 20,
        "imageUrl": "/media/widget-pro.jpg",
        "availableForPurchase": true,
        "hasVariants": false
      }
    ]
  }
]
```

`checkoutMode` (`CheckoutUpsellMode`) values: `Inline`, `Interstitial`, `OrderBump`, `PostPurchase`.

### GET `/product/{productId}`

Get `ProductPage` upsell suggestions for a product (`productId`: Guid). Accepts `countryCode` and `regionCode` query parameters. Returns `UpsellSuggestionDto[]` (records basket session impressions if the shopper already has an active basket).

### POST `/events`

Record batched upsell `Impression` or `Click` analytics events. Returns `204 No Content`.

- **Limits:** Maximum **50 events per batch** (`400 Bad Request` if exceeded) and **60 requests/minute per IP** (`429 Too Many Requests`, key `upsell-events:{ip}`).

```json
{
  "events": [
    {
      "upsellRuleId": "...",
      "displayLocation": 4,
      "productId": "...",
      "eventType": "Click"
    }
  ]
}
```

!!! note "Enum Serialization"
    `displayLocation` serializes as the `UpsellDisplayLocation` integer flag (`1` Checkout, `2` Basket, `4` ProductPage, `8` Email, `16` Confirmation), while `eventType` accepts string values (`"Impression"`, `"Click"`).

---

## Saved Payment Methods

**Base URL:** `/api/merchello/storefront/payment-methods`  
**Authentication:** All endpoints (including `/providers`) require Umbraco member authentication (`401` if unauthenticated). Customers can only access their own methods.

### GET `/`

List the authenticated customer's saved payment methods (`StorefrontSavedMethodDto[]`):

```json
[
  {
    "id": "...",
    "providerAlias": "stripe",
    "methodType": 0,
    "cardBrand": "Visa",
    "last4": "4242",
    "expiryFormatted": "12/26",
    "isExpired": false,
    "displayLabel": "Visa ending in 4242",
    "isDefault": true,
    "iconHtml": "<svg>...</svg>"
  }
]
```

`methodType` (`SavedPaymentMethodType`) values: `0` (`Card`), `1` (`PayPal`), `2` (`BankAccount`), `3` (`Other`).

### POST `/setup`

Create a provider vault setup session (e.g., Stripe SetupIntent).

**Request (`VaultSetupRequestDto`):**

```json
{
  "providerAlias": "stripe",
  "methodAlias": "cards-elements",
  "returnUrl": "https://example.com/account/payment-methods",
  "cancelUrl": "https://example.com/account/payment-methods"
}
```

**Response (`200` — `VaultSetupResponseDto`):**

```json
{
  "success": true,
  "setupSessionId": "...",
  "clientSecret": "seti_..._secret_...",
  "redirectUrl": null,
  "providerCustomerId": "cus_...",
  "sdkConfig": {}
}
```

Returns `400` with `success: false` and `errorMessage` on failure.

### POST `/confirm`

Confirm vault setup and persist the saved payment method.

**Request (`VaultConfirmRequestDto`):**

```json
{
  "providerAlias": "stripe",
  "setupSessionId": "...",
  "paymentMethodToken": "pm_...",
  "providerCustomerId": "cus_...",
  "setAsDefault": true
}
```

**Response (`200`):** `{ "success": true, "paymentMethod": { /* StorefrontSavedMethodDto */ } }`  
Returns `400` with `{ "success": false, "error": "..." }` on failure.

### POST `/{id}/set-default`

Mark saved payment method `id` (Guid) as default.  
**Responses:** `200` `{ "success": true, "message": "Default payment method updated." }`, `404` if missing or owned by another customer, `400` on error.

### DELETE `/{id}`

Delete saved payment method `id` (Guid).  
**Responses:** `200` `{ "success": true, "message": "Payment method deleted." }`, `404` if missing or owned by another customer, `400` on error.

### GET `/providers`

List enabled payment providers that support vaulted payments and have vaulting turned on:

```json
[
  {
    "alias": "stripe",
    "displayName": "Stripe",
    "iconHtml": "<svg>...</svg>",
    "requiresProviderCustomerId": true
  }
]
```

---

## Next Steps

- [Checkout API Reference](checkout-api.md) — complete checkout, shipping, discount, and payment endpoints
- [Storefront Context](../storefront/storefront-context.md) — server-side location, currency, and tax-inclusive display helpers
- [Basket API (JavaScript)](../shopping/basket-api.md) — frontend integration patterns and examples
- [OpenAPI / Swagger Documentation](openapi-swagger.md) — generating typed TypeScript clients
