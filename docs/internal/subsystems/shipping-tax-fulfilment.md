# Shipping, Tax, Exchange Rates & Fulfilment (Internal Reference)

Code-verified engineering reference for `Merchello.Core/{Shipping,Tax,ExchangeRates,Fulfilment,Checkout/Strategies}`.
Related docs: [architecture.md](../architecture.md) · [services-and-apis.md](../services-and-apis.md) · [events-jobs-caching.md](../events-jobs-caching.md) · Public guides: [shipping](../../documentation/shipping/shipping-overview.md), [tax](../../documentation/tax/tax-overview.md), [exchange rates](../../documentation/multi-currency/exchange-rate-providers.md), [fulfilment](../../documentation/fulfilment/fulfilment-overview.md).

## Shared Provider Storage & Security Matrix

All four subsystems (plus Payments and Address Lookup) persist provider configs in the TPH table `merchelloProviderConfigurations` (`src/Merchello.Core/Shared/Providers/ProviderConfigurationDbMapping.cs`, unique index on `(ProviderType, ProviderKey)`), share `ProviderConfigurationField` (`ConfigurationFieldType`: `Text`, `Password`, `Textarea`, `Checkbox`, `Select`, `Url`, `Number`, `Currency`, `Percentage`, `TaxGroupMapping`), encrypt `SettingsJson` at rest via `IProviderSettingsProtector` (`dp::v1::`), mask sensitive fields via `ProviderSettingsMaskingHelper`, and are discovered via `ExtensionManager` in `Startup.DiscoverProviderAssemblies()`.

| Subsystem | Discriminator (`ProviderType`) | Model (`ProviderConfiguration`) | Activation | At-Rest Encryption (`SettingsJson`) | Backoffice API Masking |
| --- | --- | --- | --- | --- | --- |
| Shipping | `"shipping"` | `ShippingProviderConfiguration` | Multi-enable | Encrypted (`IProviderSettingsProtector`, `dp::v1::`) | `********` + retain on blank/masked PUT |
| Tax | `"tax"` | `TaxProviderSetting` | Single-active (`manual` default) | Encrypted (`IProviderSettingsProtector`, `dp::v1::`) | `********` + retain on blank/masked PUT |
| Exchange Rates | `"exchange-rate"` | `ExchangeRateProviderSetting` (+ `LastRatesJson`, `LastFetchedAt`) | Single-active (`frankfurter` default) | Encrypted (`IProviderSettingsProtector`, `dp::v1::`) | `********` + retain on blank/masked PUT |
| Fulfilment | `"fulfilment"` | `FulfilmentProviderConfiguration` (+ `InventorySyncMode`) | Multi-enable | Encrypted (`IProviderSettingsProtector`, `dp::v1::`) | `********` + retain on blank/masked PUT |

---

## 1. Shipping Providers & Order Grouping

### Built-In Providers & Contracts

- **Built-in keys:** `flat-rate` (`FlatRateShippingProvider`), `fedex` (`FedExShippingProvider`), `ups` (`UpsShippingProvider`), `dhl` (`DhlShippingProvider`), `easypost` (`EasyPostShippingProvider`), `shipmondo` (`ShipmondoShippingProvider`). Avalara, Stripe Tax, and TaxJar are tax-only providers.
- **Contract:** `IShippingProvider` / `ShippingProviderBase` (`src/Merchello.Core/Shipping/Providers/`). `ShippingProviderMetadata.RatesIncludeTax` defaults to `false` (net carrier rates; when `true`, shipping tax is not added).
- **Error isolation:** Providers should return `ShippingRateQuote` with `Errors` populated instead of throwing for carrier/business errors; `ShippingQuoteService` catches per-provider exceptions so one failure cannot break checkout.

### Dual Quote Paths (`IShippingQuoteService`)

Both paths cache in `ICacheService` for **10 minutes** under tag `Constants.CacheTags.ShippingQuotes` (`"shipping-quotes"`). `ShippingQuoteService` resolves `StoreCurrencyCode` from DB-backed `IMerchelloStoreSettingsService` at runtime, and `ShippingProviderManager` automatically invalidates `Constants.CacheTags.ShippingQuotes` via `ICacheService.RemoveByTagAsync` on provider save, delete, toggle, or reorder (distributed-safe via `MerchelloCacheRefresher.ResolvePrefixForTag`):

1. **Basket-level (`GetQuotesAsync`):** Key `shipping-quote:{basketId}:{dest}:{storeCurrency}:{sha256(products|addons)[..16]}`.
   - `UsesLiveRates == true` with `ShippingOption.ServiceType` configured -> calls `GetRatesForServicesAsync(request, serviceTypes, providerOptions)`.
   - Otherwise (e.g., `flat-rate`) -> calls `GetRatesAsync(request)` then `ApplyWarehouseConfigToQuoteAsync` (maps `ExtendedProperties["ShippingOptionId"]` -> warehouse config for exclusions/markup).
2. **Warehouse/group-level (`GetQuotesForWarehouseAsync`):** Used by `DefaultOrderGroupingStrategy`. Key `shipping-quote:wh:{warehouseId}:{dest}:{currency}:{sha256(packages)[..16]}`.
   - Runs **only** for enabled providers with `ConfigCapabilities.UsesLiveRates == true` -> calls `GetRatesForAllServicesAsync(request, warehouseConfig)`.
   - **Opt-out per warehouse:** If a warehouse has no `WarehouseProviderConfig` entry for an enabled dynamic provider, `ShippingQuoteService` synthesizes an in-memory default (`IsEnabled = true`, `DefaultMarkupPercent = 0`). To suppress a dynamic carrier at a warehouse, persist a config with `IsEnabled = false`.

