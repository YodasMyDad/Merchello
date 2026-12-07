# Merchello 4.x (Umbraco v19 / .NET 11) Enterprise Backend Roadmap

Architectural roadmap capturing the remaining enterprise ecommerce backend capabilities (benchmarked against Shopify / Shopify Plus) targeted for **Merchello 4.x** on **`v19/main`** (**Umbraco v19 / .NET 11**).

See also: [Planned Features Index](README.md), [Architecture](../internal/architecture.md), [Services & APIs](../internal/services-and-apis.md), [Events, Jobs & Caching](../internal/events-jobs-caching.md), [EF Core & Migrations](../internal/ef-core-and-migrations.md), [Backoffice UI](../internal/backoffice-ui.md).

---

## Release Scope & Completed Baseline

### Target Milestone
- **Branch / Version:** `v19/main` -> **Merchello `4.x`** targeting **Umbraco v19** and **.NET 11**.
- **Scope Boundary:** Backend domain models, persistence (SQLite + SQL Server), factories, services, providers, notifications, background jobs, backoffice APIs, headless storefront/M2M APIs, and backoffice Lit UI. Storefront presentation (such as customer account portal views) remains the responsibility of site builders consuming Merchello's backend APIs.

### Already Completed in Merchello `2.x` (`v17/main`) — Do Not Re-Implement
The initial gap audit identified six "half-wired" backend integrity gaps. All six are **already shipped in `2.x`** (`v17/main`) and serve as the baseline for `4.x`:

1. **Manual Payment Capture (`Authorize -> Capture / Void`)** — `PaymentCaptureStatus`, `InvoicePaymentStatus.Authorized`, `CapturePaymentAsync`, `VoidAuthorizationAsync`, provider `VoidPaymentAsync`, backoffice capture/void UI, notifications & handlers.
2. **Inbound Payment Webhook Reconciliation** — `RecordWebhookRefundAsync`, `RecordPaymentDisputeAsync`, `RecordPaymentFailureAsync`, `PaymentDisputeOrderHoldHandler`, and enriched provider webhook handlers (Stripe, Braintree, PayPal, Mollie, Quickpay, Revolut, WorldPay).
3. **`Customer.TaxExempt` & `TaxExemptionNumber` Checkout Wiring** — persisted on `Customer`, surfaced in backoffice UI, flowed through `BasketCalculationService`, `InvoiceService`, and tax providers (`AvalaraTaxProvider`).
4. **Multi-Node / Load-Balanced Background Job Safety** — Umbraco `IServerRoleAccessor` (`SchedulingPublisher` / `Single`) guards in `HostedServiceRuntimeGate` and across all clustered `BackgroundService` jobs.
5. **Anonymous Basket Cleanup Job** — `IBasketCleanupService`, `BasketCleanupService`, and `BasketCleanupJob` purging stale rows from `merchelloBaskets`.
6. **Immutable Inventory Movement Ledger & Stock Operations** — `merchelloInventoryMovements` (`InventoryMovement`, `InventoryMovementType`, `InventoryMovementFactory`), warehouse stock adjustment/transfer/movement-history APIs, and backoffice Inventory tab.

### Companion Blueprints Already in `docs/future/`
The following capabilities already have dedicated architectural blueprints in `docs/future/` and complement (rather than duplicate) this document for the `4.x` cycle:

| Blueprint | Focus |
| --- | --- |
| [gift-cards.md](gift-cards.md) | Digital, physical, and store-credit gift cards (`merchelloGiftCards`, `merchelloGiftCardTransactions`) |
| [subscriptions.md](subscriptions.md) | Provider-managed recurring billing (`merchelloSubscriptions`, `merchelloSubscriptionInvoices`) |
| [returns-rma.md](returns-rma.md) | Line-item RMA workflow, condition grading, restocking, refunds, exchanges (`merchelloReturns*`) |
| [audit-trail.md](audit-trail.md) | Immutable compliance audit trail driven by notifications (`merchelloAuditTrailEntries`) |
| [product-search.md](product-search.md) | Pluggable full-text/faceted product search (`ISearchProvider`, `merchelloSearchProviderSettings`) |
| [rate-limiting-v2.md](rate-limiting-v2.md) | Centralized config-driven HTTP rate limiting + distributed Redis backend |
| [customer-account-portal.md](customer-account-portal.md) | Member-authenticated storefront backend APIs (order history/tracking, saved addresses CRUD, profile, reorder) |

---

## Summary Matrix (30 Capabilities)

| # | Domain | Capability | Current Codebase Status (Verified on `v17/main`) | Priority Wave |
| --- | --- | --- | --- | --- |
| 1 | Pricing & Markets | Multi-Store / Multi-Site / Multi-Brand | `MerchelloStore.StoreKey` hardcoded `"default"` singleton | Wave 1 (Foundation) |
| 2 | Pricing & Markets | Markets & Fixed Multi-Currency Price Lists | Live FX conversion only (`IExchangeRateCache`) | Wave 2 |
| 3 | Pricing & Markets | Tax-Inclusive Catalog Pricing (VAT/GST Gross Base) | DB prices are NET-only; `StripeTaxProvider` hardcodes `exclusive` | Wave 2 |
| 4 | Pricing & Markets | Multi-Language Catalog, Routing & Emails | Single-language entities, `ProductContentFinder`, and emails | Wave 2 |
| 5 | Pricing & Markets | Cross-Border Duties & Import Taxes (DDP / Landed Cost) | `Product.HsCode` exists; no `CountryOfOrigin` or duties engine | Wave 3 |
| 6 | Catalog | Product Status (`Draft`/`Active`/`Archived`) & Scheduled Publishing | Only variant-level `AvailableForPurchase`/`CanPurchase` | Wave 1 |
| 7 | Catalog | Automated / Smart Collections | `ProductCollection` is manual assignment only | Wave 2 |
| 8 | Catalog | Product Bundles / Kits / Multipacks | No bundle/BOM entity or component stock deduction | Wave 2 |
| 9 | Catalog | First-Class Product Tags & Vendor, Cloning & Bulk Edit | Tags/Vendor only in `ExtendedData`; no clone/bulk APIs | Wave 1 |
| 10 | Catalog | Automatic 301 URL Redirects & Virtual Product Sitemap | Updating `ProductRoot.RootUrl` causes 404s; no product sitemap | Wave 1 |
| 11 | Inventory | Extended Inventory States (`Incoming`/`Unavailable`) & Cycle Counts | `Stock` + `ReservedStock` + `merchelloInventoryMovements` live (`2.x`) | Wave 2 |
| 12 | Inventory | Backorders & Pre-Orders ("Continue Selling Out of Stock") | `OrderStatus.AwaitingStock` enum exists (`DbSeeder`-only) | Wave 1 |
| 13 | Inventory | Purchase Orders (Inbound Supplier Replenishment) | `Supplier`, `ReorderPoint`, `ReorderQuantity` exist; no PO workflow | Wave 2 |
| 14 | Inventory | Local Pickup (BOPIS / Click & Collect) & Local Delivery | Flat-rate and parcel shipping carriers only | Wave 2 |
| 15 | Orders & Fulfilment | True Draft Orders / Quotes | `CreateManualOrderAsync` creates live `Invoice` + `Order` immediately | Wave 1 |
| 16 | Orders & Fulfilment | In-House Shipping Label Purchase, Customs & Carrier Tracking Sync | Shipping providers quote rates only (`IShippingProvider`) | Wave 2 |
| 17 | Orders & Fulfilment | Printable Backoffice Documents (Invoice PDFs, Packing Slips, Pick Lists) | `IPdfService` only used for Statements & email attachments | Wave 1 |
| 18 | Orders & Fulfilment | Order Tags, Archiving, Bulk Actions, Holds & Warehouse Reassignment | No order tags, archive state, bulk ops, hold reasons, or rerouting | Wave 1 |
| 19 | Orders & Fulfilment | Checkout Order Notes, Gift Messages & Free-Text Line-Item Properties | `ShipBobFulfilmentProvider` reads `ExtendedData` keys; no first-class fields | Wave 2 |
| 20 | Discounts & Credits | Bulk Unique Single-Use Coupon Code Sets | `Discount.Code` holds a single code per discount | Wave 1 |
| 21 | Discounts & Credits | Tiered / Volume Discounts | Single threshold/value per discount | Wave 2 |
| 22 | Discounts & Credits | First-Order Eligibility & Channel/Market Scoping | Customer/segment eligibility only | Wave 2 |
| 23 | Discounts & Credits | Native Store Credit Wallet | Only planned as `GiftCardType.StoreCredit` in `gift-cards.md` | Wave 2 |
| 24 | Enterprise / Plus | Granular Role-Based Access Control (RBAC) | Single `SectionAccessMerchello` policy across all endpoints | Wave 1 (Foundation) |
| 25 | Enterprise / Plus | GDPR / Privacy Compliance & Customer Lifecycle Ops | No DSAR export, erasure/anonymize, merge, or `POST`/`DELETE` customer | Wave 1 |
| 26 | Enterprise / Plus | Enterprise B2B (Companies, Price Lists/MOQ, Credit Holds, VAT, Deposits) | Customer-level terms + soft `CreditLimit` + `TaxExempt` (`2.x`) | Wave 3 |
| 27 | Enterprise / Plus | Fraud Prevention & Risk Rules Engine | `Payment.RiskScore` & `Customer.IsFlagged` stored; dispute hold only | Wave 2 |
| 28 | Enterprise / Plus | Financial & Operational Reporting Depth + Exports | 6 high-level endpoints in `ReportingApiController` | Wave 1 |
| 29 | Enterprise / Plus | Scoped M2M API Keys, Headless Storefront Catalog API & Growth Hooks | OpenIddict backoffice auth only; `StorefrontApiController` has no catalog browse | Wave 2 |
| 30 | Enterprise / Plus | Merchant Workflow Automation Engine (Shopify Flow Equivalent) | 150+ domain notifications & `IMerchelloAction` exist; no rule engine | Wave 3 |

