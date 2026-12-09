# Multi-Store, Pricing, Subscriptions, Gift Cards, Search & DevOps

Code-verified internal reference capturing shipped `P1`–`P6` subsystems and preserved architectural invariants.
See [architecture.md](../architecture.md), [services-and-apis.md](../services-and-apis.md), and [ef-core-and-migrations.md](../ef-core-and-migrations.md).

## 1. Multi-Store Foundation (`IStoreContext`, `IMerchelloMultiStoreService`)

- **Data Model:** `MerchelloStore` (1+ stores; single-store installs stay zero-clutter with hidden switcher), `MerchelloStoreDomain` (host, host-agnostic blank/`*` path prefix, and/or `UmbracoRootKey` domain routing), `MerchelloStoreProduct` & `MerchelloStoreWarehouse` (per-store allow-lists; empty = inherit/all unless restricted). `EnsureDefaultStoreExistsAsync` self-heals legacy `default` rows (`IsDefault = true`, `DisplayName = "Default Store"`).
- **Resolution, Routing & Cookie Scoping:**
  - `MerchelloStoreContextMiddleware` resolves store in priority order: `X-Merchello-Store`/`?storeId=` → Umbraco site root (`merchelloStorePicker` / `UmbracoRootKey`) → hostname + longest matching segment-boundary `PathPrefix` → host-agnostic blank/`*` `PathPrefix` → default store. When Umbraco matches only a catch-all `/` root domain (empty prefix) without an explicit header/query token, a matching specific `PathPrefix` store domain (e.g. `/eu`) takes precedence.
  - Virtual `ProductContentFinder` and `CheckoutContentFinder` run during `UseRouting` (before `MerchelloStoreContextMiddleware`) and delegate to `StoreRoutingHelper.ResolveForContentFinderAsync`, stripping matched prefixes (`/uk/{slug}`, `/uk/checkout*`), enforcing catalog allow-lists (`404` on unassigned products), and stashing `StorePathPrefixHttpContextItemKey` / `StoreUmbracoRootKeyHttpContextItemKey` in `HttpContext.Items`.
  - `CheckoutPaymentsApiController` applies `StoreRoutingHelper.ApplyStorePrefixToCheckoutPath` to payment redirect URLs (`/checkout/confirmation/{id}` → `/uk/checkout/confirmation/{id}`), with frontend normalization in `checkout-engine.ts`. `MerchelloCheckoutController` falls back to `/` on empty-basket redirects when a path-prefix store has no dedicated Umbraco root at that prefix.
  - `StorefrontCookieHelper.ResolveCookieName` suffixes storefront cookies (`merchello_basket_id`, `merchello_currency`, `merchello_shipping_country`, `merchello_shipping_region`, `merchello_confirmation_token`) with `_{storeKey}` for non-default stores in multi-store mode while preserving exact legacy cookie names for single-store and default store.
  - Backoffice resolves via `X-Merchello-Store` header (filtered by user group store access); `GET stores/options` supplies Umbraco User Groups & root content nodes; `ProductQueryDto.IgnoreStoreCatalogFilter` lets the Stores catalog picker browse the full shared catalog; `stores-list.element.ts` saves catalog and warehouses sequentially to prevent SQLite write-lock contention.
  - Multi-store isolation is enforced at the **service layer** via `IStoreContext` (no EF `HasQueryFilter`) and via controller-level `MatchesStoreScope(storeContext)` guards on by-ID invoice/order/shipment/payment/action endpoints. `MerchelloStoreSettingsService.SaveStoreConfigurationAsync` / `SettingsApiController` reject mismatched `StoreKey` payloads (`409 Conflict`). Discount code uniqueness (`DiscountService.IsCodeAvailableAsync` / `GenerateCouponCodesAsync`) is store-scoped so distinct stores can reuse promo codes. Background jobs iterate active stores via `MultiStoreBackgroundJobHelper` / `IStoreContext.BeginScope(storeId)`.