### Flat-Rate Pricing, Postcodes & Eligibility

- **Storage (`merchelloShippingOptions`):** `ShippingCostsJson`, `ShippingWeightTiersJson`, `ExcludedRegionsJson`, and `PostcodeRulesJson` are JSON columns on `ShippingOption` (no separate child tables).
- **`ShippingCostResolver` (single source of truth):**
  - `GetTotalShippingCost`: returns `null` if `IsDestinationExcluded(country, region)`; for `flat-rate` (or blank `ProviderKey`), null `FixedCost` defaults to `0m`.
  - Base cost priority: exact `Country+Region` -> `Country` (empty region) -> universal `"*"` -> `FixedCost` fallback.
  - Weight tier surcharge: `MinWeightKg` inclusive, `MaxWeightKg` exclusive; location priority State (`3`) > Country (`2`) > Universal `"*"` (`1`).
- **`PostcodeMatcher`:** Normalizes postcodes to uppercase without spaces/hyphens (except `NumericRange`, which preserves hyphens to parse leading ZIP digits on `90210-1234`). Specificity: `Exact` (`100`) > `OutcodeRange`/`NumericRange` (`50`) > `Prefix` (`10 + pattern.Length`). At equal specificity, `Block` (`0`) beats `Surcharge` (`10`).
- **`FlatRateShippingProvider`:** Intersects `CanShipToDestination` options across all shippable items; evaluates postcode rules first (skipping blocked options), sums `DestinationCost + weightSurcharge + postcodeSurcharge`, converts `StoreCurrencyCode -> request.CurrencyCode` via `IExchangeRateCache` + `ICurrencyService.Round`, emits `ServiceCode = "flat-{option.Id}"` and `ExtendedProperties["ShippingOptionId"]`.
- **`ShippingOptionEligibilityService`:** Enforces `IsEnabled`, provider enablement (`flat-rate` always allowed), `IsDestinationExcluded`, `Warehouse.CanServeRegion`, and non-null cost for non-live-rate options.

### Dynamic Carriers (`FedEx`, `UPS`, `DHL`, `EasyPost`, `Shipmondo`) & `WarehouseProviderConfig`

- **Shared live-rate behavior:** All 5 built-in dynamic shipping providers (`FedEx`, `UPS`, `DHL`, `EasyPost`, `Shipmondo`), as well as `FlatRateShippingProvider`, inject `IMerchelloStoreSettingsService?` and resolve fallback `StoreCurrencyCode` from runtime DB store settings (`IOptions<MerchelloSettings>` fallback). `IsAvailableFor` rejects `IsEstimateMode == true`, unconfigured clients, or zero shippable weight/packages. Fallback single package weight is `0.5 kg`; dimensions rounded up (`Math.Ceiling`, cm). Carrier rates are converted to request currency via `IExchangeRateCache` + `ICurrencyService.Round` (falling back to carrier currency + quote error if rate missing). `GetRatesForServicesAsync` applies per-method `markup` from `ShippingOption.ProviderSettings`, overrides `ServiceName` with `ShippingOption.Name`, and writes both `"ShippingOptionId"` and `"shippingOptionId"` in `ExtendedProperties` alongside carrier `"trackingUrlTemplate"`.
- **`FedExShippingProvider` (`FedExApiClient`):**
  - OAuth2 `POST /oauth/token` (form-encoded; `grantType`: `client_credentials` default, `csp_credentials`, `client_pc_credentials`; optional `childKey`/`childSecret` auto-selects `csp_credentials` if `grantType` unset; 5-min token buffer under `SemaphoreSlim`).
  - Rates `POST /rate/v1/rates/quotes` (`apis-sandbox.fedex.com` / `api.fedex.com`), gzip/deflate decompression enabled, `returnTransitTimes = true` on `FedExRateRequest`, prefers `RateType == "ACCOUNT"` over `LIST`.
  - Config keys (`Constants.ShippingProviders.ConfigKeys`): `clientId`, `clientSecret`, `accountNumber`, `environment` (`sandbox`/`production`), `grantType`, `childKey`, `childSecret`; method keys: `name`, `markup`. 8 canonical service types (`FEDEX_GROUND`, `FEDEX_2_DAY`, `FEDEX_2_DAY_AM`, `STANDARD_OVERNIGHT`, `PRIORITY_OVERNIGHT`, `FIRST_OVERNIGHT`, `INTERNATIONAL_ECONOMY`, `INTERNATIONAL_PRIORITY`).
- **`UpsShippingProvider` (`UpsApiClient`):**
  - OAuth2 `POST /security/v1/oauth/token` using HTTP Basic auth (`base64(clientId:clientSecret)`) + `grant_type=client_credentials` (5-min buffer).
  - Rates `POST /api/rating/v2409/Shop` (`wwwcie.ups.com` / `onlinetools.ups.com`), PascalCase JSON, headers `transId` + `transactionSrc: Merchello`, `PackageBillType = "03"` for `TimeInTransit`, prefers `NegotiatedRateCharges` when `useNegotiatedRates = "true"` (`NegotiatedRatesIndicator = "Y"`).
  - Config keys: `clientId`, `clientSecret`, `accountNumber`, `environment`, `useNegotiatedRates`; method keys: `name`, `markup`. 13 canonical service codes (`14, 01, 13, 59, 02, 12, 03, 07, 54, 08, 65, 11, 96`).
