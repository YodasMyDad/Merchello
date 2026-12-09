# Shipping, Tax, Exchange Rates & Fulfilment (Internal Reference)

Code-verified reference for `Merchello.Core/{Shipping,Tax,ExchangeRates,Fulfilment,Checkout/Strategies}`.
See [architecture.md](../architecture.md), [services-and-apis.md](../services-and-apis.md) (authoritative routes), and [events-jobs-caching.md](../events-jobs-caching.md).

## Shared Provider Storage & Security Matrix

Shipping, Tax, Exchange Rates, Fulfilment, Payments, and Address Lookup share TPH table `merchelloProviderConfigurations` (`ProviderConfigurationDbMapping.cs`) with **paired filtered unique indexes** across SQLite + SQL Server: `(ProviderType, ProviderKey) WHERE [StoreId] IS NULL` (global) and `(StoreId, ProviderType, ProviderKey) WHERE [StoreId] IS NOT NULL` (per-store overrides). *(Note: `SearchProviderSetting` uses standalone `merchelloSearchProviderSettings`, not TPH.)* All encrypt `SettingsJson` via `IProviderSettingsProtector` (`dp::v1::`), mask `IsSensitive` fields as `********` via `ProviderSettingsMaskingHelper`, and isolate per-store instances via `useCaching: false` in `*ProviderManager`s.

| Subsystem | Discriminator | Model (`ProviderConfiguration`) | Activation |
| --- | --- | --- | --- |
| Shipping | `"shipping"` | `ShippingProviderConfiguration` | Multi-enable |
| Tax | `"tax"` | `TaxProviderSetting` | Single-active (`manual` default) |
| Exchange Rates | `"exchange-rate"` | `ExchangeRateProviderSetting` (+ `LastRatesJson`, `LastFetchedAt`) | Single-active (`frankfurter` default) |
| Fulfilment | `"fulfilment"` | `FulfilmentProviderConfiguration` (+ `InventorySyncMode`) | Multi-enable |

## 1. Shipping Providers & Order Grouping

- **Built-in keys:** `flat-rate`, `fedex`, `ups`, `dhl`, `easypost`, `shipmondo` (`IShippingProvider` / `ShippingProviderBase`). `RatesIncludeTax` defaults `false`. Providers should return `ShippingRateQuote.Errors` rather than throwing (`ShippingQuoteService` isolates exceptions).
- **Dual Quote Paths (`IShippingQuoteService`, 10m cache under tag `shipping-quotes` + store tag, runtime DB `StoreCurrencyCode`, invalidated on provider save/delete/toggle/reorder; error-only quotes with `Errors.Count > 0 && ServiceLevels.Count == 0` are evicted rather than cached):**
  1. **Basket-level (`GetQuotesAsync`):** Computes a store-partitioned in-memory cache key and checks `ICacheService` **before** calling `BuildRequestAsync` / `GetEnabledProvidersAsync` / DB product hydration so cache hits incur zero DB queries or provider decryptions; includes linked `LineItemType.Addon` values in `ItemsSubtotal`/`ItemsTax`. Live-rate options with `ServiceType` call `GetRatesForServicesAsync`; others call `GetRatesAsync` + `ApplyWarehouseConfigToQuoteAsync`.
  2. **Warehouse-level (`GetQuotesForWarehouseAsync`):** `shipping-quote:wh:{warehouseId}:{dest}:{currency}:{sha256[..16]}`. Runs only for enabled `UsesLiveRates == true` providers via `GetRatesForAllServicesAsync`. **Opt-out per warehouse:** missing `WarehouseProviderConfig` synthesizes `IsEnabled = true, DefaultMarkupPercent = 0`; persist `IsEnabled = false` to suppress a carrier at a warehouse.