- **Frontend Asset Build Order (CRITICAL):** `build:backoffice` uses `emptyOutDir: true` targeting `wwwroot/App_Plugins/Merchello`; always run `npm run build` (which executes `build:backoffice` first, then `build:checkout`, then `build:widgets`) so checkout CSS/JS and storefront widget bundles are never wiped.
- **Provider & Cache Isolation (CRITICAL):**
  - Paired filtered unique indexes on nullable `StoreId` (`WHERE [StoreId] IS NULL` and `WHERE [StoreId] IS NOT NULL`) across SQLite + SQL Server (`ProviderConfiguration`, etc.).
  - Stateful `*ProviderManager`s partition caches by `storeId` (`Guid.Empty` for Global) and instantiate isolated provider instances via `extensionManager.GetInstances<T>(useCaching: false, ...)` for any Store Override so credentials never leak across stores.
  - Multi-store cache keys MUST use `StoreCacheKeyHelper.BuildKey` (`merchello:s:{storeId:N}:{domain}:{key}`), keeping `merchello:` first for `MerchelloCacheRefresher`. Store-scoped inbound payment webhooks route to `/umbraco/merchello/webhooks/payments/{providerAlias}/{storeKey}`.

## 2. Pricing Controls, Gross Pricing, Markets & Multi-Language

- **Store Calculation Controls (`P1`):**
  - `OrderRoundingMode` (`Default` / `Unit` / `Line` / `Total`), `TaxCalculationSource` (`Destination` / `Origin`), `MeasurementSystem` (`Metric` / `Imperial` — UI conversion only; DB storage stays canonical metric kg/cm), `IInvoiceNumberGenerator` (custom templates), `LineItemType.PaymentFee` (gateway fee pass-through), and `ZeroPaymentProvider` (`$0` checkout).
  - **`IPriceFreezerService`:** Locks `FrozenUnitPrice` / `PriceFrozenAtUtc` on baskets/orders for configurable windows so in-flight carts survive mid-checkout catalog edits.
- **Tax-Inclusive (Gross) Pricing & B2B VAT Stripping (`P4`):**
  - `MerchelloStore.PricesIncludeTax`, `ShippingPricesIncludeTax`, and `EnableCrossBorderDynamicVat`.
  - Fixed-gross back-out: `net = Round(gross / (1 + rate))`, `tax = gross - net`. Discounts reduce gross before VAT back-out. `CalculateProportionalShippingTax` backs out VAT when `ShippingPricesIncludeTax == true`.
  - **B2B Exempt invariant:** When `Customer.TaxExempt == true`, strip embedded home VAT first on both products and gross shipping (`gross / (1 + homeRate)`, `tax = 0`) so exempt buyers never pay gross VAT. On storefront checkout, `Customer.TaxExempt` requires an authenticated member-linked customer (`MemberKey != null && basket.CustomerId == customer.Id`; backoffice/draft orders unaffected).
- **Markets & Fixed Price Lists (`P4`):**
  - Entities: `Market`, `MarketCountry`, `PriceList`, `PriceListEntry`, `PriceListAssignment`. Resolved via `IPriceResolutionService` + `IPriceAdjusterPipeline`.
  - **Fixed Presentment Multi-Currency Invariant:** When a fixed `PriceListEntry` matches, persist `PresentmentUnitPriceOverride` + `PriceListId` + `MarketId` on basket/session so checkout charges the exact fixed presentment price (zero reverse-FX rounding drift), while locking `PricingExchangeRate` at invoice creation for `*InStoreCurrency` reporting.
- **Multi-Language (`P4`):** 7 `*Translation` tables (`ProductRootTranslation`, `ProductOptionTranslation`, etc.) managed via `ICatalogLocalizationService`, `ICheckoutLocalizationService`, and `LocalizationApiController` (`Accept-Language` header / Umbraco culture).

## 3. Multi-Gateway Subscriptions (`ISubscriptionService`, `ISubscriptionPaymentProvider`)

