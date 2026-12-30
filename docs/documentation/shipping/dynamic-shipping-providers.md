---
description: Compare and configure live carrier shipping providers (FedEx, UPS, DHL Express, EasyPost, Shipmondo), test sandbox quotes, and troubleshoot missing rates.
---

# Dynamic Shipping Providers

Dynamic shipping providers (`ConfigCapabilities.UsesLiveRates = true`) fetch live rates from carrier APIs using package weights, dimensions, and origin/destination addresses. Merchello ships five built-in dynamic providers (**FedEx**, **UPS**, **DHL Express**, **EasyPost**, **Shipmondo**) and auto-discovers custom `IShippingProvider` plugins via `ExtensionManager`. For flat-rate vs dynamic differences and the rule against mixing fixed costs with live-rate providers, see [Shipping Overview](shipping-overview.md).

## Built-in Dynamic Providers Comparison

| Provider | Key | Type | Regional Strengths | Negotiated Rates | Package Units Sent | Sandbox Auth |
| --- | --- | --- | --- | --- | --- | --- |
| **[FedEx](#fedex)** | `fedex` | Direct carrier | North America & global express | Yes (`account` / `list`) | US origins: `lb`/`in`; non-US: `kg`/`cm` | `environment: sandbox` (`apis-sandbox.fedex.com`) + test account `740561073` |
| **[UPS](#ups)** | `ups` | Direct carrier | North America, Europe & global | Optional (`useNegotiatedRates`) | US/PR origins: `lb`/`in`; non-US: `kg`/`cm` (`10×10×10 cm` fallback for GB/PL domestic) | `environment: sandbox` (`wwwcie.ups.com`, same Client ID/Secret) |
| **[DHL Express](#dhl-express)** | `dhl` | Direct carrier | International & cross-border EU/UK/APAC | Yes (account rates) | `kg`, `cm` (default `10×10×10 cm`) | `environment: sandbox` (MyDHL Basic Auth) |
| **[EasyPost](#easypost)** | `easypost` | Aggregator | US & global (USPS, UPS, FedEx, DHL, 100+) | Yes (`rate`/`list_rate`/`retail_rate`) | Auto-converts to `oz` / `in` | Key prefix (`EZTK*` test vs `EZAK*` live) |
| **[Shipmondo](#shipmondo)** | `shipmondo` | Aggregator | Nordics & Europe (GLS, PostNord `pdk`/`pse`/`pno`, DAO, Bring, DHL, UPS) | Yes (Shipmondo freight agreements) | Auto-converts to `g` / rounded `cm` | `environment: sandbox` (`sandbox.shipmondo.com`) |

## Two-Step Setup & Sandbox Testing

1. **Global credentials (Merchello → Configuration → Providers → Shipping):** Click **Setup Instructions** (`?`), click **Configure**, enter sandbox credentials (`environment = sandbox`, or `EZTK*` for EasyPost), save, and toggle **Enabled**.
2. **Origin address & per-warehouse overrides:** Set a full dispatch/origin address (country + postal/ZIP code) under **Merchello → Logistics → Shipping** (Simple Mode) or **Merchello → Logistics → Warehouses → [Warehouse]** (Advanced Mode). Globally enabled dynamic carriers work automatically in **Simple Mode** once a Dispatch Address is configured; per-warehouse `WarehouseProviderConfig` settings (enable/disable toggles, **service exclusions**, **percentage markup**, and **transit-day overrides**) are managed in **Advanced Mode** under **Merchello → Logistics → Warehouses → [Warehouse]**.
3. **Product packages:** Set package weights and dimensions on shippable products ([Package Configuration](shipping-overview.md#package-configuration-and-customs-hs-codes)).
4. **Test & promote:** Click **Test** on the carrier card with a sample origin/destination quote. For production, switch `environment` to `production` (or EasyPost `EZAK*`), replace sandbox account numbers (e.g., FedEx `740561073`), and re-run **Test**.

---

## Provider Configuration Reference

### FedEx

**Provider Key:** `fedex` | Source: [`FedExShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/FedEx/FedExShippingProvider.cs) (`Constants.ShippingProviders.ConfigKeys`). Uses FedEx REST Rates & Transit Times API v1 (`https://apis.fedex.com/rate/v1/rates/quotes` in production, `https://apis-sandbox.fedex.com` in sandbox) with automatic 401 token refresh retry, `rateRequestControlParameters.returnTransitTimes = true`, US imperial (`LB`/`IN`) vs non-US metric (`KG`/`CM`) units, automatic `customsClearanceDetail` on international routes, and translation of FedEx's own currency codes (such as `UKL` for `GBP`).

| Key | Required | Notes |
| --- | --- | --- |
| `clientId` / `clientSecret` | Yes | [FedEx Developer Portal](https://developer.fedex.com) OAuth credentials; `clientSecret` encrypted |
| `accountNumber` | Yes | Sandbox test account `740561073`. Never use a production account in `sandbox`. |
| `environment` | Yes | `sandbox` (default) or `production` |
| `pickupType` | No | `DROPOFF_AT_FEDEX_LOCATION` (default), `USE_SCHEDULED_PICKUP`, `CONTACT_FEDEX_TO_SCHEDULE` |
| `rateType` | No | `account` (default, prefers negotiated `ACCOUNT` rates) or `list` (prefers published `LIST` rates) |
| `residentialDelivery` | No | `false` (default) or `true`; marks destinations residential (enables Home Delivery & residential surcharges) |
| `grantType` | No | `client_credentials` (default), `csp_credentials` (auto-selected if child keys set), or `client_pc_credentials` |
| `childKey` / `childSecret` | No | Optional CSP / parent-child OAuth |

**Service types (16):** Domestic: `FEDEX_GROUND`, `GROUND_HOME_DELIVERY`, `FEDEX_EXPRESS_SAVER`, `FEDEX_2_DAY`, `FEDEX_2_DAY_AM`, `STANDARD_OVERNIGHT`, `PRIORITY_OVERNIGHT`, `FIRST_OVERNIGHT`, `SMART_POST`, `FEDEX_REGIONAL_ECONOMY`. International: `INTERNATIONAL_ECONOMY`, `INTERNATIONAL_PRIORITY`, `FEDEX_INTERNATIONAL_PRIORITY`, `FEDEX_INTERNATIONAL_PRIORITY_EXPRESS`, `INTERNATIONAL_FIRST`, `FEDEX_INTERNATIONAL_CONNECT_PLUS`.

### UPS

**Provider Key:** `ups` | Source: [`UpsShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/UPS/UpsShippingProvider.cs). Uses UPS Rating REST API **v2409** (`POST /api/rating/v2409/Shoptimeintransit`) with OAuth2 client credentials (`x-merchant-id` header + automatic 401 retry), `ShipFrom` + `ShipmentTotalWeight`, international `InvoiceLineTotal`, US/PR imperial (`LBS`/`IN`) vs non-US metric (`KGS`/`CM`) units (with `10×10×10 cm` fallback dimensions on GB/PL domestic routes), and full `TimeInTransit` + `GuaranteedDelivery` transit parsing.

| Key | Required | Notes |
| --- | --- | --- |
| `clientId` / `clientSecret` | Yes | Works for both sandbox and production; `clientSecret` encrypted |
| `accountNumber` | Yes | 6-character UPS shipper number |
| `environment` | Yes | `sandbox` (default, `wwwcie.ups.com`) or `production` (`onlinetools.ups.com`) |
| `useNegotiatedRates` | No | `true`/`false` (default `false`); requests contract pricing (`NegotiatedRatesIndicator`) |
| `pickupType` | No | `01` Daily Pickup (default), `03` Customer Counter, `06` One Time Pickup, `19` Letter Center, `20` Air Service Center |
| `customerClassification` | No | US origins only: `""` UPS Default, `00` Shipper Number Rates, `01` Daily, `04` Retail, `05` Regional, `06` General List, `53` Standard List |
| `residentialDelivery` | No | `false` (default) or `true`; sends `ResidentialAddressIndicator = "Y"` for residential surcharges and Saturday delivery transit rules |

**Service types (22):** Domestic US: `03` (Ground), `12` (3 Day Select), `02` (2nd Day Air), `59` (2nd Day Air A.M.), `13` (Next Day Air Saver), `01` (Next Day Air), `14` (Next Day Air Early). International & Global: `11` (Standard), `65` (Worldwide Saver), `08` (Worldwide Expedited), `07` (Worldwide Express), `54` (Worldwide Express Plus), `96` (Worldwide Express Freight), `71` (Worldwide Express Freight Midday), `17` (Worldwide Economy DDU), `72` (Worldwide Economy DDP). Regional / Europe: `70` (Access Point Economy), `74` (Express 12:00), `82` (Today Standard), `83` (Today Dedicated Courier), `85` (Today Express), `86` (Today Express Saver).

### DHL Express

**Provider Key:** `dhl` | Source: [`DhlShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/DHL/DhlShippingProvider.cs). MyDHL API v3.1+ (`POST /rates`) with HTTP Basic Auth (`apiKey:apiSecret`), recommended tracing headers (`Message-Reference`, `Message-Reference-Date`, `Plugin-Name`), metric packages, `nextBusinessDay: true` weekend/after-cutoff rollover, committed `QDDC` delivery estimates, automatic `isCustomsDeclarable: false` on domestic routes, `monetaryAmount` (`declaredValue`) on international declarable quotes, and automatic `STTXA` tax deduction from `totalPriceBreakdown` so rates stay net tax-exclusive.

| Key | Required | Notes |
| --- | --- | --- |
| `apiKey` / `apiSecret` | Yes | Both encrypted; MyDHL Basic Auth credentials |
| `accountNumber` | Yes | DHL Express shipper account number |
| `environment` | Yes | `sandbox` (default) or `production` |
| `isCustomsDeclarable` | No | `false` (default) or `true` for dutiable international goods (automatically `false` on domestic routes) |
| `plannedShippingDaysOffset` | No | `0`, `1` (default), `2`, or `3` days ahead |

**Service types (16):** `P` (Express Worldwide), `U` (Express Worldwide EU), `N` (Express Domestic), `K` (Express 9:00), `T` (Express 12:00), `Y` (Express 12:00 Non-Doc), `D` (Express Worldwide Doc), `W` (Economy Select), `1` (Express Domestic 12:00), `O` (Express Domestic 10:30), `I` (Express Domestic 9:00), `H` (Economy Select EU), `E` (Express 9:00 Non-Doc), `Q` (Medical Express), `7` (Express Worldwide B2C), `8` (Express Easy).

### EasyPost

**Provider Key:** `easypost` | Source: [`EasyPostShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/EasyPost/EasyPostShippingProvider.cs). API v2 (`POST /v2/shipments` single-parcel, `POST /v2/orders` multi-parcel); auto-converts metric to `oz`/`in`; deduplicates duplicate `Carrier:Service` quotes across multiple carrier accounts (keeping the cheapest); attaches carrier-aware tracking URLs (`USPS`, `UPS`, `FedEx`, `DHL`, `CanadaPost`, `RoyalMail`, `DPD`, `AustraliaPost`, `Purolator`, `OnTrac`, `Evri`, `GLS`); emits deterministic `Carrier:Service` codes (e.g., `dyn:easypost:USPS:Priority`).

| Key | Required | Notes |
| --- | --- | --- |
| `apiKey` | Yes | Encrypted; test (`EZTK*`) or live (`EZAK*`) key |
| `rateType` | No | `rate` (default), `list_rate`, or `retail_rate` |
| `carrierAccountIds` | No | Optional comma-separated carrier account IDs (`ca_*`) |
| `residentialDelivery` | No | `false` (default) or `true`; sends `to_address.residential = true` |

### Shipmondo

**Provider Key:** `shipmondo` | Source: [`ShipmondoShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Shipmondo/ShipmondoShippingProvider.cs). API v3 (`POST /api/public/v3/quotes/list` for Shipmondo freight agreement quotes + `GET /api/public/v3/products` for dynamic per-route service discovery), HTTP Basic Auth (`apiUser:apiKey`); converts weights to grams; attaches carrier-aware tracking URLs (`GLS`, `PostNord`, `DAO`, `Bring`, `DHL`, `UPS`, `FedEx`, `DPD`, `bpost`, `Danske Fragtmænd`); emits `carrierCode:productCode` codes (e.g., `dyn:shipmondo:gls:GLSDK_SD`, `dyn:shipmondo:pdk:PDK_MH`).

| Key | Required | Notes |
| --- | --- | --- |
| `apiUser` / `apiKey` | Yes | API username / encrypted API key |
| `environment` | Yes | `sandbox` (default) or `production` |
| `carrierCodes` | No | Optional comma-separated filter (e.g., `gls,pdk,dao,bring,dhl,ups` — note Shipmondo uses `pdk`/`pse`/`pno` for PostNord DK/SE/NO) |
| `includeVat` | No | `false` (default, `price_before_vat` net) or `true` (`price`, sets `RatesIncludeTax = true`) |

---

## Rate Fetching, Caching, Currency & Fallbacks

`DefaultOrderGroupingStrategy` calls `IShippingQuoteService.GetQuotesForWarehouseAsync(GetWarehouseQuotesParameters, ct)` sequentially per warehouse group (because `EFCoreScope` uses `AsyncLocal` ambient state), passing `WarehouseId`, `WarehouseAddress`, `Packages`, `ItemsSubtotal` (used as international declared/customs value), `DestinationCountry`/`State`/`Postal`/`City`/`Address`, and `Currency` (`storeCurrencyCode`).

- **Caching:** `ShippingQuoteService` caches quotes **10 minutes** (`shipping-quote:` prefix, `shipping-quotes` tag, keyed by warehouse, destination, currency, and SHA-256 hash of sorted packages). `ShippingProviderManager` invalidates `shipping-quotes` across load-balanced nodes whenever a provider is saved, toggled, reordered, or deleted.
- **Currency conversion:** Providers resolve `StoreCurrencyCode` via `IMerchelloStoreSettingsService`; mismatched carrier currencies convert via `IExchangeRateCache` (multiply) and round via `ICurrencyService`.
- **Server-authoritative quoted rates:** Selections pass `dyn:{provider}:{serviceCode}` to `POST /api/merchello/checkout/shipping`; client-supplied `quotedCosts` are ignored. Merchello enforces `Math.Min(liveCost, serverQuotedCost)` from server-recorded `CheckoutSession.QuotedShippingCosts` within the 30-minute fingerprinted window.
- **Error & fallback handling:** Carrier exceptions/errors are logged and omitted so flat-rate options and other carriers stay selectable. Checkout waits at most `Merchello:CarrierQuoteTimeoutSeconds` (default 10) for each carrier. The log names this setting when a carrier needs longer. A failed carrier is asked again after 30 seconds, and one that is down (time-outs, slow connection or server errors, or HTTP 429, twice in a row) is skipped for all shoppers for 30 seconds. Shoppers see a neutral text, and the carrier's own message is in the log. Custom providers returning fallback estimates set `ShippingRateQuote.IsFallbackRate = true` and `FallbackReason`, propagating to `ShippingOptionInfo` and `HasFallbackRates` on group DTOs.
- **Blocking dynamic options per product:** `ProductRoot.AllowExternalCarrierShipping = false` suppresses all dynamic options for the entire shipping group containing that product.

### Troubleshooting Missing Carrier Rates

1. **Check `AllowExternalCarrierShipping`:** Any item with `false` suppresses all dynamic rates for its entire group.
2. **Check provider status & warehouse overrides:** Confirm the provider is enabled globally (**Merchello → Configuration → Providers → Shipping**). In **Simple Mode**, globally enabled carriers quote automatically once a Dispatch Address is set; in **Advanced Mode**, also confirm the fulfilling warehouse's `WarehouseProviderConfig` is enabled and does not exclude all returned services.
3. **Check addresses & packages:** Valid origin + destination country and postal/ZIP codes, plus product package weights.
4. **Check quote cache & FX rates:** Remember 10-minute `shipping-quotes` caching; if a carrier returns another currency (e.g., Shipmondo `DKK` on a `EUR` store), verify an active [Exchange Rate Provider](../multi-currency/exchange-rate-providers.md) supports the pair and inspect application logs.

## Custom Dynamic Providers

Extend `ShippingProviderBase` (`IShippingProvider` in [`IShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs)) with `ConfigCapabilities.UsesLiveRates = true`; `ExtensionManager` auto-discovers it. See [Creating Shipping Providers](../extending/creating-shipping-providers.md) for the complete interface contract and walkthrough.

## Next Steps

- [Shipping Overview](shipping-overview.md): architecture, order grouping, package configuration, HS codes, and selection keys
- [Flat Rate Shipping](flat-rate-shipping.md): pairing flat-rate options as a resilient fallback
- [Caching](../caching/caching.md): invalidating the `shipping-quotes` cache tag
- [Creating Shipping Providers](../extending/creating-shipping-providers.md): building a custom carrier integration
