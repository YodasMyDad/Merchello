---
description: Compare and configure live carrier shipping providers (FedEx, UPS, DHL Express, EasyPost, Shipmondo), test sandbox quotes, and troubleshoot missing rates.
---

# Dynamic Shipping Providers

Dynamic shipping providers fetch live rates from carrier APIs at checkout using package weights, dimensions, and full origin/destination addresses. Merchello ships with five built-in dynamic providers (**FedEx**, **UPS**, **DHL Express**, **EasyPost**, and **Shipmondo**) and auto-discovers custom `IShippingProvider` plugins via `ExtensionManager`.

## Choosing a Dynamic Shipping Provider

| Provider | Key | Type | Regional Strengths | Negotiated Rates | Package Units Sent | Sandbox Auth |
|----------|-----|------|--------------------|------------------|--------------------|--------------|
| **[FedEx](#fedex)** | `fedex` | Direct carrier | North America & global express | Yes (account rates) | Metric (`kg`, rounded `cm`) | `environment: sandbox` + test account `740561073` |
| **[UPS](#ups)** | `ups` | Direct carrier | North America, Europe & global | Optional (`useNegotiatedRates`) | Metric (`kg`, rounded `cm`) | `environment: sandbox` (same Client ID/Secret) |
| **[DHL Express](#dhl-express)** | `dhl` | Direct carrier | International & cross-border EU/UK/APAC | Yes (account rates) | Metric (`kg`, `cm`; defaults `10×10×10 cm`) | `environment: sandbox` (MyDHL Basic Auth) |
| **[EasyPost](#easypost)** | `easypost` | Multi-carrier aggregator | US & global (USPS, UPS, FedEx, DHL, 100+ carriers) | Yes (`rate` / `list_rate` / `retail_rate`) | Auto-converts metric to `oz` / `in` | Key prefix (`EZTK*` test vs `EZAK*` live) |
| **[Shipmondo](#shipmondo)** | `shipmondo` | Multi-carrier aggregator | Nordics & Europe (GLS, PostNord, DAO, Bring, DHL) | Yes (carrier agreements) | Auto-converts to `grams` / rounded `cm` | `environment: sandbox` (`sandbox.shipmondo.com`) |

### Flat Rate vs Dynamic Providers

| Aspect | Flat Rate (`UsesLiveRates = false`) | Dynamic (`UsesLiveRates = true`) |
| ------ | ----------------------------------- | -------------------------------- |
| Rate source | Database (`ShippingCost` + tiers + postcode rules) | Live carrier API call |
| Package data | Weight used for tiers (dimensions optional) | Weight and dimensions sent to carrier |
| Credentials | None | Carrier API keys + global provider config |
| Warehouse control | Assigned `ShippingOption` records | `WarehouseProviderConfig` (enablement, exclusions, markup %, transit overrides) |

!!! important "Never attach fixed costs to a dynamic provider key"
    Dynamic providers (`ConfigCapabilities.UsesLiveRates = true`) must not rely on fixed-cost entries in the database. For a fixed-price carrier-named option (e.g., `"FedEx Ground $8.99"`), create it with `ProviderKey = "flat-rate"`.

## Step-by-Step Setup & Sandbox Testing

Dynamic carriers require a **two-step setup** (global credentials + per-warehouse enablement):

1. **Step 1: Configure global credentials (`Merchello > Providers > Shipping`)**
   - Click the **Setup Instructions** (`?`) button on your chosen carrier for portal steps.
   - Click **Configure**, enter your **sandbox** credentials (keep `environment = sandbox`, or use an `EZTK*` key for EasyPost), and save.
   - Toggle the provider **Enabled** globally.
2. **Step 2: Enable on each fulfilling warehouse (`WarehouseProviderConfig`)**
   - Open **Merchello > Shipping** (in **Simple Mode**) or **Merchello > Warehouses > [Warehouse]** (in **Advanced Mode**).
   - Confirm the warehouse has a complete **origin address** (especially **country** and **postal/ZIP code**; carriers reject quotes without them).
   - Enable the carrier under the warehouse's carrier settings and optionally configure **service exclusions** (e.g., hide overnight options), a **percentage markup** (e.g., `+10%` to cover packaging/handling), or **transit-day overrides**.
3. **Set product weights and dimensions:** Configure at least one package weight (and dimensions for accurate dimensional weight) on each shippable product. See [Package Configuration](package-configuration.md).
4. **Verify with the backoffice Test modal:** Return to **Merchello > Providers > Shipping**, click **Test** on the carrier card, and submit a sample origin/destination quote. Verify that services and rates return cleanly before testing checkout.
5. **Switch to production:** Update `environment` to `production` (or switch EasyPost to an `EZAK*` key), replace any sandbox account numbers (such as FedEx's `740561073`) with your live shipper account, and re-run **Test**.

---

## Built-in Dynamic Providers

### FedEx

**Provider Key:** `fedex` | **Source:** [`FedExShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/FedEx/FedExShippingProvider.cs)

**Configuration fields (`Constants.ShippingProviders.ConfigKeys`):**

| Key | Label | Required | Notes |
| --- | ----- | -------- | ----- |
| `clientId` | API Key (Client ID) | Yes | From [FedEx Developer Portal](https://developer.fedex.com) |
| `clientSecret` | Secret Key | Yes | Sensitive (encrypted) |
| `accountNumber` | Account Number | Yes | Sandbox test account: `740561073` (test meter: `118794267`) |
| `environment` | Environment | Yes | `sandbox` (default) or `production` |
| `grantType` | OAuth Grant Type | No | `client_credentials` (default), `csp_credentials`, or `client_pc_credentials` (auto-defaults to `csp_credentials` if child keys are set) |
| `childKey` / `childSecret` | Child Key / Secret | No | Optional for CSP / parent-child OAuth flows |

**Supported service types (8):** `FEDEX_GROUND` (FedEx Ground), `FEDEX_2_DAY` (FedEx 2Day), `FEDEX_2_DAY_AM` (FedEx 2Day A.M.), `STANDARD_OVERNIGHT` (FedEx Standard Overnight), `PRIORITY_OVERNIGHT` (FedEx Priority Overnight), `FIRST_OVERNIGHT` (FedEx First Overnight), `INTERNATIONAL_ECONOMY` (FedEx International Economy), `INTERNATIONAL_PRIORITY` (FedEx International Priority).

!!! note "FedEx sandbox trap"
    Never enter your real production FedEx account number while `environment` is set to `sandbox`; FedEx will reject the request. Pair your sandbox API Key/Secret with FedEx's official test account `740561073`.

### UPS

**Provider Key:** `ups` | **Source:** [`UpsShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/UPS/UpsShippingProvider.cs)

**Configuration fields (`Constants.ShippingProviders.ConfigKeys`):**

| Key | Label | Required | Notes |
| --- | ----- | -------- | ----- |
| `clientId` | Client ID | Yes | Works for both sandbox and production |
| `clientSecret` | Client Secret | Yes | Sensitive (encrypted) |
| `accountNumber` | Account Number | Yes | 6-digit UPS shipper number |
| `environment` | Environment | Yes | `sandbox` (default) or `production` |
| `useNegotiatedRates` | Use Negotiated Rates | No | `true`/`false` (default `false`); requests contract pricing |

**Supported service types (13):**

- **Domestic US:** `03` (UPS Ground), `12` (UPS 3 Day Select), `02` (UPS 2nd Day Air), `59` (UPS 2nd Day Air A.M.), `13` (UPS Next Day Air Saver), `01` (UPS Next Day Air), `14` (UPS Next Day Air Early)
- **International:** `11` (UPS Standard), `65` (UPS Worldwide Saver), `08` (UPS Worldwide Expedited), `07` (UPS Worldwide Express), `54` (UPS Worldwide Express Plus), `96` (UPS Worldwide Express Freight)

### DHL Express

**Provider Key:** `dhl` | **Source:** [`DhlShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/DHL/DhlShippingProvider.cs)

Uses the MyDHL API (`POST /rates`) with HTTP Basic Auth (`apiKey:apiSecret`) and metric package dimensions/weights.

| Key | Label | Required | Notes |
| --- | ----- | -------- | ----- |
| `apiKey` | API Key | Yes | Sensitive (encrypted); MyDHL API Basic Auth username |
| `apiSecret` | API Secret | Yes | Sensitive (encrypted) |
| `accountNumber` | Account Number | Yes | DHL Express shipper account number |
| `environment` | Environment | Yes | `sandbox` (default) or `production` |
| `isCustomsDeclarable` | Customs Declarable | No | `false` (default) or `true` for dutiable international goods |
| `plannedShippingDaysOffset` | Planned Shipping Days Offset | No | `0`, `1` (default), `2`, or `3` days ahead |

**Supported service types (8):** `P` (Express Worldwide), `U` (Express Worldwide EU), `N` (Express Domestic), `K` (Express 9:00), `T` (Express 12:00), `Y` (Express 12:00 Non-Doc), `D` (Express Worldwide Doc), `W` (Economy Select).

### EasyPost

**Provider Key:** `easypost` | **Source:** [`EasyPostShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/EasyPost/EasyPostShippingProvider.cs)

Multi-carrier aggregator using the EasyPost API v2 (`POST /v2/shipments` for single-parcel quotes and `POST /v2/orders` for multi-parcel combined quotes). Converts metric packages to ounces/inches automatically and returns deterministic `Carrier:Service` service codes (e.g., `dyn:easypost:USPS:Priority`).

| Key | Label | Required | Notes |
| --- | ----- | -------- | ----- |
| `apiKey` | API Key | Yes | Sensitive (encrypted); EasyPost test (`EZTK*`) or live (`EZAK*`) key |
| `rateType` | Rate Tier | No | `rate` (default), `list_rate`, or `retail_rate` |
| `carrierAccountIds` | Carrier Account IDs | No | Optional comma-separated EasyPost carrier account IDs (`ca_*`) |

### Shipmondo

**Provider Key:** `shipmondo` | **Source:** [`ShipmondoShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Shipmondo/ShipmondoShippingProvider.cs)

Nordic/European multi-carrier aggregator using Shipmondo API v3 (`POST /quotes/list`) with HTTP Basic Auth (`apiUser:apiKey`). Converts weights to grams and returns deterministic `carrierCode:productCode` service codes (e.g., `dyn:shipmondo:gls:GLSDK_SD`).

| Key | Label | Required | Notes |
| --- | ----- | -------- | ----- |
| `apiUser` | API User | Yes | Shipmondo API username |
| `apiKey` | API Key | Yes | Sensitive (encrypted) |
| `environment` | Environment | Yes | `sandbox` (default) or `production` |
| `carrierCodes` | Carrier Codes Filter | No | Optional comma-separated filter (e.g., `gls,postnord,dao,bring,dhl`) |
| `includeVat` | Use VAT-Inclusive Prices | No | `false` (default, uses `price_before_vat` net rates) or `true` (uses `price` and sets `RatesIncludeTax = true`) |

---

## Rate Fetching, Caching & Currency

During order grouping, `DefaultOrderGroupingStrategy` calls `IShippingQuoteService.GetQuotesForWarehouseAsync()` for each warehouse group (sequentially across groups because `EFCoreScope` uses `AsyncLocal` ambient state):

```csharp
var quotes = await shippingQuoteService.GetQuotesForWarehouseAsync(
    new GetWarehouseQuotesParameters
    {
        WarehouseId = warehouseId,
        WarehouseAddress = warehouse.Address,
        Packages = packages,
        DestinationCountry = shippingAddress.CountryCode!,
        DestinationState = shippingAddress.CountyState?.RegionCode,
        DestinationPostal = shippingAddress.PostalCode,
        DestinationCity = shippingAddress.TownCity,
        DestinationAddress = shippingAddress,
        Currency = storeCurrencyCode
    },
    cancellationToken);
```

- **Quote caching:** `ShippingQuoteService` caches quotes for **10 minutes** using cache key prefix `shipping-quote:` and tag `shipping-quotes` (keyed by warehouse, destination, currency, and a SHA-256 hash of sorted packages). `ShippingProviderManager` automatically invalidates `shipping-quotes` (including across load-balanced nodes) whenever a provider is saved, toggled, or deleted.
- **Currency conversion:** Dynamic shipping providers resolve your store's base currency (`StoreCurrencyCode`) from DB-backed Backoffice Store Settings (`IMerchelloStoreSettingsService`). If a carrier returns rates in a different currency from the requested currency, the provider looks up the rate via `IExchangeRateCache`, multiplies, and rounds with `ICurrencyService`.
- **Server-authoritative quoted rate preservation:** Dynamic selections use the key format `dyn:{provider}:{serviceCode}` in `POST /api/merchello/checkout/shipping` (`selections: { "group-guid": "dyn:fedex:FEDEX_GROUND" }`). Client-supplied prices/`quotedCosts` are ignored for security. Merchello preserves server-recorded `CheckoutSession.QuotedShippingCosts` (`Math.Min(liveCost, serverQuotedCost)` within the 30-minute fingerprinted window) so shoppers never pay more than quoted.

### Error & Fallback Handling

- If a dynamic provider throws or returns API errors, `ShippingQuoteService` / `DefaultOrderGroupingStrategy` logs the error and omits failed carrier options so flat-rate options remain selectable.
- Custom providers that return fallback estimates instead of failing can set `ShippingRateQuote.IsFallbackRate = true` and `FallbackReason`; these propagate onto `ShippingOptionInfo` and set `HasFallbackRates` on checkout shipping group DTOs.

### Blocking Dynamic Options per Product

Set `ProductRoot.AllowExternalCarrierShipping = false` to suppress all dynamic carrier options for any shipping group containing that product (flat-rate options only). `DefaultOrderGroupingStrategy` enforces this automatically; custom strategies must enforce it too.

## Troubleshooting Missing Carrier Rates

If live carrier quotes don't appear at checkout, walk through this checklist:

1. **Check `AllowExternalCarrierShipping`:** If *any* product in the shipping group has `AllowExternalCarrierShipping = false`, **all** dynamic carrier rates are suppressed for that entire group.
2. **Check both enablement toggles:** The provider must be enabled globally in **Merchello > Providers > Shipping** **and** enabled on the fulfilling warehouse (`WarehouseProviderConfig`) without excluding all returned services.
3. **Check addresses & packages:** Confirm both the warehouse origin address and customer destination address include a valid country and postal/ZIP code, and that shippable products have package weights configured.
4. **Quote caching & invalidation:** Quotes are cached under prefix `shipping-quote:` (tag `shipping-quotes`) for 10 minutes. Saving, enabling/disabling, or deleting a shipping provider automatically invalidates cached quotes across single- and multi-node deployments.
5. **Check currency exchange rates & logs:** If the carrier returns rates in a currency different from your store currency (for example, Shipmondo returning `DKK` on a `EUR` store), verify an active [Exchange Rate Provider](../multi-currency/exchange-rate-providers.md) has a rate for that pair, and inspect application logs for carrier API error details.

## IShippingProvider Reference

Full contract: [`IShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs).

| Group | Members | Purpose |
| ----- | ------- | ------- |
| Core (abstract) | `Metadata`, `IsAvailableFor(request)`, `GetRatesAsync(request, ct)` | Provider capabilities, fast pre-check, live rate fetch |
| Configuration | `GetConfigurationFieldsAsync(ct)`, `GetMethodConfigFieldsAsync(ct)`, `GetSupportedServiceTypesAsync(ct)`, `ConfigureAsync(config, ct)` | Global/method backoffice UI fields, service catalog, settings binding |
| Filtered & warehouse rates | `GetRatesForServicesAsync(request, serviceTypes, options, ct)`, `GetRatesForAllServicesAsync(request, warehouseConfig, ct)`, `GetAvailableServicesAsync(originCountry, originPostal, destCountry, destPostal, ct)` | Service filtering, per-warehouse markup/exclusions, route discovery |
| Delivery dates | `GetAvailableDeliveryDatesAsync(...)`, `CalculateDeliveryDateSurchargeAsync(...)`, `ValidateDeliveryDateAsync(...)` | Optional customer delivery-date selection and surcharges |

## Building a Custom Dynamic Provider

Extend `ShippingProviderBase` and set `ConfigCapabilities.UsesLiveRates = true`; `ExtensionManager` discovers it automatically and exposes it under **Merchello > Providers > Shipping**. See [Creating Shipping Providers](../extending/creating-shipping-providers.md) for the complete walkthrough.

## Next Steps

- [Shipping Overview](shipping-overview.md): flat-rate vs dynamic architecture and selection keys
- [Package Configuration](package-configuration.md): configuring box weights, dimensions, and HS codes
- [Flat Rate Shipping](flat-rate-shipping.md): pairing flat-rate options as a resilient fallback
- [Caching](../caching/caching.md): invalidating the `shipping-quotes` cache tag
- [Creating Shipping Providers](../extending/creating-shipping-providers.md): building a custom carrier integration