- **Tables:** `Subscription`, `SubscriptionInvoice` (unique `(PaymentProviderAlias, ProviderSubscriptionId)` + `ProviderInvoiceId` renewal deduplication).
- **Non-Breaking Companion Interface:** `ISubscriptionPaymentProvider` is implemented alongside `IPaymentProvider` on **Stripe**, **PayPal**, and **Braintree** (includes Braintree `unitAmount` overload on `UpdateSubscriptionQuantityAsync` because Braintree stores total recurring price).
- **Checkout & Provisioning:** Supports **mixed carts** (one-time + recurring items) requiring an authenticated Umbraco member + explicit recurring consent. `SubscriptionCheckoutHandler` (`1550`, `PaymentCreated`/`PaymentCaptured`) idempotently provisions subscriptions (on net-priced stores, provisioning net + destination tax and stamping `SubscriptionTaxIncludedInRenewal = true` in `ExtendedData` so renewals split net/tax without retroactively re-booking legacy pre-fix net subscriptions) and locks `AmountInStoreCurrency` for MRR/ARR reporting.
- **Webhooks & Portal:** `PaymentWebhookController` routes `Subscription{Renewed,PaymentFailed,Cancelled,Paused,Resumed,Ended}` to `ISubscriptionService`. `ProcessRenewalWebhookAsync` retries `InvoiceNumber` unique collisions up to 5x in fresh scopes and only treats unique violations as duplicates after verifying the renewal exists in DB. Self-service pause/resume/cancel/billing-portal endpoints live on `CustomerAccountApiController` (6 routes) + Backoffice `SubscriptionsApiController`. Integrated with GDPR/Merge, AI, and Automate.

## 4. Product Bundles, Lifecycle, Custom Inputs & Adapters

- **Bundles (`ProductBundleComponent`, `IProductBundleService`):** `ExplodeComponents` bundles compute warehouse stock dynamically as `min(floor(componentAvailable / qty))` and `IInventoryService` atomically reserves/allocates/releases component `ProductWarehouse` rows with linked `InventoryMovement` entries.
- **Product Lifecycle & Adapters:** `ProductPublishingScheduleJob` promotes `Scheduled` products at `PublishAtUtc` and archives past `UnpublishAtUtc`. `IProductAdapter` and `IProductPricingResolver` allow plugging external/custom product sources into Merchello without mirroring every entity.
- **Custom Line-Item Inputs, `ProtectedExtendedDataJson` & Upload Security:**
  - Distinct `CustomPropertiesJson` hashes (`ComputeCustomPropertiesHash`) MUST prevent identical-SKU basket lines from merging.
  - `ProtectedExtendedDataJson` is server-only and MUST be stripped/ignored on all public storefront/checkout DTOs.
  - Custom file uploads (`ICustomUploadService`, `CustomUploadCleanupJob`) enforce allowlisted extensions, byte limits, magic-byte MIME verification, opaque storage keys outside `wwwroot` (`App_Data/Merchello/CustomUploads`), `"downloads"` + minute/hour `IRateLimiter` caps, and authenticated/signed Backoffice access.

## 5. Gift Cards, Draft Orders, Account Portal & Custom Documents

- **Gift Cards (`IGiftCardService`, `GiftCardPaymentProvider`):**
  - `GiftCard` + `GiftCardTransaction` (`ConcurrencyStamp` + ref-counted `CardLocks` + constant-time `PinHash` `VerifyPin` + bounded per-card 5-failure/15m `GiftCardPinFailureTracker` lockout prevent double-spend and PIN brute-force). Notifications publish only after the EF scope commits and disposes.
  - `LineItemType.GiftCard = 5` is **non-taxable at purchase** (tax applies on redemption). Currency MUST match invoice currency.
  - Split-tender checkout (`CheckoutGiftCardsApiController`, sharing one per-IP rate-limit bucket across `apply` and `check-balance`) voids the captured gift-card payment row and credits the card if the primary gateway fails (returning the invoice to `Unpaid`), and `UnpaidInvoiceExpirationService` reverses abandoned redirect/3DS gift card payments.
  - `Depleted → Active` reactivates on refund/reload if unexpired and not `Suspended`/`Cancelled`. `GiftCardPurchaseFulfilmentHandler` (`1550`) activates purchased cards; `GiftCardExpirationJob` expires cards and emits expiring-soon notices. `RefundToGiftCardAsync` already wires `GiftCardTransaction.ReturnId` for future `4.x` Returns/RMA.
- **Draft Orders & B2B Quotes (`IDraftOrderService`, `DraftOrdersApiController`, `DraftOrderCheckoutController`):**
  - `DraftOrder` + `DraftOrderLineItem`; generates tokenized `/checkout/draft/{token}` payment links (rate-limited; fails closed `503` when multi-currency FX quote is unavailable). Conversion fails closed on missing multi-currency FX quote or failed live stock reservation (compensating partial reservations), groups lines into one `Order` per warehouse so cancel releases exact warehouse stock, and `DraftOrderCheckoutCompletionHandler` (`1500`, `PaymentCreated`/`PaymentCaptured`/`InvoiceSaved`) completes the draft & revokes the link on settlement; `DraftOrderExpiryJob` expires timed links and releases draft inventory holds.