- **`DhlShippingProvider` (`DhlApiClient`, key `"dhl"`):** MyDHL Express API `POST /rates` (`express.api.dhl.com/mydhlapi` & `/test`), HTTP Basic Auth (`apiKey:apiSecret`, both `ConfigurationFieldType.Password` with `IsSensitive = true`, encrypted at rest and masked in backoffice), `accountNumber`, metric kg/cm packages (`10x10x10` cm fallback if dimensions omitted), 8 canonical service types (`P, U, N, K, T, Y, D, W`).
- **`EasyPostShippingProvider` (`EasyPostApiClient`, key `"easypost"`):** EasyPost API v2 (`api.easypost.com/v2`), HTTP Basic Auth (`apiKey:`), routes single-parcel to `POST /v2/shipments` and multi-parcel to `POST /v2/orders`, converts metric kg/cm → oz/in, deterministic `Carrier:Service` service codes (`dyn:easypost:USPS:Priority`).
- **`ShipmondoShippingProvider` (`ShipmondoApiClient`, key `"shipmondo"`):** Shipmondo API v3 `POST /quotes/list` (`app.shipmondo.com` / `sandbox.shipmondo.com`), HTTP Basic Auth (`apiUser:apiKey`), converts weight to grams and cm ints, filters optional `carrierCodes`, uses `price_before_vat` by default (`includeVat = false`, `Metadata.RatesIncludeTax = false`) or VAT-inclusive `price` when `includeVat = true` (`Metadata.RatesIncludeTax = true`), deterministic `carrierCode:productCode` service codes.
- **`WarehouseProviderConfig` (`[NotMapped]`):** Persisted in `merchelloWarehouses.ProviderConfigsJson` via `IWarehouseProviderConfigService`. Holds `IsEnabled`, `DefaultMarkupPercent`, `ServiceMarkupsJson`, `ExcludedServiceTypesJson`, `DefaultDaysFromOverride`, `DefaultDaysToOverride`. Both `ServiceMarkups` and `IsServiceExcluded` lookups use `StringComparer.OrdinalIgnoreCase`.

### Selection Keys, Packages, Delivery Dates & Order Grouping

- **`SelectionKeyExtensions`:** `so:{guid}` (flat-rate), `dyn:{provider}:{serviceCode}` (everything after first `:` preserved as `serviceCode`), legacy plain GUID (parsed as flat-rate). Persisted in checkout session `SelectedShippingOptions` and `QuotedShippingCosts`.
- **Package assembly:** `Product.PackageConfigurations` overrides `ProductRoot.DefaultPackageConfigurations`. Add-on `ExtendedData["WeightKg"]` is merged into the **first physical package per unit** (`ShippingQuoteService` & `DefaultOrderGroupingStrategy`) so carrier requests reflect real box counts.
- **Delivery dates:** `ShippingOption` fields `AllowsDeliveryDateSelection`, `MinDeliveryDays`, `MaxDeliveryDays`, `AllowedDaysOfWeek` (`0=Sun..6=Sat`), `IsDeliveryDateGuaranteed`, `NextDayCutOffTime` (in `FlatRateShippingProvider`, UTC `TimeOfDay < cutOff` -> `+1d`, else `+2d`). Checkout stores `SelectedDeliveryDates` -> `Order.RequestedDeliveryDate` (`deliveryDateSurcharge` is currently `0m` in `InvoiceService`). `IShippingProvider` date methods (`GetAvailableDeliveryDatesAsync`, `CalculateDeliveryDateSurchargeAsync`, `ValidateDeliveryDateAsync`) are optional hooks with no-op defaults (`[]`, `0m`, `true`).
- **Order Grouping (`OrderGroupingStrategyResolver` / `DefaultOrderGroupingStrategy`):**
  - Config `Merchello:OrderGroupingStrategy` matches `Metadata.Key` or CLR FullName/AQN; defaults to `"default-warehouse"`.
  - `DefaultOrderGroupingStrategy` skips `IsDigitalProduct`, selects/proportionally splits warehouses via `IWarehouseService.SelectWarehouseForProduct` (preserving per-unit `Amount` on split quantities), computes deterministic `GroupId` from `"{warehouseId}|{sortedOptionIds}"`, recomputes flat-rate weight tiers per group, and fetches dynamic quotes **sequentially** (required because Umbraco `EFCoreScope` uses `AsyncLocal` state). `ProductRoot.AllowExternalCarrierShipping == false` on any item in a group suppresses all dynamic options for that group.
  - `OrderGroupingModifyingNotification` and `OrderGroupingNotification` are published once per grouping pass by `ShippingService.GetShippingOptionsForBasket` (not duplicated inside `DefaultOrderGroupingStrategy`).
