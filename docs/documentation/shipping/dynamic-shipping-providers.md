---
description: Compare and configure live carrier shipping providers (FedEx, UPS, DHL Express, EasyPost, Shipmondo), test sandbox quotes, and troubleshoot missing rates.
---

# Dynamic Shipping Providers

Dynamic shipping providers (`ConfigCapabilities.UsesLiveRates = true`) fetch live rates from carrier APIs using package weights, dimensions, and origin/destination addresses. Merchello ships five built-in dynamic providers (**FedEx**, **UPS**, **DHL Express**, **EasyPost**, **Shipmondo**) and auto-discovers custom `IShippingProvider` plugins via `ExtensionManager`. For flat-rate vs dynamic differences and the rule against mixing fixed costs with live-rate providers, see [Shipping Overview](shipping-overview.md).

## Built-in Dynamic Providers Comparison

| Provider | Key | Type | Regional Strengths | Negotiated Rates | Package Units Sent | Sandbox Auth |
| --- | --- | --- | --- | --- | --- | --- |
| **[FedEx](#fedex)** | `fedex` | Direct carrier | North America & global express | Yes (account rates) | `kg`, rounded `cm` | `environment: sandbox` + test account `740561073` |
| **[UPS](#ups)** | `ups` | Direct carrier | North America, Europe & global | Optional (`useNegotiatedRates`) | `kg`, rounded `cm` | `environment: sandbox` (same Client ID/Secret) |
| **[DHL Express](#dhl-express)** | `dhl` | Direct carrier | International & cross-border EU/UK/APAC | Yes (account rates) | `kg`, `cm` (default `10×10×10 cm`) | `environment: sandbox` (MyDHL Basic Auth) |
| **[EasyPost](#easypost)** | `easypost` | Aggregator | US & global (USPS, UPS, FedEx, DHL, 100+) | Yes (`rate`/`list_rate`/`retail_rate`) | Auto-converts to `oz` / `in` | Key prefix (`EZTK*` test vs `EZAK*` live) |
| **[Shipmondo](#shipmondo)** | `shipmondo` | Aggregator | Nordics & Europe (GLS, PostNord, DAO, Bring, DHL) | Yes (carrier agreements) | Auto-converts to `g` / rounded `cm` | `environment: sandbox` (`sandbox.shipmondo.com`) |

## Two-Step Setup & Sandbox Testing

1. **Global credentials (**Merchello > Providers > Shipping**):** Click **Setup Instructions** (`?`), click **Configure**, enter sandbox credentials (`environment = sandbox`, or `EZTK*` for EasyPost), save, and toggle **Enabled**.
2. **Per-warehouse enablement (`WarehouseProviderConfig`):** Under **Merchello > Shipping** (Simple Mode) or **Merchello > Warehouses > [Warehouse]** (Advanced Mode), verify the warehouse has a full **origin address** (country + postal/ZIP code), enable the carrier, and optionally configure **service exclusions**, **percentage markup**, or **transit-day overrides**.
3. **Product packages:** Set package weights and dimensions on shippable products ([Package Configuration](shipping-overview.md#package-configuration-and-customs-hs-codes)).
4. **Test & promote:** Click **Test** on the carrier card with a sample origin/destination quote. For production, switch `environment` to `production` (or EasyPost `EZAK*`), replace sandbox account numbers (e.g., FedEx `740561073`), and re-run **Test**.

---

## Provider Configuration Reference

### FedEx

**Provider Key:** `fedex` | Source: [`FedExShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/FedEx/FedExShippingProvider.cs) (`Constants.ShippingProviders.ConfigKeys`):

| Key | Required | Notes |
| --- | --- | --- |
| `clientId` / `clientSecret` | Yes | [FedEx Developer Portal](https://developer.fedex.com); `clientSecret` encrypted |
| `accountNumber` | Yes | Sandbox test account `740561073` (test meter `118794267`). Never use a production account in `sandbox`. |
| `environment` | Yes | `sandbox` (default) or `production` |
| `grantType` | No | `client_credentials` (default), `csp_credentials` (auto-selected if child keys set), or `client_pc_credentials` |
| `childKey` / `childSecret` | No | Optional CSP / parent-child OAuth |

**Service types (8):** `FEDEX_GROUND`, `FEDEX_2_DAY`, `FEDEX_2_DAY_AM`, `STANDARD_OVERNIGHT`, `PRIORITY_OVERNIGHT`, `FIRST_OVERNIGHT`, `INTERNATIONAL_ECONOMY`, `INTERNATIONAL_PRIORITY`.

### UPS

**Provider Key:** `ups` | Source: [`UpsShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/UPS/UpsShippingProvider.cs):

| Key | Required | Notes |
| --- | --- | --- |
| `clientId` / `clientSecret` | Yes | Works for both sandbox and production; `clientSecret` encrypted |
| `accountNumber` | Yes | 6-digit UPS shipper number |
| `environment` | Yes | `sandbox` (default) or `production` |
| `useNegotiatedRates` | No | `true`/`false` (default `false`); requests contract pricing |

**Service types (13):** Domestic US: `03` (Ground), `12` (3 Day Select), `02` (2nd Day Air), `59` (2nd Day Air A.M.), `13` (Next Day Air Saver), `01` (Next Day Air), `14` (Next Day Air Early). International: `11` (Standard), `65` (Worldwide Saver), `08` (Worldwide Expedited), `07` (Worldwide Express), `54` (Worldwide Express Plus), `96` (Worldwide Express Freight).

### DHL Express

**Provider Key:** `dhl` | Source: [`DhlShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/DHL/DhlShippingProvider.cs). MyDHL API (`POST /rates`) with HTTP Basic Auth (`apiKey:apiSecret`) and metric packages.

| Key | Required | Notes |
| --- | --- | --- |
| `apiKey` / `apiSecret` | Yes | Both encrypted; MyDHL Basic Auth credentials |
| `accountNumber` | Yes | DHL Express shipper account number |
| `environment` | Yes | `sandbox` (default) or `production` |
| `isCustomsDeclarable` | No | `false` (default) or `true` for dutiable international goods |
| `plannedShippingDaysOffset` | No | `0`, `1` (default), `2`, or `3` days ahead |

**Service types (8):** `P` (Express Worldwide), `U` (Express Worldwide EU), `N` (Express Domestic), `K` (Express 9:00), `T` (Express 12:00), `Y` (Express 12:00 Non-Doc), `D` (Express Worldwide Doc), `W` (Economy Select).

### EasyPost

**Provider Key:** `easypost` | Source: [`EasyPostShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/EasyPost/EasyPostShippingProvider.cs). API v2 (`POST /v2/shipments` single-parcel, `POST /v2/orders` multi-parcel); auto-converts metric to `oz`/`in`; emits deterministic `Carrier:Service` codes (e.g., `dyn:easypost:USPS:Priority`).

| Key | Required | Notes |
| --- | --- | --- |
| `apiKey` | Yes | Encrypted; test (`EZTK*`) or live (`EZAK*`) key |
| `rateType` | No | `rate` (default), `list_rate`, or `retail_rate` |
| `carrierAccountIds` | No | Optional comma-separated carrier account IDs (`ca_*`) |

### Shipmondo

**Provider Key:** `shipmondo` | Source: [`ShipmondoShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Shipmondo/ShipmondoShippingProvider.cs). API v3 (`POST /quotes/list`), HTTP Basic Auth (`apiUser:apiKey`); converts weights to grams; emits `carrierCode:productCode` codes (e.g., `dyn:shipmondo:gls:GLSDK_SD`).

| Key | Required | Notes |
| --- | --- | --- |
| `apiUser` / `apiKey` | Yes | API username / encrypted API key |
| `environment` | Yes | `sandbox` (default) or `production` |
| `carrierCodes` | No | Optional comma-separated filter (e.g., `gls,postnord,dao,bring,dhl`) |
| `includeVat` | No | `false` (default, `price_before_vat` net) or `true` (`price`, sets `RatesIncludeTax = true`) |

---

## Rate Fetching, Caching, Currency & Fallbacks

`DefaultOrderGroupingStrategy` calls `IShippingQuoteService.GetQuotesForWarehouseAsync(GetWarehouseQuotesParameters, ct)` sequentially per warehouse group (because `EFCoreScope` uses `AsyncLocal` ambient state), passing `WarehouseId`, `WarehouseAddress`, `Packages`, `DestinationCountry`/`State`/`Postal`/`City`/`Address`, and `Currency` (`storeCurrencyCode`).

- **Caching:** `ShippingQuoteService` caches quotes **10 minutes** (`shipping-quote:` prefix, `shipping-quotes` tag, keyed by warehouse, destination, currency, and SHA-256 hash of sorted packages). `ShippingProviderManager` invalidates `shipping-quotes` across load-balanced nodes whenever a provider is saved, toggled, or deleted.
- **Currency conversion:** Providers resolve `StoreCurrencyCode` via `IMerchelloStoreSettingsService`; mismatched carrier currencies convert via `IExchangeRateCache` (multiply) and round via `ICurrencyService`.
- **Server-authoritative quoted rates:** Selections pass `dyn:{provider}:{serviceCode}` to `POST /api/merchello/checkout/shipping`; client-supplied `quotedCosts` are ignored. Merchello enforces `Math.Min(liveCost, serverQuotedCost)` from server-recorded `CheckoutSession.QuotedShippingCosts` within the 30-minute fingerprinted window.
- **Error & fallback handling:** Carrier exceptions/errors are logged and omitted so flat-rate options stay selectable. Custom providers returning fallback estimates set `ShippingRateQuote.IsFallbackRate = true` and `FallbackReason`, propagating to `ShippingOptionInfo` and `HasFallbackRates` on group DTOs.
- **Blocking dynamic options per product:** `ProductRoot.AllowExternalCarrierShipping = false` suppresses all dynamic options for the entire shipping group containing that product.

### Troubleshooting Missing Carrier Rates

1. **Check `AllowExternalCarrierShipping`:** Any item with `false` suppresses all dynamic rates for its entire group.
2. **Check both toggles:** Enabled globally (**Merchello > Providers > Shipping**) **and** on the fulfilling warehouse (`WarehouseProviderConfig`) without excluding all returned services.
3. **Check addresses & packages:** Valid origin + destination country and postal/ZIP codes, plus product package weights.
4. **Check quote cache & FX rates:** Remember 10-minute `shipping-quotes` caching; if a carrier returns another currency (e.g., Shipmondo `DKK` on a `EUR` store), verify an active [Exchange Rate Provider](../multi-currency/exchange-rate-providers.md) supports the pair and inspect application logs.

## Custom Dynamic Providers

Extend `ShippingProviderBase` (`IShippingProvider` in [`IShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs)) with `ConfigCapabilities.UsesLiveRates = true`; `ExtensionManager` auto-discovers it. See [Creating Shipping Providers](../extending/creating-shipping-providers.md) for the complete interface contract and walkthrough.

## Next Steps

- [Shipping Overview](shipping-overview.md): architecture, order grouping, package configuration, HS codes, and selection keys
- [Flat Rate Shipping](flat-rate-shipping.md): pairing flat-rate options as a resilient fallback
- [Caching](../caching/caching.md): invalidating the `shipping-quotes` cache tag
- [Creating Shipping Providers](../extending/creating-shipping-providers.md): building a custom carrier integration