---

## Part 1: Pricing, Markets & Internationalization

### 1.1 Multi-Store / Multi-Site / Multi-Brand
- **Current State:** `src/Merchello.Core/Settings/Models/MerchelloStore.cs` is persisted as a single row with `StoreKey = "default"`, and `IMerchelloStoreSettingsService` resolves a single store configuration.
- **Target Architecture (`4.x`):**
  - Remove the singleton constraint on `merchelloStores`; allow multiple `MerchelloStore` records each identified by `Id` and unique `StoreKey` (`"uk-brand"`, `"us-brand"`, `"b2b-wholesale"`).
  - Add `MerchelloStoreDomain` bindings mapping Umbraco root content node keys (`UmbracoRootKey`) and/or hostnames/cultures to a `StoreId`.
  - Introduce ambient `IStoreContext` (resolved via middleware from Umbraco `IPublishedRequest` / hostname / explicit `X-Merchello-Store` header for headless/M2M callers, defaulting to the primary store).
  - Scope per store: currency, default shipping country, invoice number prefix/sequence, policies, checkout branding/terms, email sender/templates, enabled payment/shipping/tax provider configurations, optional catalog/collection visibility, and default warehouses.
  - Persist `StoreId` on `Basket`, `Invoice`, `Order`, `AbandonedCheckout`, `Discount`, and `OutboundDelivery` (defaulting legacy rows to the migrated `"default"` store).
  - Update `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync(Guid? storeId = null)` and partition cache keys/tags by `StoreId`.