- **Shipping -> Fulfilment speed-tier bridge:**
  1. `DefaultOrderGroupingStrategy` sets dynamic option `DaysFrom = DefaultDaysFromOverride ?? Ceil(TransitTime.TotalDays)`, `DaysTo = DefaultDaysToOverride ?? Ceil(TransitTime.TotalDays) + 1`, `IsNextDay = DaysFrom == 1`.
  2. `InvoiceService.InferServiceCategory(option)` sets `Order.ShippingServiceCategory`: `IsNextDay` or `DaysFrom <= 1` -> `Overnight`; `<= 3` -> `Express`; `<= 7` -> `Standard`; `> 7` -> `Economy`; `DaysFrom <= 0` -> `null`.
  3. `FulfilmentService.ResolveShippingServiceCode(order, settingsJson)` resolves: `ServiceCategoryMapping_{Category}` -> `DefaultShippingMethod` -> raw `Order.ShippingServiceCode`.
- **Routes:** Checkout `GET /api/merchello/checkout/shipping-groups`, `POST /api/merchello/checkout/shipping`; Backoffice `/umbraco/api/v1/shipping-providers/*` (`/available`, `/available-for-warehouse`, `/{key}/fields`, `/{providerKey}/method-config`, `/{id}/toggle`, `/reorder`, `/{id}/test`) and `/umbraco/api/v1/shipping-options/*` (+ `/costs`, `/weight-tiers`, `/postcode-rules`).

---

## 2. Tax Providers & Orchestration

### Orchestration Pipeline (`ITaxOrchestrationService`)

Callers (`CheckoutService.CalculateBasketAsync`, `InvoiceService`, `InvoiceEditService`) build `TaxableLineItem` inputs from `Product`, `Custom`, and `Addon` lines only (never discount lines) and call `TaxOrchestrationService.CalculateAsync`:

```text
Active provider == "manual" (or null) ──▶ Centralized calculation (no external call)
External provider + blank CountryCode ──▶ Centralized fallback (AllowEstimate=true => IsEstimated+"ShippingAddressMissing";
                                          AllowEstimate=false => centralized warning, NOT fail-closed)
External provider + CountryCode       ──▶ provider.CalculateOrderTaxAsync(IsEstimate = AllowEstimate)
  ├─ Success                          ──▶ Apply LineResults (match LineItemId, else FIFO queue by Sku) + authoritative TotalTax
  └─ Exception or Success == false    ──▶ AllowEstimate=true  (checkout)    => Centralized estimate ("ProviderUnavailable")
                                          AllowEstimate=false (invoice/edit) => Fail closed (TaxOrchestrationResult.Failure)
```

### Shipping Tax Modes & Centralized Math (`ITaxCalculationService`)

Query `ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)` -> `ShippingTaxConfigurationResult`:
- `NotTaxed` (`Rate = 0m`) · `FixedRate` (`Rate = %`) · `Proportional` (`Rate = null`) · `ProviderCalculated` (`Rate = null`, `TaxProviderBase` default).
- **Proportional VAT formula:**
  - `TaxCalculationService.CalculateOrderTax` (when `ShippingTaxRate == null`): `weightedRate = Sum(ItemTotal * TaxRate) / Sum(ItemTotal)` using **pre-discount** item totals/rates so discounts do not distort shipping tax rate (EU/UK VAT compliant).
  - `TaxCalculationService.CalculateProportionalShippingTax(shippingAmount, lineItemTax, taxableSubtotal, currencyCode)`: `Round(shippingAmount * (lineItemTax / taxableSubtotal))` (used by `ManualTaxProvider.CalculateOrderTaxAsync`).

### Built-In Providers, Security & Routes

- **`ManualTaxProvider` (`manual`):** Line rates via `ITaxService.GetApplicableRateAsync`. Shipping tax precedence:
  1. Regional `ShippingTaxOverride` (`ShippingTaxGroupId == null` -> `NotTaxed`, else `FixedRate` from override group).
  2. Config `isShippingTaxable` (`false` default) -> `NotTaxed`.
  3. Config `shippingTaxGroupId` (GUID) -> `FixedRate` from that group.
  4. Otherwise -> `Proportional`.
- **`AvalaraTaxProvider` (`avalara`, NuGet `Avalara.AvaTax` `26.11.1`):**
  - Config keys: `accountId` (required numeric `int`; validated with `400 BadRequest` in `TaxProvidersApiController.SaveProviderSettings`; invalid stored values record a configuration error in `ConfigureAsync` without throwing so backoffice never locks out), `licenseKey` (sensitive), `companyCode` (`DEFAULT`), `environment` (`sandbox`/`production`), `enableLogging` (writes `Path.GetTempPath()/avalara-merchello.log`), `taxGroupMappings` (JSON `taxGroupId -> code`), `shippingTaxCode` (default `FR020100`).
  - Document type: `SalesOrder` (`IsEstimate = true`) vs `SalesInvoice` (`IsEstimate = false`). Uses `CreateOrAdjustTransactionAsync` (`AdjustmentReason.NotAdjusted`) when `!IsEstimate && !string.IsNullOrWhiteSpace(ReferenceNumber)` for idempotent authoritative retries; otherwise `CreateTransactionAsync`. Only `shipTo` is sent (origin relies on Avalara company config); `customerCode` uses `CustomerId ?? CustomerEmail ?? "GUEST"`, `TaxExemptionNumber` maps to `exemptionNo`, and `IsTaxExempt == true` short-circuits both built-in providers to `TaxCalculationResult.ZeroTax`.
  - Tax code precedence: `GetTaxCodeForTaxGroup(TaxGroupId)` -> `item.TaxCode` -> `P0000000`; `IsTaxable == false` forces `NT`. Shipping sent as line `"SHIPPING"`.
  - Accepts statuses `Saved`, `Posted`, `Committed`, `PendingApproval`, `Temporary`; correlates lines by sequential `lineNumber` (`"1"`, `"2"`, ...); inherits `ProviderCalculated` shipping tax mode.