- **Flat-Rate Pricing (`merchelloShippingOptions` JSON columns: `ShippingCostsJson`, `ShippingWeightTiersJson`, `ShippingPriceTiersJson`, `ShippingQuantityTiersJson`, `ExcludedRegionsJson`, `PostcodeRulesJson`):**
  - `ShippingCostResolver`: returns `null` if excluded; null `FixedCost` defaults `0m` for flat-rate. Base cost priority: `Country+Region` → `Country` → `"*"` → `FixedCost`. Weight/Price/Quantity tiers apply location priority State (`3`) > Country (`2`) > `"*"` (`1`) (`Min` inclusive, `Max` exclusive); percentage price tiers round via `ICurrencyService.Round` for the active store currency (supporting 0- and 3-decimal currencies).
  - `PostcodeMatcher`: normalizes uppercase/no-spaces/hyphens (preserves hyphens on `NumericRange` for `90210-1234`). Specificity: `Exact` (100) > `OutcodeRange`/`NumericRange` (50) > `Prefix` (`10 + len`); ties: `Block` (0) beats `Surcharge` (10).
  - `FlatRateShippingProvider`: intersects eligible options across shippable items, evaluates postcode rules first, sums destination + tier + postcode surcharges, converts store→request currency, emits `ServiceCode = "flat-{id}"`. `ShippingOptionEligibilityService` enforces enablement, exclusions, warehouse region, postcode `Block` rules (evaluated **before** provisional `PriceTiers`/`QuantityTiers` eligibility), and non-null flat cost.
- **Dynamic Carriers (`FedEx`, `UPS`, `DHL`, `EasyPost`, `Shipmondo`):**
  - Shared: resolve store currency DB-first; reject `IsEstimateMode`, unconfigured clients, or zero weight; fallback package `0.5 kg`, `Math.Ceiling` cm; convert rates via `IExchangeRateCache` + `ICurrencyService.Round`; apply per-method `markup` and write `"ShippingOptionId"` + `"trackingUrlTemplate"`.
  - **FedEx (`FedExApiClient`):** OAuth2 `/oauth/token` (`client_credentials`/`csp_credentials`/`client_pc_credentials`, 5m buffer); `/rate/v1/rates/quotes` (gzip, `returnTransitTimes=true`, prefers `ACCOUNT` over `LIST`); 8 canonical service types.
  - **UPS (`UpsApiClient`):** Basic OAuth2 `/security/v1/oauth/token`; `/api/rating/v2409/Shop` (`PackageBillType="03"`, prefers `NegotiatedRateCharges` when `useNegotiatedRates="true"`); 13 service codes.
  - **DHL (`DhlApiClient`, `"dhl"`):** MyDHL Express `/rates`, Basic Auth (`apiKey:apiSecret`), metric kg/cm (`10x10x10` fallback), 8 service types.
  - **EasyPost (`EasyPostApiClient`, `"easypost"`):** Basic Auth (`apiKey:`), single-parcel `/v2/shipments`, multi-parcel `/v2/orders`, metric→oz/in, `Carrier:Service` codes.
  - **Shipmondo (`ShipmondoApiClient`, `"shipmondo"`):** Basic Auth (`apiUser:apiKey`), `/quotes/list`, grams/cm, `price_before_vat` default (`includeVat` toggles `RatesIncludeTax`), `carrierCode:productCode`.
  - **`WarehouseProviderConfig` (`merchelloWarehouses.ProviderConfigsJson`):** `IsEnabled`, `DefaultMarkupPercent`, `ServiceMarkupsJson`, `ExcludedServiceTypesJson`, `DefaultDays{From,To}Override` (case-insensitive lookups).