- **Customer Account Portal & Drop-In Widgets (`ICustomerAccountService`, `ICustomerAddressService`, `CustomerAccountApiController`):**
  - `CustomerAddress.CountyStateCode` (DB entity) maps to canonical `CustomerAddressDto.RegionCode` at the service boundary.
  - `CustomerAccountApiController` intentionally omits `[Authorize]` (returns JSON `401` for SPAs), enforces `IsAnonymized == false` + `CustomerId` IDOR isolation, supports `POST /orders/{invoiceId}/reorder`, and validates same-origin portal return URLs (`ResolveSafeSameOriginReturnUrl`).
  - Drop-in Light-DOM/Shadow-DOM Lit widgets `<merchello-account-portal>` & `<merchello-mini-cart>` build via `npm run build:widgets` → `/App_Plugins/Merchello/js/storefront/{account-portal,mini-cart}.js`. `<merchello-account-portal>` preserves `addressType` on edits, guards mutations with `_busyAction` + inline cancel confirmation, and restricts shipment tracking links to `http:`/`https:` (mirrored server-side in `OrdersRequestMapper`).
- **Custom Order Sub-Statuses & Document Templates:** `CustomOrderStatus` (emits `OrderCustomStatusChangedNotification` / `order.custom_status_changed`), `DocumentTemplate` + `IOrderDocumentRenderer` (PDF/print) + `IOrderExportRenderer` (CSV/XML).

## 6. Headless Catalog & Pluggable Search (`ISearchProvider`, `IProductSearchService`)

- **Storage & Fallback:** `SearchProviderSetting` persists in **standalone table `merchelloSearchProviderSettings`** (NOT TPH `merchelloProviderConfigurations`), encrypted via `IProviderSettingsProtector`, with single-active provider model falling back to `"database"`. `SearchProviderManager` serves reads from an immutable `volatile ProviderSnapshot`, disposes replaced `IDisposable` providers/scopes, and invalidates via dedicated `"search-providers"` tag (not `CacheTags.Search`).
- **Built-In Providers:** `DatabaseSearchProvider` (pushes filtering, SQL paging, grouped SQL facet counts, and narrow price/scoring projections into SQL without SQLite `Min()`/`Max()`) and `LuceneSearchProvider` (in-process BM25 inverted index with single-flight initialization lock, incremental updates, facets, and prefix suggestions).
- **Indexing & Query Invariants:** Indexes **store currency only** (display prices converted on the fly), filters `NoIndex` and `!IsCurrentlyPublished()`, updates incrementally via `SearchIndexNotificationHandler` (`2150`, `Product{Created,Saved,Deleted}`), and powers `StorefrontCatalogApiController` (`/api/merchello/storefront/catalog/{search,search/suggest,...}`, rate-limited at 120 req/min/IP with SQL-pushed paging & grouped collection/type counts in `StorefrontCatalogService`).

## 7. Config Sync & Agency DevOps (`IStoreConfigSyncService`, `uSync`, `Deploy`, `Testing`)

- **Core Config Sync (`IStoreConfigSyncService`, `ConfigSyncApiController`):** Exports/imports zero-PII, zero-secret deterministic store configuration JSON (with dry-run diffs and SHA-256 checksums).
- **`Umbraco.Community.Merchello.uSync` (`MerchelloUSyncComposer`):** Folder sync under `uSync/v17/Merchello/{storeKey}.{json,config}` (`Merchello:uSync` options `Enabled`, `FolderPath`). `MerchelloUSyncLifecycleHandler` injects `IServiceScopeFactory` and resolves scoped `IMerchelloUSyncService` per notification.
- **`Umbraco.Community.Merchello.Deploy` (`MerchelloDeployComposer`):** Programmatic `umb://merchello-store-config/{guid}` UDI artifact connector for Umbraco Cloud/Deploy.
- **`Umbraco.Community.Merchello.Testing`:** Fluent builders (`StoreBuilder`, `CustomerBuilder`, `ProductBuilder`, `BasketBuilder`, `InvoiceBuilder`) + isolated SQLite `InMemoryMerchelloTestHost`.