- **`StripeTaxProvider` (`stripe-tax`, bundled `Stripe.net` `52.4.2`):**
  - Config keys: `apiKey` (sensitive), `taxGroupMappings` (`TaxGroupMapping`, placeholder `txcd_99999999`), `defaultTaxCode` (`txcd_99999999`), `shippingTaxCode` (`txcd_92010001`), `enableLogging`. Always sends `tax_behavior = "exclusive"` (matching Merchello's tax-exclusive subtotal/total math) and returns `tax_amount_exclusive`.
  - Uses `Stripe.Tax.SettingsService.GetAsync` for `ValidateConfigurationAsync()` and `Stripe.Tax.CalculationService.CreateAsync` (`Expand = ["line_items"]`) for `CalculateOrderTaxAsync()`, creating a per-request `StripeClient` from `IHttpClientFactory` (`"StripeTax"`), correlating by sequential `Reference` index and handling Stripe currency minor-unit rules (including zero-decimal, 3-decimal rounded to 10, `UGX`/`ISK`).
- **`TaxJarTaxProvider` (`taxjar`, REST API v2 via `"TaxJar"` `HttpClient`):**
  - Config keys: `apiToken` (sensitive), `environment` (`sandbox`/`production`), origin fields (`fromCountry`; default value & placeholder resolved dynamically from runtime DB `DefaultShippingCountry` via `IMerchelloStoreSettingsService?`, fallback `"US"`, `fromState`, `fromZip`, `fromCity`, `fromStreet`), `taxGroupMappings` (`TaxGroupMapping`, placeholder `20010`), `defaultTaxCode`, `enableLogging`.
  - Uses `GET /v2/categories` (`x-api-version: 2022-01-24`) for validation and `POST /v2/taxes` for calculation, excluding non-taxable items from the taxable payload, converting `combined_tax_rate` fractions to 0–100 percentages, and reconciling `TotalTax` to `tax.amount_to_collect`.
- **Secret protection:** `DataProtectionProviderSettingsProtector` (`src/Merchello/Tax/Services/`, Data Protection purpose `["Merchello", "TaxProviders", "SettingsJson"]`, prefix `"dp::v1::"`, `PassthroughProviderSettingsProtector` in Core/tests) is the shared `IProviderSettingsProtector` encrypting all provider `SettingsJson` rows, `WebhookSubscription` secrets (`Secret`, `AuthHeaderValue`, `Headers`), and UCP `SigningKey` PKCS#8 PEM private keys. Provider API controllers mask `IsSensitive` fields as `"********"` and preserve existing secrets on empty or masked (`********`, 8x `\u2022`, or mojibake) updates.
- **Routes (`/umbraco/api/v1/`):** `GET /tax-providers`, `GET /tax-providers/active`, `GET /tax-providers/{alias}/fields`, `PUT /tax-providers/{alias}/activate`, `PUT /tax-providers/{alias}/settings`, `POST /tax-providers/{alias}/test`; CRUD `/shipping-tax-overrides` (`ShippingTaxApiController`).

---

## 3. Exchange Rate Providers & Caching

- **Contract (`IExchangeRateProvider` / `IExchangeRateProviderManager`):** Single-active (radio) model defaulting to `"frankfurter"`. Uses shared `ProviderConfigurationField` (not a subsystem-specific field class).
- **`FrankfurterExchangeRateProvider` (`frankfurter`):** Zero config fields; calls `GET https://api.frankfurter.dev/v1/latest?base={BASE}` (and `&symbols={TO}` for `GetRateAsync`); `SupportsHistoricalRates = true`, `SupportedCurrencies = []` (all).
- **`IExchangeRateCache` (`ExchangeRateCache`):**
  - Config: `Merchello:ExchangeRates` -> `ExchangeRateOptions` (`CacheTtlMinutes = 60`, `RefreshIntervalMinutes = 60`).
  - Cache key `merchello:exchange-rates:{STORE_CURRENCY}`, tag `merchello-exchange-rates`.
  - Miss fallback chain: (1) load `ExchangeRateProviderSetting.LastRatesJson` from DB (survives restarts without hitting external API), (2) call `RefreshAsync`, (3) cache empty sentinel (`ProviderAlias = "none"`). `SetSnapshotAsync` persists `LastRatesJson` + `LastFetchedAt` and invalidates the cache tag.
  - **Cross-rate math (`CalculateCrossRate`, snapshot stores `1 BaseCurrency = rate Target`):**
    - `from == to` -> `1m` (`ProviderAlias = "identity"`)
    - `from == base` -> `Rates[to]`
    - `to == base` -> `1m / Rates[from]`
    - otherwise -> `Rates[to] / Rates[from]`
- **Refresh job & circuit-breaker notifications (`ExchangeRateRefreshJob`):** `BackgroundService` + `HostedServiceRuntimeGate`, `PeriodicTimer(RefreshIntervalMinutes)` (waits one full interval before first tick). Tracks in-memory `_consecutiveFailures`; publishes `ExchangeRatesRefreshedNotification` (resets count to `0`) or `ExchangeRateFetchFailedNotification(ProviderAlias, BaseCurrency, ErrorMessage, ConsecutiveFailureCount)` for external monitoring / circuit-breaker handlers.
- **Routes (`/umbraco/api/v1/exchange-rate-providers/`):** `GET /`, `GET /available`, `GET /{alias}/fields`, `PUT /{alias}/activate` (invalidates cache), `PUT /{alias}/settings` (invalidates cache), `POST /{alias}/test` (samples up to 10 common currencies: `EUR, GBP, JPY, CAD, AUD, CHF, CNY, INR, MXN, BRL`), `POST /refresh`, `GET /snapshot`.

---

## 4. Fulfilment Providers

### Scope, Assignment & Feature Flag

- Fulfilment handles post-order 3PL/supplier submission, cancellation, tracking webhooks, polling, and catalog/inventory sync, never checkout rate quoting.
- **Provider resolution (`FulfilmentService.ResolveProviderForWarehouseAsync`):** `Warehouse.FulfilmentProviderConfigurationId` (override) -> `Supplier.DefaultFulfilmentProviderConfigurationId` (fallback). No separate assignment endpoint; persisted via warehouse/supplier CRUD.
- **Feature flag:** `Merchello:Fulfilment:SupplierDirect:Enabled` (`SupplierDirectFeatureSettings.Enabled`, default **`true`**) gates `supplier-direct` discovery in `FulfilmentProviderManager`.

### Submission Policy, State Transitions & Handlers

| Entry Point | Source | `RequirePaidInvoice` | Allowed Providers |
| --- | --- | --- | --- |
| `FulfilmentOrderSubmissionHandler` (`PaymentCreatedNotification`, priority `1800`, requires `PaymentSuccess`, `PaymentType == Payment`, invoice status `Paid`) | `PaymentCreated` | `false` (already verified) | All (Supplier Direct only if `SubmissionTrigger == OnPaid`) |
| `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release` (`OrdersApiController`) | `ExplicitRelease` | `true` | `supplier-direct` only (and only if `SubmissionTrigger == ExplicitRelease`) |

- **`FulfilmentSubmissionService.SubmitOrderAsync` (policy + notifications):**
  - Already has `FulfilmentProviderReference` -> warning/no-op. Blocks `Cancelled` and `OnHold`.
  - Enforces Supplier Direct `OnPaid` vs `ExplicitRelease` trigger (defaults to `OnPaid` if profile missing/unparseable).
  - Publishes cancelable `FulfilmentSubmittingNotification`; delegates execution to `IFulfilmentService.SubmitOrderAsync`; publishes `FulfilmentSubmittedNotification`, `FulfilmentSubmissionFailedNotification` (when status becomes `FulfilmentFailed`), or `FulfilmentSubmissionAttemptFailedNotification` (non-terminal failure).
- **`FulfilmentService.SubmitOrderAsync` (execution + persistence):**
  - Duplicate in-progress guard: skips if `Status == Processing && FulfilmentProviderConfigurationId != null && FulfilmentErrorMessage == null && FulfilmentRetryCount == 0`.
  - Missing provider config or `!SupportsOrderSubmission` -> manual fulfilment (non-fatal). **Disabled provider (`!IsEnabled`) returns an error** (not manual).
  - Sets `FulfilmentProviderConfigurationId`, `Order.Status = Processing`, and persists tracking columns on `merchelloOrders` (`FulfilmentProviderConfigurationId`, `FulfilmentProviderReference`, `FulfilmentSubmittedAt`, `FulfilmentErrorMessage`, `FulfilmentRetryCount`) plus provider `ExtendedData` under `"Fulfilment:*"`.
  - Failure retryability (`IsRetryableFulfilmentError`): blank or unrecognized `ErrorCode` is retryable; known `ErrorClassification` delegates to `SupplierDirectErrorClassifier.IsRetryable` (`TransientNetwork`, `TransientAuth`, `Unknown` = retryable; `ConfigurationError`, `PermissionError` = non-retryable -> immediate `OrderStatus.FulfilmentFailed` + clamps `FulfilmentRetryCount >= MaxRetryAttempts`).
- **Lifecycle handlers:**
  - `FulfilmentHoldReleaseHandler` (priority `1800`, `OrderStatusChangedNotification`): submits paid orders (`FulfilmentSubmissionSource.PaymentCreated`, `RequirePaidInvoice = true`) when transitioning `OnHold → ReadyToFulfill` (e.g., when a post-purchase upsell hold window ends or is skipped) if `FulfilmentProviderReference` is empty.
  - `FulfilmentCancellationHandler` (priority `1800`, `OrderStatusChangedNotification`): transitions from `Processing`/`PartiallyShipped` -> `Cancelled` with `FulfilmentProviderReference` -> best-effort `CancelOrderAsync` (never rolls back Merchello cancellation).
  - `FulfilmentAutoShipmentHandler` (priority `1900`, `FulfilmentSubmittedNotification`): when `Metadata.CreatesShipmentOnSubmission == true` and `!AnyAsync(s => s.OrderId == order.Id)`, creates a `Preparing` shipment for `LineItemType.Product` lines via `IShipmentService.CreateShipmentAsync` (publishes `ShipmentCreatedNotification`).
  - `FulfilmentTimelineHandler` (priority `2000`): logs Submitted / AttemptFailed / Failed as internal invoice notes (`VisibleToCustomer = false`, `AuthorName = "System"`) redacted via `SupplierDirectSecretRedactor.RedactSecrets`; formats `email:`, `ftp:`, and `sftp:` references.

### Webhooks, Shipments & Sync

- **Public webhook endpoint:** `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}` (`FulfilmentWebhookController`, `[AllowAnonymous]`, resolves with `requireEnabled: false`).
- **Message ID precedence:** `webhook-id` -> `X-Webhook-Id` -> `X-Shiphero-Message-ID` -> `X-Request-Id` -> deterministic `hash:{SHA256(body)}`.
- **Atomic deduplication:** `ValidateWebhookAsync` -> `TryLogWebhookAsync` (inserts into `merchelloFulfilmentWebhookLogs` with unique index on `(ProviderConfigurationId, MessageId)`) -> `ProcessWebhookAsync` -> on failure/exception `RemoveWebhookLogAsync` (allows provider retry) -> on success `CompleteWebhookLogAsync` -> applies `ProcessStatusUpdateAsync` and `ProcessShipmentUpdateAsync` (webhook `InventoryUpdates` are logged only; inventory sync runs via `IFulfilmentSyncService.SyncInventoryAsync`).
- **Order/shipment matching:** Both `ProcessStatusUpdateAsync` and `ProcessShipmentUpdateAsync` look up `Order.FulfilmentProviderReference`, falling back to `Order.Id` when reference parses as GUID. Shipments match on `Shipment.ExtendedData["Fulfilment:ProviderShipmentId"]`, create via `ShipmentFactory.CreateFromWebhook`, assign partial SKU items or all shippable (`Product`/`Custom`) items, and recompute `Order.Status` (`PartiallyShipped` / `Shipped`).
- **Catalog & inventory sync (`FulfilmentSyncService`, logs in `merchelloFulfilmentSyncLogs`):**
  - `SyncProductsAsync` (`ProductsOut`): syncs `!string.IsNullOrEmpty(Sku) && !IsDigitalProduct && CanPurchase`; publishes `FulfilmentProductSyncedNotification`.
  - `SyncInventoryAsync` (`InventoryIn`): scopes strictly to warehouses linked to the provider configuration (direct `FulfilmentProviderConfigurationId` or supplier default), runs batched SKU/warehouse loads and `SaveChangesAsync` in a single DB context, skips negative `AvailableQuantity` and `!TrackStock`, and matches `Warehouse.Code` (or linked `ProductWarehouse` if omitted). `InventorySyncMode.Full` sets `Stock = AvailableQuantity + ReservedStock` (preserves reservations); `Delta` applies `Stock += AvailableQuantity - (Stock - ReservedStock)` clamped `>= 0`; publishes `FulfilmentInventoryUpdatedNotification`.

### Built-In Fulfilment Providers

1. **ShipBob (`shipbob`, `src/Merchello.Core/Fulfilment/Providers/ShipBob/`):**
   - Full capability (`CreatesShipmentOnSubmission = false`, `ApiStyle = Rest`). Direct `HttpClient` (`Authorization: Bearer {PersonalAccessToken}`, header `shipbob_channel_id: {ChannelId}`). Defaults: `ApiBaseUrl = "https://api.shipbob.com"`, `ApiVersion = "2026-01"`, `TimeoutSeconds = 30`.
   - Settings keys: `PersonalAccessToken`*, `ChannelId`, `WebhookSecret`*, `ApiVersion`, `DefaultFulfillmentCenterId`, `EnableDebugLogging`, `DefaultShippingMethod` (`"Standard"`), `ServiceCategoryMapping_{Standard|Express|Overnight|Economy}` (*sensitive).
   - Submit: sends `Order.Id` as ShipBob `ReferenceId`, forwards `InternalNotes`/`RequestedDeliveryDate`/`ExtendedData` as `Tags`, stores ShipBob order ID as `FulfilmentProviderReference`, and records `Fulfilment:ShipBob{OrderNumber,ReferenceId,Status,CreatedAt}` in `Order.ExtendedData`.
   - Cancel: blocks `fulfilled`/`completed`/`delivered`; cancels each shipment via `POST /{ver}/shipment/{id}:cancel`, falling back to `/{ver}/shipment/{id}/cancel` **only on HTTP 404 or 405**.
   - Webhooks (`ShipBobWebhookValidator`): HMAC-SHA256 over `"{webhook-id}.{webhook-timestamp}.{rawBody}"` compared in constant time against `webhook-signature` (`v1,{base64}`); fails closed when `WebhookSecret` is empty and enforces `±300s` timestamp tolerance (allowing minor clock skew while blocking replays). Reference precedence: `order_id` -> `reference_id` -> `id`.
   - `ShipBobStatusMapper`: supports date-versioned (`order.shipped`, `order.shipment.{delivered,exception,on_hold,cancelled}`) and legacy (`order_shipped`, `shipment_*`) topics plus `statusDetailId` (`100–101` Processing, `102` Shipped, `200` Processing, `201–202` Shipped, `203` Completed, `204/300–308/400–408` OnHold).
   - Polling: numeric references via `GET /{ver}/order/{id}`; non-numeric via `GET /{ver}/order?ReferenceIds=...`. Inventory paginates `Limit=250`. Product sync upserts by SKU (`GetProductsBySkusAsync` -> `PATCH` / `POST`).

2. **Supplier Direct (`supplier-direct`, `src/Merchello.Core/Fulfilment/Providers/SupplierDirect/`):**
   - Submit-only (`CreatesShipmentOnSubmission = true`, `ApiStyle = Sftp`, zero provider-level config fields). Fails fast with `ConfigurationError` if supplier lacks a profile.
   - **Per-supplier profile:** `Supplier.ExtendedData["Fulfilment:SupplierDirect:Profile"]` (`SupplierDirectProfile`: `SubmissionTrigger`, `DeliveryMethod` = `Email` | `Ftp` | `Sftp`, `EmailSettings`, `FtpSettings`, `CsvSettings`; optional override keys `SupplierDirect:{OrderEmail,DeliveryMethod,FtpHost,FtpUsername,FtpPassword,FtpPort,FtpRemotePath,SftpHostFingerprint}`).
   - **Email delivery:** Recipient priority `SupplierDirect:OrderEmail` -> `EmailSettings.RecipientEmail` -> `Supplier.ContactEmail`. Queues via `IEmailService.QueueDeliveryAsync` on topic `Constants.EmailTopics.FulfilmentSupplierOrder` (`"fulfilment.supplier_order"`, `SupplierOrderNotification`, subject `"New Order: {OrderNumber}"`, merges store CC/BCC + `profile.EmailSettings.CcAddresses`). Reference: `email:{outboundDeliveryId}`.
   - **FTP / SFTP + CSV (`FluentFTP` `55.1.0`, `SSH.NET` `2026.0.1`):**
     - Hardcoded transport constants in `SupplierDirectFulfilmentProvider`: `FtpPassiveMode = true`, `FtpUseTls = true` (explicit FTPS for FTP; no plain-FTP toggle), `OverwriteExistingFiles = false`, `TimeoutSeconds = 30`, default ports `21`/`22`, default path `"/orders"`.
     - Deterministic filename `{SanitizedOrderNumber}-{OrderId:N}.csv`; if file already exists (`OverwriteExistingFiles = false`), treated as idempotent success. Reference: `ftp:{remoteFilePath}` or `sftp:{remoteFilePath}`.
     - SFTP checks colon-hex `HostFingerprint` when configured (accepts all host keys when blank).
     - `SupplierDirectCsvGenerator` / `CsvSanitizer`: UTF-8 BOM, formula-injection sanitization (prefixes leading `=`, `+`, `-`, `@`, `\t`, `\r`, `\n` with `'`), path-traversal sanitization (`..`, `\`, `/`). 21 built-in CSV keys (`OrderNumber`, `CustomerEmail`, `CustomerPhone`, `RequestedDeliveryDate`, `InternalNotes`, `ShippingServiceCode`, `Sku`, `ProductName`, `Quantity`, `UnitPrice`, `Weight`, `Barcode`, `RecipientName`, `Company`, `AddressOne`, `AddressTwo`, `TownCity`, `CountyState`, `PostalCode`, `CountryCode`, `Phone`) + custom `ExtendedData` fallback (line item -> order) + `StaticColumns`.
   - **Security & Testing:** `SupplierDirectSecretRedactor` redacts URL passwords, `password=`/`pwd=`/`passwd=`, and SSH fingerprints. `SupplierDirectProfile` JSON in `Supplier.ExtendedData` is plaintext at rest, but `WarehousesApiController` omits `Password` on GET and preserves existing password on empty PUT. Backoffice test endpoint: `POST /umbraco/api/v1/suppliers/test-ftp-connection` (can fall back to stored supplier password via `supplierId`).

### Background Jobs, Settings & Admin Routes

- **Config (`Merchello:Fulfilment` -> `FulfilmentSettings`):** `PollingIntervalMinutes = 15`, `MaxRetryAttempts = 5`, `RetryDelaysMinutes = [5, 15, 30, 60, 120]`, `SyncLogRetentionDays = 30`, `WebhookLogRetentionDays = 7`, `SupplierDirect:Enabled = true`.
- **Jobs** (all `BackgroundService` + `HostedServiceRuntimeGate`):
  - `FulfilmentRetryJob`: 2m initial delay, 1m check interval; retries `GetOrdersReadyForRetryAsync` (`DateUpdated + GetNextRetryDelay(RetryCount - 1) <= UtcNow`); publishes Submitted / AttemptFailed / Failed notifications.
  - `FulfilmentPollingJob`: 3m initial delay, `PollingIntervalMinutes` interval; polls `SupportsPolling` providers for `Processing`/`PartiallyShipped`/`Shipped` orders (applies status updates only).
  - `FulfilmentCleanupJob`: 10m initial delay, 24h interval (runs immediately after delay); `ExecuteDeleteAsync` on expired `FulfilmentSyncLogs` (`StartedAt`) and `FulfilmentWebhookLogs` (`ExpiresAt`).
- **Admin routes (`/umbraco/api/v1/fulfilment-providers/`):** `GET /available`, `GET /`, `GET /options`, `GET /{id}`, `GET /{key}/fields`, `POST /`, `PUT /{id}`, `DELETE /{id}`, `PUT /{id}/toggle`, `POST /{id}/test` (alias `.../test/connection`), `POST /{id}/test/order`, `GET /{id}/test/webhook-events`, `POST /{id}/test/simulate-webhook`, `POST /{id}/sync/products` (alias `.../test/product-sync`), `POST /{id}/sync/inventory` (alias `.../test/inventory-sync`), `GET /sync-logs`, `GET /sync-logs/{id}`.