### 1.2 Markets & Fixed Multi-Currency Price Lists
- **Current State:** Multi-currency converts store-currency prices dynamically via live FX rates (`IExchangeRateCache` + `StorefrontContextService`) and locks `PricingExchangeRate` on invoice creation.
- **Target Architecture (`4.x`):**
  - Add `Market` (`Id`, `StoreId`, `Name`, `CurrencyCode`, `IsPrimary`, `CountryCodes` / `MarketCountry` join table, `PercentageAdjustment`, `RoundingRule` e.g. `None`, `NearestWhole`, `Dot99`, `Dot95`, `CatalogMode`).
  - Add `PriceList` & `PriceListEntry` (`PriceListId`, `ProductId`, `CurrencyCode`, `Price`, `CompareAtPrice?`, `MinQuantity?`) attached to a `Market` (and reusable by B2B Companies in [Section 6.3](#63-enterprise-b2b-companies-catalogs-credit-enforcement-vat--deposits)).
  - **Resolution Precedence (Single Source of Truth):**
    1. Explicit B2B Company/Customer `PriceListEntry` for `(ProductId, CurrencyCode)`
    2. Explicit Market `PriceListEntry` for `(ProductId, MarketId)`
    3. Store base price adjusted by `Market.PercentageAdjustment`, multiplied by FX rate, and passed through `Market.RoundingRule`
  - Preserve Merchello's multi-currency invariant: when charging from a fixed market price, lock both the presentment amount and the effective FX rate (`PricingExchangeRate`) to compute `*InStoreCurrency` reporting fields accurately.
  - Support market-level catalog availability (exclude specific `ProductRoot` / `ProductCollection` items from specific markets).

### 1.3 Tax-Inclusive Catalog Pricing (VAT / GST-Included Base Prices)
- **Current State:** All product prices in DB are **NET (tax-exclusive)**. `DisplayPricesIncTax` multiplies NET × applicable tax rate for display only, and `src/Merchello.Core/Tax/Providers/BuiltIn/StripeTaxProvider.cs` hardcodes `tax_behavior = "exclusive"`.
- **Target Architecture (`4.x`):**
  - Add `PricesIncludeTax` (`bool`, default `false` for backward compatibility) to `MerchelloStore` and per-`Market` override, clearly separated from `DisplayPricesIncTax`.
  - Extend `ITaxCalculationService` and `ITaxOrchestrationService` with canonical tax back-out math:
    - Same-jurisdiction / fixed-gross mode: `net = Round(gross / (1 + rate))`, `tax = gross - net` (preserving exact catalog gross price with penny-accurate line reconciliation).
    - EU/UK dynamic cross-border VAT mode (optional store toggle): strip home-country VAT (`baseNet = catalogGross / (1 + homeRate)`), then apply destination-country VAT (`destGross = baseNet * (1 + destRate)`).
  - Pass `PricesIncludeTax` into `TaxCalculationRequest` so external providers configure inclusive mode (`tax_behavior = "inclusive"` in `StripeTaxProvider`, `taxIncluded = true` in Avalara/TaxJar).
  - Ensure discounts, shipping tax (`CalculateProportionalShippingTax`), order edits, and invoice recalculation all honor `Invoice.PricesIncludeTax` locked at invoice creation.

### 1.4 Multi-Language Catalog, Routing & Transactional Emails
- **Current State:** `ProductRoot`, `ProductOption`, `ProductOptionValue`, `ProductCollection`, `ProductFilterGroup`, `ProductFilter`, `ShippingOption`, `src/Merchello/Routing/ProductContentFinder.cs`, and `src/Merchello.Core/Email/Models/EmailConfiguration.cs` store single-culture strings only.
- **Target Architecture (`4.x`):**
  - Add normalized translation tables keyed by `(EntityId, Culture)` (validated against Umbraco's configured languages via `ILocalizationService`), e.g.:
    - `ProductRootTranslation` (`RootName`, `RootUrl`, `MetaTitle`, `MetaDescription`, `PageTitle`, `Description`, `ExtendedPropertiesJson`)
    - `ProductOptionTranslation`, `ProductOptionValueTranslation`, `ProductCollectionTranslation`, `ProductFilterTranslation`, `ShippingOptionTranslation`
  - Update `ProductContentFinder` to match culture-prefixed URLs (e.g., `/fr/produits/veste-bleue` and `/en/products/blue-jacket`) and fall back gracefully to the store default culture.
  - Capture `Culture` (e.g. `"en-GB"`, `"de-DE"`) on `Basket`, `Invoice`, and `Customer.PreferredCulture`.
  - Add `EmailConfigurationTranslation` (`EmailConfigurationId`, `Culture`, `Subject`, `BodyTemplate`) so `IEmailService` automatically renders transactional emails (order confirmation, shipping, abandoned checkout, invoice reminders) in the customer's checkout culture with fallback to default.

### 1.5 Cross-Border Duties & Import Taxes (DDP / Landed Cost)
- **Current State:** `src/Merchello.Core/Products/Models/Product.cs` already stores `HsCode`, but lacks `CountryOfOrigin` and there is no duties/tariffs calculation at checkout.
- **Target Architecture (`4.x`):**
  - Add `CountryOfOrigin` (`string(2)?`, ISO-3166-1 alpha-2) to `ProductRoot` (default) and `Product` (variant override), surfaced in backoffice and Shopify DataSync.
  - Introduce pluggable `ILandedCostProvider` discovered via `ExtensionManager` (supporting providers such as Avalara Cross-Border, Zonos, EasyPost/DHL Landed Cost, plus a built-in table/rate fallback).
  - Add `Incoterms` (`DAP` vs `DDP`) configuration per `Market` / shipping zone.
  - When `DDP` is active for an international destination, calculate duties, import VAT/GST, and brokerage fees inside `ICheckoutService.CalculateBasketAsync()`, store structured `DutyAmount` / `ImportTaxAmount` / `DutyAmountInStoreCurrency` on `Invoice` (plus dedicated duty `LineItemType.Duty` if itemized), and pass landed-cost declarations to customs label generators ([Section 4.2](#42-in-house-shipping-label-purchase-customs-forms--carrier-tracking-sync)) and 3PL providers.

---

## Part 2: Catalog & Merchandising

### 2.1 Product Lifecycle Status (`Draft` / `Active` / `Archived`) & Scheduled Publishing
- **Current State:** `src/Merchello.Core/Products/Models/ProductRoot.cs` has no root lifecycle status or publish schedule; only variant-level `AvailableForPurchase` / `CanPurchase` flags exist.
- **Target Architecture (`4.x`):**
  - Add `ProductStatus` enum (`Draft = 0`, `Active = 10`, `Archived = 20`) plus `PublishAtUtc` (`DateTime?`) and `UnpublishAtUtc` (`DateTime?`) to `ProductRoot`.
  - Enforce status visibility across storefront routing (`ProductContentFinder`), storefront catalog APIs, product feeds (`GoogleProductFeedGenerator`), search indexing, and UCP catalogs (only `Active` products within their publish window are publicly visible/purchasable).
  - Add a `SchedulingPublisher`-guarded `ProductPublishingScheduleJob` (`BackgroundService` + `HostedServiceRuntimeGate`) that transitions due products and publishes `ProductStatusChangedNotification` so search indexes, caches, and product feeds refresh automatically.

### 2.2 Automated / Smart Collections
- **Current State:** `src/Merchello.Core/Products/Models/ProductCollection.cs` only supports manual product membership.
- **Target Architecture (`4.x`):**
  - Extend `ProductCollection` with `CollectionType` (`Manual = 0`, `Automated = 10`), `RuleMatchMode` (`All = 0`, `Any = 10`), and `CollectionRule` rows (`Field`: `Price`, `CompareAtPrice`, `OnSale`, `InStock`, `Tag`, `Vendor`, `ProductType`, `Title`, `DateCreated`; `Operator`: `Equals`, `NotEquals`, `GreaterThan`, `LessThan`, `Contains`, `StartsWith`; `Value`).
  - Materialize automated membership into the existing collection join table (tagging rows as system-managed) so storefront collection queries remain O(1) indexed joins without dynamic predicate evaluation at request time.
  - Refresh affected smart collections incrementally on `ProductSavedNotification`, `InventoryAdjustedNotification`, and `ProductStatusChangedNotification`, plus a periodic reconciliation pass in a `SchedulingPublisher` background job.

### 2.3 Product Bundles / Kits / Multipacks
- **Current State:** No native bundle/BOM model exists; add-ons (`ProductOption.IsVariant = false`) adjust price/SKU textually without linking to separate tracked inventory SKUs.
- **Target Architecture (`4.x`):**
  - Add `IsBundle` (`bool`) and `BundleFulfilmentMode` (`PrePacked = 0`, `ExplodeComponents = 10`) on `Product`, plus `ProductBundleComponent` (`BundleProductId`, `ComponentProductId`, `Quantity`, `SortOrder`).
  - **Availability Calculation:** For `ExplodeComponents` bundles, compute available stock dynamically at each warehouse as `min(floor(componentAvailable / component.Quantity))` across all tracked components; enforce warehouse eligibility where all components are fulfillable (or split cleanly via grouping strategy).
  - **Atomic Inventory Lifecycle:** Extend `IInventoryService` (`ReserveStockAsync`, `AllocateStockAsync`, `ReleaseReservationAsync`, `ReverseAllocationAsync`) to atomically mutate every component's `ProductWarehouse` row and emit linked `InventoryMovement` entries referencing the bundle `LineItemId`.
  - **COGS & Fulfilment:** Roll up component `CostOfGoods` onto the bundle `LineItem.CostInStoreCurrency`, and emit either a single SKU or component pick lines onto packing slips and 3PL submissions based on `BundleFulfilmentMode`.

### 2.4 First-Class Product Tags & Vendor, Product Cloning & Bulk Editing
- **Current State:** Tags and Vendor exist only as unindexed CSV/string entries inside `ExtendedData`; `src/Merchello/Controllers/ProductsApiController.cs` has no product clone or bulk edit endpoints.
- **Target Architecture (`4.x`):**
  - Promote `Vendor` (`string(200)?`, indexed) to a first-class column on `ProductRoot` (backfilling from `ExtendedData["Vendor"]` / `ExtendedData["VendorId"]` in migration) and add normalized `ProductTag` + `ProductRootTag` join tables (mirroring `Customer.Tags` ergonomics with indexed queries for smart collections, filtering, and vendor grouping).
  - **Product Cloning:** `POST /umbraco/api/v1/products/{id:guid}/clone` (`IProductService.CloneProductAsync`) — deep-clones `ProductRoot`, options, option values, variants, default/override packages, warehouse links (with optional zeroed stock), collections, and media references; creates the clone in `ProductStatus.Draft` with unique SKU suffixes and slug.
  - **Bulk Editing:** `POST /umbraco/api/v1/products/bulk-edit` supporting synchronous batch updates (up to e.g. 200 items) or queued background execution for larger selections: percentage/fixed price adjustment, compare-at price, status change, tax group, vendor, add/remove tags, add/remove collections, and warehouse assignment.

### 2.5 Automatic 301 URL Redirects & Virtual Product Sitemap
- **Current State:** Editing `ProductRoot.RootUrl` breaks inbound links with 404s; virtual product routes handled by `ProductContentFinder` are excluded from standard Umbraco content sitemaps.
- **Target Architecture (`4.x`):**
  - Add `UrlRedirect` table (`Id`, `StoreId`, `Culture?`, `SourcePath` unique-indexed per store/culture, `TargetPath`, `StatusCode` default `301`, `ProductRootId?`, `IsAutomatic`, `DateCreatedUtc`).
  - On `ProductSavedNotification`, when `RootUrl` (or a localized slug) changes, automatically insert a `301` redirect from old path -> new path, flatten redirect chains (`A -> B` + `B -> C` becomes `A -> C`), and prevent self/circular loops.
  - Register a lightweight redirect middleware / fallback check in `ProductContentFinder` (cached via `ICacheService`) plus backoffice CRUD + CSV import/export for manual redirects.
  - Add `IProductSitemapService` and a public XML sitemap endpoint (`/sitemap-products.xml`, supporting sitemap index pagination at 50,000 URLs and `hreflang` alternates for multi-language) filtering out `Draft`/`Archived` and `NoIndex = true` products.

---

## Part 3: Inventory & Warehouse Operations

### 3.1 Extended Inventory States (`Incoming` / `Unavailable`) & Cycle Count Workflows
- **Current State:** `src/Merchello.Core/Products/Models/ProductWarehouse.cs` tracks `Stock` and `ReservedStock`. The immutable ledger (`merchelloInventoryMovements`, `InventoryMovement`, `InventoryMovementType`) and warehouse stock adjustment/transfer APIs & UI **already shipped in `2.x` (`v17/main`)**.
- **Target Architecture (`4.x`):**
  - Expand `ProductWarehouse` with first-class state columns aligned with Shopify's inventory model:
    - `OnHand` (`Stock` — physical sellable + reserved units)
    - `Committed` (`ReservedStock` — reserved by active unshipped orders)
    - `Available` (computed: `Stock - ReservedStock`)
    - `IncomingStock` (`int` — sum of open unreceived Purchase Order quantities; see [Section 3.3](#33-purchase-orders-inbound-supplier-replenishment))
    - `UnavailableDamaged`, `UnavailableQualityControl`, `UnavailableSafetyStock`, `UnavailableOther` (or a normalized `InventoryUnavailableBucket` table per `(ProductId, WarehouseId, Reason)`).
  - Add structured `InventoryAdjustmentReason` enum (`CycleCount`, `Damaged`, `Shrinkage`, `Restock`, `Transfer`, `Return`, `PurchaseOrderReceipt`, `BundleAssembly`, `Other`) and optional `InventoryMovementType` values (`MovedToUnavailable`, `ReleasedFromUnavailable`, `PurchaseOrderReceived`, `CycleCountReconciled`).
  - Add **Cycle Count / Stocktake Sessions** (`InventoryCountSession` + `InventoryCountLine`): snapshot expected on-hand counts for a warehouse/bin/filter, enter counted quantities (or import barcode CSV), review variance report (units + valuation delta), and post atomic adjustment movements on approval.

### 3.2 Backorders & Pre-Orders ("Continue Selling When Out of Stock")
- **Current State:** `src/Merchello.Core/Accounting/Models/OrderStatus.cs` already defines `OrderStatus.AwaitingStock = 10`, but only `DbSeeder` sets it; `ProductWarehouse` enforces `Stock - ReservedStock >= qty` with no backorder override.
- **Target Architecture (`4.x`):**
  - Add `AllowBackorder` (`bool`, default `false`) and `BackorderLimit` (`int?`, null = unlimited) to `ProductWarehouse` (with a `Product`/`ProductRoot` default), plus `IsPreOrder` (`bool`) and `ExpectedReleaseDateUtc` (`DateTime?`) on `Product`.
  - Update warehouse selection and `IInventoryService.ReserveStockAsync()` so variants with `AllowBackorder = true` can reserve beyond `Stock` (up to `BackorderLimit`), allowing `Available = Stock - ReservedStock` to go negative while recording accurate `InventoryMovement` entries.
  - Route orders containing backordered/pre-order items to `OrderStatus.AwaitingStock` automatically on creation, displaying expected ship/release dates in storefront availability responses and confirmation emails.
  - When stock is replenished (via manual adjustment, transfer, or Purchase Order receipt), automatically evaluate oldest `AwaitingStock` orders (FIFO) and promote newly satisfied orders to `OrderStatus.ReadyToFulfill` (firing `OrderStatusChangedNotification`).

### 3.3 Purchase Orders (Inbound Supplier Replenishment)
- **Current State:** `Supplier`, `ProductWarehouse.ReorderPoint`, and `ProductWarehouse.ReorderQuantity` exist, along with low-stock threshold fallbacks, but there is no inbound PO workflow.
- **Target Architecture (`4.x`):**
  - Add `PurchaseOrder` (`Id`, `PoNumber` unique, `SupplierId`, `DestinationWarehouseId`, `Status`: `Draft`, `Ordered`, `PartiallyReceived`, `Received`, `Cancelled`; `CurrencyCode`, `PaymentTerms`, `ExpectedArrivalUtc`, `ReferenceNumber`, `ShippingCost`, `CustomsCost`, `Notes`, `DateCreatedUtc`, `DateOrderedUtc`, `DateClosedUtc`).
  - Add `PurchaseOrderLineItem` (`PurchaseOrderId`, `ProductId`, `SupplierSku`, `QuantityOrdered`, `QuantityReceived`, `QuantityRejected`, `UnitCost`, `TaxRate`, `LandedUnitCost`).
  - Lifecycle:
    - Submitting (`Draft -> Ordered`) increments `ProductWarehouse.IncomingStock` and optionally emails a generated PO PDF (`IPdfService`) to the supplier.
    - Receiving (partial or full) decrements `IncomingStock`, increments `Stock`, records `InventoryMovement` (`PurchaseOrderReceived`, `ReferenceType = "PurchaseOrder"`), updates weighted-average / latest `Product.CostOfGoods` (optional toggle), and triggers FIFO backorder promotion ([Section 3.2](#32-backorders--pre-orders-continue-selling-when-out-of-stock)).
  - Add a **Low-Stock Reorder Suggestions** endpoint grouping variants at or below `ReorderPoint` by `Supplier` + `Warehouse` to generate draft POs in one click.

### 3.4 Local Pickup (BOPIS / Click & Collect) & Local Delivery
- **Current State:** Shipping supports flat-rate rules and live parcel carriers only.
- **Target Architecture (`4.x`):**
  - Extend `Warehouse` with local fulfilment settings: `AllowLocalPickup` (`bool`), `PickupInstructions`, `ExpectedReadyTimeLabel` (e.g., `"Usually ready in 2 hours"`), `PickupOperatingHoursJson`, plus `AllowLocalDelivery` (`bool`), `LocalDeliveryRadiusKm` / `LocalDeliveryPostalCodes`, `LocalDeliveryFee`, `LocalDeliveryMinOrderAmount`, and optional delivery slot windows.
  - Expose pickup/local-delivery options through `IShippingService.GetShippingOptionsForBasket()` using stable selection keys (`pickup:{warehouseId}`, `local:{warehouseId}`), verifying every basket item is in stock at the chosen pickup location.
  - Add `OrderStatus.ReadyForPickup` (or `ShipmentType` = `Parcel | LocalPickup | LocalDelivery` with `ShipmentStatus.ReadyForPickup` / `PickedUp`) + `"Ready for Pickup"` email topic and staff pickup confirmation action (recording pickup timestamp and collector verification note).

---

## Part 4: Orders, Drafts & Fulfilment

### 4.1 True Draft Orders / Quotes
- **Current State:** `POST /umbraco/api/v1/orders/manual` (`OrdersApiController.CreateManualOrderAsync`) creates a live `Invoice` + `Order` immediately, polluting active order lists and reserving stock permanently.
- **Target Architecture (`4.x`):**
  - Add `DraftOrder` + `DraftOrderLineItem` entities (`Id`, `StoreId`, `DraftNumber` e.g. `DRF-0001`, `Status`: `Open`, `InvoiceSent`, `Completed`, `Expired`, `Cancelled`; `CustomerId?`, `CompanyId?`, billing/shipping addresses, `CurrencyCode`, `TaxExempt`, custom/catalog line items, manual shipping/discount overrides, `ReserveInventoryUntilUtc?`, `ExpiresAtUtc?`, `PurchaseOrderNumber?`, `PaymentTermsDays?`, `ConvertedInvoiceId?`, `Notes`).
  - Support optional time-bounded inventory holds (`ReserveInventoryUntilUtc`) automatically released by a `SchedulingPublisher` background job upon expiry.
  - Generate shareable **Quote PDF** (`IPdfService`) and **Hosted Draft Checkout / Payment Link** allowing the customer to review/edit shipping, pay online (or submit with Net Terms), and atomically convert the draft into a live `Invoice` + `Order` (`Invoice.Source = Constants.InvoiceSources.Draft`), copying locked FX rates, line items, and reservations seamlessly.

### 4.2 In-House Shipping Label Purchase, Customs Forms & Carrier Tracking Sync
- **Current State:** EasyPost, Shipmondo, FedEx, UPS, and DHL providers implement rate quoting (`IShippingProvider`) only; merchants fulfilling in-house (without a 3PL) cannot purchase labels or sync carrier tracking automatically.
- **Target Architecture (`4.x`):**
  - Introduce optional capability interfaces implemented by shipping providers (avoiding breaking `IShippingProvider`):
    - `IShippingLabelProvider`: `PurchaseLabelAsync(PurchaseLabelRequest)`, `VoidLabelAsync(VoidLabelRequest)`, `GetSupportedLabelFormats()` (`PDF`, `ZPL`, `PNG`).
    - `IShippingTrackingProvider`: `GetTrackingStatusAsync(...)` and inbound webhook parsing (`ParseTrackingWebhookAsync(...)`) for carrier events (EasyPost/Shipmondo/FedEx/UPS/DHL webhooks).
  - Persist `LabelUrl` / `LabelDocumentKey`, `LabelFormat`, `LabelCost`, `LabelCostCurrency`, `ProviderShipmentId`, `LabelVoidedUtc`, and `CustomsDeclarationUrl` on `Shipment`.
  - Auto-populate commercial invoices / CN22 / CN23 customs payloads using `Product.HsCode`, `Product.CountryOfOrigin`, `Weight`, and line-item values.
  - Wire carrier tracking updates (`InTransit`, `OutForDelivery`, `Delivered`, `Exception`) into `IShipmentService` to update `ShipmentStatus`, transition fully delivered orders to `OrderStatus.Completed`, and trigger customer delivery/exception email notifications.

### 4.3 Printable Backoffice Documents (Invoice PDFs, Packing Slips, Warehouse Pick Lists)
- **Current State:** `src/Merchello.Core/Shared/Services/Interfaces/IPdfService.cs` is only used by `StatementService` and email attachments; `src/Merchello/Controllers/OrdersApiController.cs` exposes no PDF document download or batch-print endpoints.
- **Target Architecture (`4.x`):**
  - Add dedicated document builders implementing a pluggable `IOrderDocumentRenderer` (default QuestPDF implementation via `IPdfService`, overridable by agency themes):
    - **Customer Invoice / Tax Receipt PDF** (VAT/tax breakdown, store logo/address/tax ID, payment summary, PO number, reverse-charge legal text when applicable).
    - **Packing Slip PDF** (item SKUs, variants, custom line-item properties, gift message; automatically hides prices when `Invoice.IsGift == true`).
    - **Warehouse Pick List PDF** (single-order or consolidated multi-order batch pick list grouped by warehouse/SKU with total pick quantities and barcodes).
  - Endpoints on `OrdersApiController`:
    - `GET /umbraco/api/v1/orders/{invoiceId:guid}/invoice-pdf`
    - `GET /umbraco/api/v1/orders/{orderId:guid}/packing-slip-pdf`
    - `POST /umbraco/api/v1/orders/batch-print` (`DocumentType`: `Invoice | PackingSlip | PickList`, `Ids[]`) returning a merged printable PDF.

### 4.4 Order Tags, Archiving, Bulk Order Operations, Fulfilment Holds & Warehouse Reassignment
- **Current State:** Unlike `Customer`, `Invoice`/`Order` lack tags, archive flags, bulk action endpoints, structured hold reasons, and post-order warehouse rerouting.
- **Target Architecture (`4.x`):**
  - Add `Tags` (`List<string>` JSON or normalized join table), `IsArchived` (`bool`), and `ArchivedAtUtc` (`DateTime?`) to `Invoice`, with default list filtering (`IncludeArchived = false`) and auto-archive option on paid + completed orders.
  - Add structured `OrderHoldReason` (`FraudReview`, `PaymentDispute`, `CreditLimitExceeded`, `InventoryShortage`, `AddressVerification`, `CustomerRequest`, `Manual`) + `HoldReasonNotes` + `HoldReleasedBy` / `HoldReleasedAtUtc` on `Order`, unifying `PaymentDisputeOrderHoldHandler` (`2.x`), Fraud Engine, and B2B Approval Holds.
  - Add bulk operational endpoints (`POST /umbraco/api/v1/orders/bulk/*`): bulk tag/untag, bulk archive/unarchive, bulk mark-fulfilled (for simple/local shipments), bulk cancel, and bulk print.
  - **Warehouse Reassignment / Split:** `POST /umbraco/api/v1/orders/{orderId:guid}/reassign-warehouse` — moves all or selected unfulfilled line items to a target warehouse (splitting into a new `Order` under the same `Invoice` when partial), atomically releasing reservations at the source warehouse and reserving at the target warehouse with correlated `InventoryMovement` records.

### 4.5 Checkout Order Notes, Gift Messages & Free-Text Line-Item Properties
- **Current State:** `src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobFulfilmentProvider.cs` checks `ExtendedData` for `"GiftMessage"` and `"CustomerNotes"`, yet checkout has no first-class fields for them, and `src/Merchello.Core/Products/Models/ProductOption.cs` only supports fixed predefined option values.
- **Target Architecture (`4.x`):**
  - Promote `CustomerNote` (`string(2000)?`), `DeliveryInstructions` (`string(1000)?`), `IsGift` (`bool`), and `GiftMessage` (`string(1000)?`) as first-class fields on `Basket`, `CheckoutSession`, and `Invoice` (with store settings toggles to show/hide each field at checkout); flow them directly into packing slips, emails, and 3PL fulfilment payloads.
  - Extend `ProductOption` with `OptionInputType` (`Select = 0`, `Text = 10`, `TextArea = 20`, `Date = 30`, `Number = 40`, `FileUpload = 50`) plus validation metadata (`IsRequired`, `MaxLength`, `ValidationRegex`, `AllowedFileExtensions`, `MaxFileSizeBytes`).
  - Store validated customer inputs as typed `LineItemCustomProperty` entries on basket/order `LineItem`s (with server-side sanitization and safe media/blob storage for uploads), ensuring distinct custom inputs do not merge identical SKU basket lines unintentionally.

---

## Part 5: Discounts, Credits & Promotions

### 5.1 Bulk Unique Single-Use Coupon Code Sets
- **Current State:** `src/Merchello.Core/Discounts/Models/Discount.cs` stores a single `Code` string per discount campaign.
- **Target Architecture (`4.x`):**
  - Add `DiscountCodeMode` (`SingleCode = 0`, `UniqueCodeSet = 10`) on `Discount` and a child `DiscountCode` table (`Id`, `DiscountId`, `BatchId`, `Code` unique-indexed case-insensitively, `IsRedeemed`, `RedeemedAtUtc?`, `RedeemedByCustomerId?`, `RedeemedInvoiceId?`, `ExpiresAtUtc?`, `DateCreatedUtc`).
  - Build a high-throughput batch code generator (`POST /umbraco/api/v1/discounts/{id:guid}/codes/generate`) supporting 1,000–100,000+ cryptographically random codes (configurable prefix, length, alphabet excluding ambiguous chars `0/O/1/I/L`), plus CSV import and streaming CSV export.
  - Enforce single-use atomicity during invoice creation via conditional SQL update (`WHERE IsRedeemed = 0`) inside the `EFCoreScope` transaction so concurrent checkouts cannot redeem the same code twice.

### 5.2 Tiered / Volume Discounts
- **Current State:** Each `Discount` supports one minimum requirement and one value rule.
- **Target Architecture (`4.x`):**
  - Add `DiscountTier` child collection (`DiscountId`, `MinQuantity?`, `MinSubTotal?`, `ValueType`: `Percentage | FixedAmount | FixedUnitPrice`, `Value`, `SortOrder`) evaluated by `IDiscountEngine`.
  - Automatically apply the highest qualifying tier per basket/line item (e.g., Buy 2+ -> 10% off, Buy 5+ -> 20% off; or Spend £100 -> £10 off, Spend £200 -> £30 off).
  - Return `NextTierHint` metadata (`RequiredQuantityDelta` / `RequiredAmountDelta`, `NextTierValue`) in basket/storefront calculation DTOs so storefronts can render progress bars without duplicating discount math.

### 5.3 First-Order Eligibility & Channel/Market Scoping
- **Current State:** Discount eligibility supports all customers, customer segments, or specific customers, with no first-order check or channel/market restrictions.
- **Target Architecture (`4.x`):**
  - Add `FirstOrderOnly` (`bool`) eligibility rule to `Discount`: validate that neither the authenticated `CustomerId` nor the normalized checkout email (and optionally normalized shipping address hash for anti-abuse) has any prior non-cancelled, non-draft `Invoice`.
  - Add `AllowedChannels` (`List<string>` matching `Constants.InvoiceSources`: `web`, `ucp`, `pos`, `api`, `mobile`), `AllowedStoreIds`, and `AllowedMarketIds` scoping lists evaluated inside `IDiscountEngine`.

### 5.4 Native Store Credit Wallet
- **Current State:** Store credit is currently only scoped as a gift-card subtype (`GiftCardType.StoreCredit`) in [gift-cards.md](gift-cards.md).
- **Target Architecture (`4.x`):**
  - Add first-class `StoreCreditAccount` (`Id`, `StoreId`, `CustomerId`, `CurrencyCode`, `Balance`, `RowVersion`, unique on `(StoreId, CustomerId, CurrencyCode)`) and immutable `StoreCreditTransaction` ledger (`AccountId`, `TransactionType`: `Grant`, `RefundCredit`, `CheckoutDebit`, `CheckoutReversal`, `ManualAdjustment`, `Expiry`; `Amount`, `BalanceAfter`, `ExpiresAtUtc?`, `RemainingAmount?`, `InvoiceId?`, `ReturnId?`, `Reason`, `ActorName`, `DateCreatedUtc`).
  - Support FIFO consumption of expiring credit grants first, scheduled expiry sweep (`SchedulingPublisher` job), one-click balance application during authenticated checkout (no coupon code required, treated as tender reduction after tax — or configurable per jurisdiction), and direct integration with [returns-rma.md](returns-rma.md) refund-to-store-credit.

---

## Part 6: Enterprise / Shopify Plus Backend Capabilities

### 6.1 Granular Role-Based Access Control (RBAC)
- **Current State:** `src/Merchello/Authorization/MerchelloAuthorizationPolicies.cs` defines a single all-or-nothing policy (`SectionAccessMerchello`). Any backoffice user with Merchello section access can issue unlimited refunds, export customer PII, delete orders, and edit payment/tax provider credentials.
- **Target Architecture (`4.x`):**
  - Define granular commerce permission constants mapped to Umbraco User Groups (persisted in `MerchelloRolePermission` keyed by Umbraco `UserGroupKey` + optional `StoreId` scope):
    - **Catalog:** `catalog.read`, `catalog.write`, `catalog.delete`, `catalog.pricing.write`, `catalog.inventory.adjust`
    - **Orders & Fulfilment:** `orders.read`, `orders.create`, `orders.edit`, `orders.cancel`, `orders.delete`, `fulfilment.manage`, `fulfilment.labels.purchase`
    - **Payments:** `payments.capture`, `payments.void`, `payments.refund` + **`MaxRefundAmountInStoreCurrency`** per group (requiring supervisor approval or higher role above cap)
    - **Discounts & Marketing:** `discounts.read`, `discounts.write`, `upsells.write`, `feeds.manage`
    - **Customers & Privacy:** `customers.read`, `customers.write`, `customers.export_pii`, `customers.gdpr_erase`
    - **Reporting & Audit:** `reports.read`, `reports.financial.read`, `audit.read`
    - **Settings & Integrations:** `settings.store.write`, `settings.providers.write`, `settings.webhooks.write`, `settings.apikeys.manage`, `settings.rbac.manage`
  - Register corresponding ASP.NET Core authorization policies on every backoffice controller action and enforce the same capability checks inside `IMerchelloAIToolAuthorizer` (`Umbraco.Community.Merchello.AI`) so AI tools never bypass user RBAC.
  - Expose `GET /umbraco/api/v1/auth/permissions` returning the current user's resolved permission set so the Lit backoffice hides/disables restricted actions cleanly (UX-only; backend remains sole authority).
  - Default Umbraco `admin` group to full commerce permissions automatically on upgrade so existing installations never lock themselves out.

### 6.2 GDPR / Privacy Compliance & Customer Lifecycle Operations
- **Current State:** `src/Merchello/Controllers/CustomersApiController.cs` provides read/update/statement endpoints only — no manual `POST /customers`, `DELETE /customers/{id}`, DSAR data export, erasure/anonymization, or customer merge.
- **Target Architecture (`4.x`):**
  - **Manual Lifecycle Endpoints:** `POST /umbraco/api/v1/customers` (create customer manually) and `DELETE /umbraco/api/v1/customers/{id:guid}` (only allowed if customer has zero invoices; otherwise directs staff to GDPR Anonymize).
  - **DSAR Data Export (Right of Access):** `POST /umbraco/api/v1/customers/{id:guid}/gdpr/export` — generates a signed/downloadable JSON (+ optional ZIP) bundle aggregating `Customer`, `CustomerAddress`, `Invoice`/`Order`/`Shipment`/`Payment` (excluding secrets/tokens), `AbandonedCheckout`, `SavedPaymentMethod` (brand/last4 only), `DigitalDownload`, `StoreCreditTransaction`, `OutboundDelivery` logs, and `AuditTrailEntry` references; logs `AuditAction.Exported`.
  - **Customer Erasure / Anonymization (Right to be Forgotten):** `POST /umbraco/api/v1/customers/{id:guid}/gdpr/anonymize` — transactional service (`ICustomerPrivacyService.AnonymizeCustomerAsync`):
    - Revokes and deletes vaulted `SavedPaymentMethod`s at payment providers.
    - Scrubs PII on `Customer`, `CustomerAddress`, `Basket`, `AbandonedCheckout`, `Invoice` billing/shipping address snapshots, `Order` notes, and `OutboundDelivery` recipient/payload columns using deterministic anonymized placeholders (`"Anonymized Customer"`, `anon-{hash}@erased.invalid`).
    - **Preserves statutory financial/tax integrity:** invoice numbers, dates, line items, currency, net/tax/total amounts, country/region tax codes, and payment ledger amounts remain intact for accounting & tax audits.
    - Publishes `CustomerAnonymizedNotification` so custom extensions/search indexes purge customer PII.
  - **Customer Merge (Deduplication):** `POST /umbraco/api/v1/customers/merge` (`SourceCustomerId` -> `TargetCustomerId`) — repoints invoices, addresses, saved payment methods, store credit, digital downloads, tags, and segments atomically inside `EFCoreScope`, marking/removing the source duplicate.

### 6.3 Enterprise B2B (Companies, Catalogs, Credit Enforcement, VAT & Deposits)
- **Current State:** Customer-level `HasAccountTerms`, `PaymentTermsDays`, `CreditLimit` (soft warning only), `PurchaseOrder`, `StatementService`, and `TaxExempt` / `TaxExemptionNumber` (wired in `2.x`).
- **Target Architecture (`4.x`):**
  - **Company & Location Hierarchy:**
    - `Company` (`Id`, `StoreId`, `Name`, `ExternalId`, `TaxExemptionNumber`, `VatNumber`, `HasAccountTerms`, `PaymentTermsDays`, `CreditLimit`, `CreditEnforcementMode`, `DefaultPriceListId?`, `IsActive`).
    - `CompanyLocation` (multiple Ship-To / Bill-To branches per company, optional per-location tax exemption, catalog/price list, and payment terms override).
    - `CompanyContact` linking `Customer` / Umbraco Members to a `Company` + permitted `CompanyLocation`s with roles (`Buyer`, `Approver`, `CompanyAdmin`) and optional per-buyer order spend limit (`ApprovalThreshold`).
    - Consolidated **Company Statements** & outstanding balance tracking across all buyers/locations.
  - **Company / Customer Price Lists & MOQ Rules:**
    - Attach `PriceList` ([Section 1.2](#12-markets--fixed-multi-currency-price-lists)) to `Company`, `CompanyLocation`, or `CustomerSegment`.
    - Add `QuantityRule` per `(PriceListId, ProductId)` or product default: `MinOrderQuantity` (MOQ), `MaxOrderQuantity`, and `QuantityIncrement` (e.g., case packs of 12), validated server-side in basket add/update and checkout.
  - **Hard Credit Limit Enforcement & Buyer Approval Workflows:**
    - `CreditEnforcementMode` (`WarnOnly`, `HoldForApproval`, `HardBlock`): evaluate `(CurrentOutstandingBalance + NewOrderTotal) > CreditLimit` at checkout.
    - When a `Buyer` exceeds their `ApprovalThreshold` or triggers `HoldForApproval`, create the order in `OrderStatus.OnHold` (`OrderHoldReason.CreditLimitExceeded` / `OrderHoldReason.B2BApprovalRequired`) and notify `Approver` contacts (and backoffice staff) with approve/reject actions.
  - **EU / UK VAT ID Validation (VIES / HMRC) & B2B Reverse Charge:**
    - Add pluggable `IVatValidationService` (built-in EU VIES SOAP/REST & UK HMRC VAT APIs with resilient caching and graceful degradation) verifying format + live registration at checkout and customer profile save.
    - Persist `VatNumber`, `VatValidationStatus`, `VatValidationReference`, and `VatValidatedAtUtc` on `Invoice`/`Company` as statutory audit proof; when valid and cross-border B2B rules match, apply 0% Reverse Charge tax automatically and print reverse-charge notice on Invoice PDFs.
  - **Deposits & Partial Payment Schedules:**
    - Add `InvoicePaymentSchedule` (`InvoiceId`, `Sequence`, `Label` e.g. `"30% Deposit"` / `"70% Balance Net 30"`, `DueAmount`, `DueDateUtc`, `Trigger`: `AtCheckout | OnShipment | FixedDate | NetDays`, `Status`: `Pending | Paid | Overdue`, `PaymentLinkId?`).
    - Integrate with checkout (collect initial deposit installment), `InvoiceReminderJob` (chase individual overdue installments), and `IPaymentService.CalculatePaymentStatus()`.

### 6.4 Fraud Prevention & Risk Rules Engine
- **Current State:** `Payment.RiskScore` and `Customer.IsFlagged` are stored on entities, and `PaymentDisputeOrderHoldHandler` (`2.x`) places orders on hold upon chargeback webhooks, but no pre-fulfilment fraud policy engine exists.
- **Target Architecture (`4.x`):**
  - Add `FraudRule` (`Name`, `IsEnabled`, `Priority`, `ConditionsJson`, `Action`: `AddRiskPoints`, `FlagForReview`, `HoldFulfilment`, `RequireManualCapture`, `AutoCancel`, `NotifyStaff`) and `FraudBlocklistEntry` (`Type`: `Email | EmailDomain | IpAddress | IpCidr | ShippingAddressHash | CardFingerprint`, `Value`, `Reason`, `ExpiresAtUtc?`).
  - Evaluate rules synchronously/early in checkout or on `PaymentCreatedNotification` (priority `500`–`1000`):
    - Payment provider `RiskScore` thresholds & AVS/CVV mismatch indicators
    - Billing vs. shipping country mismatch & IP geolocation mismatch
    - High-value first-order threshold
    - Velocity checks (multiple failed payments or orders from same IP/email/address in sliding window)
    - Blocklist matches & `Customer.IsFlagged`
  - Persist `FraudAssessment` (`InvoiceId`, `CompositeRiskScore`, `RiskLevel`: `Low | Medium | High`, `TriggeredRulesJson`, `ReviewStatus`: `NotRequired | PendingReview | Approved | Rejected`, `ReviewedBy`, `ReviewedAtUtc`).
  - Backoffice **Fraud Review Queue** allowing staff to inspect triggered signals and either **Approve** (releases `OrderHoldReason.FraudReview` and optionally captures authorized funds) or **Reject** (voids/refunds payment, cancels order, optionally blocklists).

### 6.5 Financial & Operational Reporting Depth + Exports
- **Current State:** `src/Merchello/Controllers/ReportingApiController.cs` exposes 6 high-level summary/timeseries/breakdown endpoints. Crucial underlying data is already persisted (`LineItem.CostInStoreCurrency`, `Payment.SettlementAmount`, `Payment.SettlementExchangeRate`, `Invoice` tax amounts, `merchelloInventoryMovements`), yet key operational reports are missing.
- **Target Architecture (`4.x`):**
  - Expand `IReportingService` and `ReportingApiController` (using concrete `*PageDto` / `*ReportDto` responses and SQLite-safe aggregation — never `Min()`/`Max()` in EF projections):
    1. **Tax Liability Report:** Net sales, taxable sales, exempt sales, and tax collected grouped by Country, Region/State, Tax Group, Tax Rate, and VAT Reverse-Charge status (ready for VAT/sales-tax returns).
    2. **Product Performance & Gross Profit / Margin Report:** Units sold, gross revenue, discounts, net revenue, COGS (`LineItem.CostInStoreCurrency`), gross profit, gross margin %, and refund/return rate per SKU, ProductRoot, Collection, and Vendor.
    3. **Payment, Refund, Settlement & FX Variance Reconciliation:** Payments captured, refunds issued, disputes/chargebacks, provider settlement totals (`Payment.SettlementAmount`), and realized FX variance (`SettlementExchangeRate` vs `PricingExchangeRate`) grouped by payment provider and currency.
    4. **Inventory Valuation, Sell-Through, Low Stock & Dead Stock Reports:** On-hand units × `CostOfGoods` valuation per warehouse, sell-through rate over date range, reorder alert list, and zero-sales aged stock ("dead stock") report.
    5. **Customer LTV, Cohort Retention & Dimensional Sales Breakdowns:** First-time vs. returning revenue, cohort retention matrix, lifetime value percentiles, and sales sliced by Channel (`Invoice.Source`), Store, Market, Country, Currency, Discount Code, and Supplier/Vendor.
  - **Streaming CSV & Excel (XLSX) Export** on every report endpoint (`format=csv|xlsx`), plus optional scheduled email report delivery (`SchedulingPublisher` job).

### 6.6 Scoped M2M Admin API Keys, Headless Storefront Catalog API & Growth Hooks
- **Current State:** Backoffice `/umbraco/api/v1/*` relies solely on Umbraco interactive OpenIddict auth; `src/Merchello/Controllers/StorefrontApiController.cs` handles basket, context, shipping/currency, and product availability but does not provide public catalog browsing/filtering endpoints.
- **Target Architecture (`4.x`):**
  - **Scoped M2M Commerce API Keys / Apps (ERP / PIM / WMS Auth):**
    - Add `CommerceApiKey` (`Id`, `StoreId?`, `Name`, `KeyPrefix` e.g. `mk_live_ab12`, `KeyHash` PBKDF2/SHA-256 salted, `Scopes` mapped to [Section 6.1](#61-granular-role-based-access-control-rbac) permissions such as `orders.read`, `catalog.inventory.adjust`, `fulfilment.manage`, `RateLimitPolicy`, `ExpiresAtUtc?`, `LastUsedAtUtc?`, `IsRevoked`).
    - Authenticate via custom ASP.NET Core authentication handler (`X-Merchello-Api-Key` or `Authorization: Bearer mk_...`) running alongside OpenIddict on `/umbraco/api/v1/*` (or versioned `/api/merchello/admin/v1/*`), attributing actor identity in `InventoryMovement.ActorName` and `AuditTrailEntry`.
  - **Public Headless Storefront Catalog API (`/api/merchello/storefront/catalog/*`):**
    - Read-only, `ICacheService`-backed endpoints for headless SPA/mobile/Next.js/Astro storefronts (separate from RFC-9421-signed UCP agent routes):
      - `GET /products` (paginated, filterable by collection, type, filter values, vendor, tag, price range, availability, sort order, market/currency-aware display prices)
      - `GET /products/{slugOrId}` (full product root, localized fields, options, variants, pricing, warehouse stock state)
      - `GET /collections`, `GET /collections/{slug}/products`, `GET /product-types`, `GET /filters`
    - Delegates full-text/faceted queries to `ISearchProvider` ([product-search.md](product-search.md)) when configured, falling back to EF Core queries.
  - **Back-in-Stock Waitlist Backend:**
    - Add `BackInStockSubscription` (`StoreId`, `ProductId`, `WarehouseId?`, `Email`, `CustomerId?`, `Culture`, `IsNotified`, `NotifiedAtUtc?`, `DateCreatedUtc`, unique active per `(ProductId, Email)`).
    - Public storefront subscribe/unsubscribe endpoints (rate-limited) + notification handler triggered when `InventoryMovement` moves available stock from `<= 0` to `> 0`, dispatching batched restock alert emails via `IEmailService` / `OutboundDelivery`.
  - **Server-Side Conversion Tracking (CAPI / Measurement Protocol):**
    - Add pluggable `IConversionTrackingProvider` discovered via `ExtensionManager`, with built-in providers for **Meta Conversions API (CAPI)** and **GA4 Measurement Protocol**.
    - Trigger asynchronously on `PaymentCreatedNotification` (priority `2200`, never throwing) via `OutboundDelivery` for guaranteed retries, carrying a shared `EventId` generated in `CheckoutSession` and echoed by `analytics.js` for client/server deduplication, respecting stored marketing consent flags.

### 6.7 Merchant Workflow Automation Engine (Shopify Flow Equivalent)
- **Current State:** Merchello already publishes 150+ strongly typed domain notifications (`src/Merchello.Core/Notifications/`) and discovers custom `IMerchelloAction` plugins, but merchants must write C# notification handlers to automate operational rules.
- **Target Architecture (`4.x`):**
  - Build a low-code **Trigger -> Condition -> Action** automation engine layered cleanly over Merchello's notification pipeline:
    - `AutomationWorkflow` (`Id`, `StoreId?`, `Name`, `TriggerKey`, `IsEnabled`, `DefinitionJson` DAG of condition/action nodes, `Version`, `DateUpdatedUtc`) and `AutomationExecutionLog` (correlation ID, entity ID, step trace, outcome, error message, duration).
    - **Trigger Registry:** Maps curated domain notifications (`OrderCreated`, `OrderStatusChanged`, `PaymentCreated`, `PaymentDisputeOpened`, `InventoryLowStock`, `CustomerCreated`, `AbandonedCheckoutDetected`, `ReturnRequested`, etc.) into a safe typed context dictionary.
    - **Safe Condition Evaluator:** Declarative rule evaluator (equals, contains, numeric comparisons, list membership, AND/OR groups — no dynamic script compilation or arbitrary code execution).
    - **Built-In Actions:** Add/remove order or customer tag, place/release order hold, flag customer, send internal staff email / Slack / Teams HTTP webhook (`OutboundDelivery`), update customer segment, adjust store credit, or invoke any registered `IMerchelloAction`.
  - Runs at notification priority `2250` (catch-and-log; offloads heavy/external steps to `OutboundDelivery` or queued execution to keep checkout latency unaffected).

---

## Recommended Implementation Sequencing for `v19/main` (`4.x`)

To minimize schema churn and avoid retrofitting cross-cutting concerns twice, build in three dependency-ordered waves:

### Wave 1 — Platform Foundations & Highest Immediate Commercial Impact
1. **Granular RBAC** ([6.1](#61-granular-role-based-access-control-rbac)) — establish capability policies before adding new admin APIs and M2M keys.
2. **Multi-Store Foundation** ([1.1](#11-multi-store--multi-site--multi-brand)) — introduce `IStoreContext` and `StoreId` scoping before Markets, Localization, Draft Orders, and Store Credit tables are created.
3. **Financial & Operational Reporting + Exports** ([6.5](#65-financial--operational-reporting-depth--exports)) and **Printable Backoffice Documents** ([4.3](#43-printable-backoffice-documents-invoice-pdfs-packing-slips-warehouse-pick-lists)) — unlock immediate value from data already captured in `2.x`.
4. **GDPR Compliance & Customer Lifecycle Ops** ([6.2](#62-gdpr--privacy-compliance--customer-lifecycle-operations)) + **Audit Trail** ([audit-trail.md](audit-trail.md)).
5. **Catalog & Order Essentials:** Product Status/Scheduling ([2.1](#21-product-lifecycle-status-draft--active--archived--scheduled-publishing)), First-Class Tags/Vendor + Cloning/Bulk Edit ([2.4](#24-first-class-product-tags--vendor-product-cloning--bulk-editing)), 301 Redirects + Product Sitemap ([2.5](#25-automatic-301-url-redirects--virtual-product-sitemap)), Backorders/Pre-Orders ([3.2](#32-backorders--pre-orders-continue-selling-when-out-of-stock)), Draft Orders ([4.1](#41-true-draft-orders--quotes)), Order Tags/Archiving/Bulk/Holds/Reassignment ([4.4](#44-order-tags-archiving-bulk-order-operations-fulfilment-holds--warehouse-reassignment)), and Bulk Unique Coupon Codes ([5.1](#51-bulk-unique-single-use-coupon-code-sets)).

### Wave 2 — Core Shopify Feature Parity & Headless Ecosystem
1. **Pricing & Internationalization:** Markets & Fixed Price Lists ([1.2](#12-markets--fixed-multi-currency-price-lists)), Tax-Inclusive Catalog Pricing ([1.3](#13-tax-inclusive-catalog-pricing-vat--gst-included-base-prices)), Multi-Language Catalog/Routing/Emails ([1.4](#14-multi-language-catalog-routing--transactional-emails)).
2. **Catalog & Inventory Depth:** Automated Collections ([2.2](#22-automated--smart-collections)), Product Bundles ([2.3](#23-product-bundles--kits--multipacks)), Extended Inventory States & Cycle Counts ([3.1](#31-extended-inventory-states-incoming--unavailable--cycle-count-workflows)), Purchase Orders ([3.3](#33-purchase-orders-inbound-supplier-replenishment)), Local Pickup/Delivery ([3.4](#34-local-pickup-bopis--click--collect--local-delivery)).
3. **Fulfilment, Promotions & Protection:** In-House Carrier Labels & Tracking Sync ([4.2](#42-in-house-shipping-label-purchase-customs-forms--carrier-tracking-sync)), Checkout Notes/Gift Messages/Custom Line Properties ([4.5](#45-checkout-order-notes-gift-messages--free-text-line-item-properties)), Tiered & Scoped Discounts ([5.2](#52-tiered--volume-discounts), [5.3](#53-first-order-eligibility--channelmarket-scoping)), Native Store Credit Wallet ([5.4](#54-native-store-credit-wallet)), Fraud Rules Engine ([6.4](#64-fraud-prevention--risk-rules-engine)).
4. **APIs & Existing Blueprints:** M2M API Keys + Headless Storefront Catalog API + Back-in-Stock + CAPI ([6.6](#66-scoped-m2m-admin-api-keys-headless-storefront-catalog-api--growth-hooks)), plus completing [returns-rma.md](returns-rma.md), [gift-cards.md](gift-cards.md), [subscriptions.md](subscriptions.md), [product-search.md](product-search.md), [customer-account-portal.md](customer-account-portal.md), and [rate-limiting-v2.md](rate-limiting-v2.md).

### Wave 3 — Enterprise / Shopify Plus Differentiators
1. **Enterprise B2B Suite** ([6.3](#63-enterprise-b2b-companies-catalogs-credit-enforcement-vat--deposits)) — builds cleanly on Wave 1 Multi-Store/Drafts/Holds and Wave 2 Price Lists.
2. **Cross-Border Duties / Landed Cost (DDP)** ([1.5](#15-cross-border-duties--import-taxes-ddp--landed-cost)) — builds cleanly on Wave 2 Markets and Carrier Customs Labels.
3. **Merchant Workflow Automation Engine** ([6.7](#67-merchant-workflow-automation-engine-shopify-flow-equivalent)) — leverages all Wave 1–3 notifications, tags, holds, and `IMerchelloAction` plugins.

---

## Architectural Guardrails for `4.x` Contributors

Every feature in this roadmap must preserve Merchello's core invariants (see `AGENTS.md`):
- **Layering:** Thin controllers (HTTP orchestration + RBAC policy attributes only; no `DbContext`), RORO parameter models + `CrudResult<T>` in services, singleton factories for entity construction, and modular DI under `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs`.
- **Single Source of Truth:** All basket, tax, price list, discount, currency, and payment-status calculations remain exclusively in backend services; storefront and backoffice UI consume DTO previews and labels only.
- **Dual-Provider EF Core:** Every schema addition ships paired SQLite + SQL Server migrations via `.\scripts\add-migration.ps1`; avoid `Min()`/`Max()` in EF projections (SQLite compatibility); unwrap `Dictionary<string, object>` via `.UnwrapJsonElement()`.
- **Cluster-Safe Background Jobs:** Every new scheduled job inherits `BackgroundService`, uses `HostedServiceRuntimeGate` with `IServerRoleAccessor` (`SchedulingPublisher` / `Single`) gating and `ISeedDataInstallationState` guards, and creates scoped DI containers via `IServiceScopeFactory`.
- **OpenAPI & Backoffice Contracts:** Never return closed generic `PaginatedList<T>` directly from controller actions (use concrete `*PageDto` classes); keep C# DTO names canonical across JSON/TypeScript.
- **Store Settings Ownership:** Merchant-facing settings belong in `MerchelloStore` via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()`, never raw `IOptions<MerchelloSettings>`.