- **Selection Keys, Packages, Delivery Dates & Order Grouping:**
  - `SelectionKeyExtensions`: `so:{guid}` (flat-rate), `dyn:{provider}:{serviceCode}` (dynamic), legacy plain GUID.
  - Packages: `Product.PackageConfigurations` overrides `ProductRoot.DefaultPackageConfigurations`; add-on `ExtendedData["WeightKg"]` merges into first physical package per unit. Shared `ShippingQuoteService.AddPackagesForLineItem` caps per-line expansion (`200`) and shipment packages (`500`), consolidating excess units into weighted template packages so high quantities never cause unbounded allocations.
  - Delivery dates: `ShippingOption` supports `AllowsDeliveryDateSelection`, `Min/MaxDeliveryDays`, `AllowedDaysOfWeek`, `IsDeliveryDateGuaranteed`, `NextDayCutOffTime` (`ShippingOptionInfo.ComputeDeliveryDateBoundsUtc` / `ValidateDeliveryDate` enforce UTC cutoffs and allowed days server-side in `CheckoutService.SaveShippingSelectionsAsync` & `InvoiceService`, applying provider `DeliveryDateSurcharge` in presentment + store currencies); persists to `Order.RequestedDeliveryDate`.
  - `DefaultOrderGroupingStrategy` (`Merchello:OrderGroupingStrategy`, default `"default-warehouse"`): skips digital items, respects store-allowed warehouses (`MerchelloStoreWarehouse`), splits across warehouses proportionally (including linked add-on amounts/tax), separates deterministic `GroupId`s for `AllowExternalCarrierShipping == false` (`|no-ext`), clears stale dynamic/flat selections when options disappear, reuses preloaded `warehouse.ProviderConfigs`, and fetches dynamic quotes **sequentially** (required for `EFCoreScope` `AsyncLocal`). `ShippingService` publishes `OrderGroupingModifying`/`OrderGrouping` once per pass.
  - Speed-tier bridge: `DaysFrom <= 1` / `IsNextDay` → `Overnight`, `<= 3` → `Express`, `<= 7` → `Standard`, `> 7` → `Economy` → `FulfilmentService.ResolveShippingServiceCode`: `ServiceCategoryMapping_{Category}` → `DefaultShippingMethod` → raw `ShippingServiceCode`.

## 2. Tax Providers & Orchestration

Callers (`CheckoutService`, `InvoiceService`, `InvoiceEditService`) build `TaxableLineItem` from `Product`, `Custom`, and `Addon` lines only (never discounts) and call `ITaxOrchestrationService.CalculateAsync`:

```text
Active == "manual" (or null)        → Centralized calculation (no external call)
External + blank CountryCode        → Centralized fallback (AllowEstimate=true ⇒ IsEstimated+"ShippingAddressMissing"; false ⇒ warning)
External + CountryCode              → provider.CalculateOrderTaxAsync(IsEstimate = AllowEstimate)
  ├─ Success                        → Match LineResults (LineItemId, else FIFO by Sku) + authoritative TotalTax
  └─ Error / Success == false       → AllowEstimate=true ⇒ Centralized estimate ("ProviderUnavailable"); false ⇒ Fail closed
```

- **Shipping Tax Modes (`ITaxProviderManager.GetShippingTaxConfigurationAsync`):** `NotTaxed` (`0m`), `FixedRate` (`%`), `Proportional` (`null`), `ProviderCalculated` (`null`, `TaxProviderBase` default).
  - **Proportional VAT (`ITaxCalculationService`):** `CalculateOrderTax` uses pre-discount `Sum(ItemTotal * TaxRate) / Sum(ItemTotal)`; `CalculateProportionalShippingTax` computes `Round(shipping * (lineTax / taxableSubtotal))` (and backs out VAT when `ShippingPricesIncludeTax == true`).
  - **Gross Pricing & B2B Exempt (`PricesIncludeTax`):** See [architecture.md §3](../architecture.md#3-tax--gross-pricing-architecture) (`net = Round(gross / (1 + rate))`, `tax = gross - net`; `TaxExempt == true` strips embedded home VAT on both products and gross shipping before zeroing tax, preferring `HomeTaxRate`).
- **Built-In Providers:**
  - **`ManualTaxProvider` (`manual`):** `ITaxService.GetApplicableRateAsync`. Shipping tax precedence: (1) Regional `ShippingTaxOverride` (`ShippingTaxGroupId == null` → `NotTaxed`, else `FixedRate`), (2) `isShippingTaxable == false` → `NotTaxed`, (3) `shippingTaxGroupId` set → `FixedRate`, (4) `Proportional`.
  - **`AvalaraTaxProvider` (`avalara`, `Avalara.AvaTax 26.11.1`):** Keys: numeric `accountId` (validated `400` on save; invalid stored values record error without throwing), `licenseKey`*, `companyCode`, `environment`, `enableLogging`, `taxGroupMappings`, `shippingTaxCode` (`FR020100`). `SalesOrder` (`IsEstimate`) vs `SalesInvoice` (`CreateOrAdjustTransactionAsync` for idempotent retries when `ReferenceNumber` set). `TaxExemptionNumber` → `exemptionNo`; `IsTaxExempt` short-circuits to zero tax. Tax code fallback `P0000000` (`NT` if `!IsTaxable`); shipping line `"SHIPPING"`.
  - **`StripeTaxProvider` (`stripe-tax`, `Stripe.net 52.4.2`):** Keys: `apiKey`*, `taxGroupMappings`, `defaultTaxCode` (`txcd_99999999`), `shippingTaxCode` (`txcd_92010001`), `enableLogging`. Sends exclusive amounts derived from net line amounts (when `PricesIncludeTax == true`, Merchello passes net amounts backed out before calling Stripe Tax) and handles Stripe minor-unit rules.
  - **`TaxJarTaxProvider` (`taxjar`, REST v2):** Keys: `apiToken`*, `environment`, origin fields (`fromCountry` defaults from DB `DefaultShippingCountry`), `taxGroupMappings`, `defaultTaxCode`, `enableLogging`. Excludes non-taxable items; reconciles `TotalTax` to `tax.amount_to_collect`.
- **Secret Protection:** `DataProtectionProviderSettingsProtector` (purpose `["Merchello", "TaxProviders", "SettingsJson"]`, prefix `dp::v1::`) encrypts all provider `SettingsJson`, `WebhookSubscription` secrets, and UCP `SigningKey` PEMs; controllers preserve stored secrets on blank/masked (`********` / bullets) updates.

## 3. Exchange Rate Providers & Caching

- **Single-active (`IExchangeRateProviderManager`, default `"frankfurter"`):** `FrankfurterExchangeRateProvider` calls `https://api.frankfurter.dev/v1/latest?base={BASE}` (`SupportsHistoricalRates = true`, zero config).
- **`IExchangeRateCache` (`Merchello:ExchangeRates`: `CacheTtlMinutes = 60`, `RefreshIntervalMinutes = 60`):** Key `merchello:exchange-rates:{STORE_CURRENCY}`, tag `merchello-exchange-rates`. Miss fallback: (1) DB `LastRatesJson` → (2) `RefreshAsync` → (3) `"none"` sentinel. Cross-rate (`1 Base = rate Target`): `from == to` → `1m`; `from == base` → `Rates[to]`; `to == base` → `1 / Rates[from]`; else `Rates[to] / Rates[from]`.
- **`ExchangeRateRefreshJob`:** Waits one full interval, tracks `_consecutiveFailures`, publishes `ExchangeRatesRefreshedNotification` or `ExchangeRateFetchFailedNotification` (`ConsecutiveFailureCount`).

## 4. Fulfilment Providers

Never mix with shipping quoting. Provider resolution: `Warehouse.FulfilmentProviderConfigurationId` → `Supplier.DefaultFulfilmentProviderConfigurationId`. Feature flag `Merchello:Fulfilment:SupplierDirect:Enabled` (default `true`).

- **Submission Policy & Handlers:**
  - `FulfilmentOrderSubmissionHandler` (`1800`, `PaymentCreatedNotification` when `Paid`): submits all providers (`supplier-direct` only when `SubmissionTrigger == OnPaid`).
  - `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release`: `supplier-direct` only when `Paid` & `SubmissionTrigger == ExplicitRelease`.
  - `FulfilmentSubmissionService`: skips if `FulfilmentProviderReference` exists, blocks `Cancelled`/`OnHold`, publishes cancelable `FulfilmentSubmitting` → `Submitted` / `SubmissionAttemptFailed` / `SubmissionFailed`.
  - `FulfilmentService`: guards duplicate in-progress submission with a 15-minute `StaleSubmissionLease` so crashed/abandoned `Processing` claims without a provider reference or error can be atomically reclaimed (and retried by `FulfilmentRetryJob`), and retries post-provider outcome persistence up to 3x with `CancellationToken.None`; missing config = manual (non-fatal); **disabled provider returns error**. Error classification: `ConfigurationError`/`PermissionError` → immediate `FulfilmentFailed` (non-retryable); transient/unknown → retryable (`FulfilmentSettings`: `MaxRetryAttempts = 5`, `RetryDelaysMinutes = [5, 15, 30, 60, 120]`).
  - Lifecycle handlers: `FulfilmentHoldReleaseHandler` (1800, `OnHold → ReadyToFulfill`), `FulfilmentCancellationHandler` (1800, best-effort cancel), `FulfilmentAutoShipmentHandler` (1900, creates `Preparing` shipment when `CreatesShipmentOnSubmission == true`), `FulfilmentTimelineHandler` (2000, secret-redacted internal notes).
- **Webhooks & Sync:**
  - `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}` (`requireEnabled: true`, 120/min). `FulfilmentProviderBase.ValidateWebhookAsync` fails closed (`false`) by default — webhook providers MUST override signature verification. Message ID precedence: `webhook-id` → `X-Webhook-Id` → `X-Shiphero-Message-ID` → `X-Request-Id` → `hash:{SHA256(body)}`. Atomic dedup via `TryLogWebhookAsync` (`merchelloFulfilmentWebhookLogs` unique `(ProviderConfigurationId, MessageId)`); removes log on error so retries proceed. Matches orders by `FulfilmentProviderReference` (fallback GUID `Order.Id`), shipments by `ExtendedData["Fulfilment:ProviderShipmentId"]`.
  - `FulfilmentSyncService`: `SyncProductsAsync` syncs non-digital purchasable SKUs; `SyncInventoryAsync` scopes to linked warehouses, batched in one context, skips negative/`!TrackStock`, `Full` sets `Stock = Available + Reserved`, `Delta` adjusts delta clamped `>= 0`.
- **Built-In Providers:**
  - **ShipBob (`shipbob`):** REST (`api.shipbob.com`, `2026-01`, Bearer `PersonalAccessToken`* + `shipbob_channel_id`); cancel falls back `:cancel` → `/cancel` on 404/405 only; `ShipBobWebhookValidator` HMAC-SHA256 over `"{id}.{timestamp}.{rawBody}"` (`±300s`, fail-closed); supports date-versioned + legacy topics and `statusDetailId` mapping; polls by numeric ID or `ReferenceIds`.
  - **Supplier Direct (`supplier-direct`):** Submit-only (`CreatesShipmentOnSubmission = true`); per-supplier `Supplier.ExtendedData["Fulfilment:SupplierDirect:Profile"]` (`Email`, `Ftp` [explicit FTPS, `FtpUseTls = true`], `Sftp` [optional `HostFingerprint`]); deterministic CSV filename `{OrderNumber}-{OrderId:N}.csv` (existing file = idempotent success); `SupplierDirectCsvGenerator` / `CsvSanitizer` (UTF-8 BOM, formula-injection `'` prefix, path-traversal guard — see `SupplierDirectCsvGenerator.cs` for 21 built-in keys + `ExtendedData` fallback); `SupplierDirectSecretRedactor` masks credentials; `WarehousesApiController` omits `Password` on GET and preserves on blank PUT.
- **Jobs:** `FulfilmentRetryJob` (2m delay, 1m loop), `FulfilmentPollingJob` (3m delay, 15m default), `FulfilmentCleanupJob` (10m delay, 24h; purges `SyncLogRetentionDays = 30`, `WebhookLogRetentionDays = 7`).
