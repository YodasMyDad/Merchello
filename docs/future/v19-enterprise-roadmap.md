# Merchello Enterprise Backend Roadmap (Pre-v19 Parity Track + 4.x / v19)

Architectural roadmap capturing Merchello's **Priority 0 Umbraco Commerce Parity & Superiority Track** (targeting non-breaking `2.x` / `3.x` minor releases **before Umbraco v19**) followed by the remaining enterprise ecommerce backend capabilities (benchmarked against Shopify / Shopify Plus) targeted for **Merchello `4.x`** on **`v19/main`** (**Umbraco v19 / .NET 11**).

> **Priority Override (Non-Breaking Pre-v19 Mandate):** Bringing Merchello up to and exceeding **100% of Umbraco Commerce's capabilities** is the **#1 roadmap priority above everything else**. All 24 parity capabilities are designed to ship **before v19 without breaking changes** on `v17/main` (`2.x`) and `v18/main` (`3.x`). See the detailed milestone-by-milestone engineering plan in [umbraco-commerce-parity-plan.md](umbraco-commerce-parity-plan.md).

See also: [Umbraco Commerce Parity Plan (P0)](umbraco-commerce-parity-plan.md), [Planned Features Index](README.md), [Architecture](../internal/architecture.md), [Services & APIs](../internal/services-and-apis.md), [Events, Jobs & Caching](../internal/events-jobs-caching.md), [EF Core & Migrations](../internal/ef-core-and-migrations.md), [Backoffice UI](../internal/backoffice-ui.md).

---

## Release Scope & Completed Baseline

### Target Milestones
- **Priority 0 — Pre-v19 Umbraco Commerce Parity Track (`v17/main` -> `2.x`, `v18/main` -> `3.x`):** Strictly **additive, zero-breaking-change** minor releases (Milestones `P1`–`P7`, concluding with a full human-first documentation & positioning revamp) documented in [umbraco-commerce-parity-plan.md](umbraco-commerce-parity-plan.md).
- **Post-Parity — Enterprise Plus Track (`v19/main` -> `4.x`, Umbraco v19 / .NET 11):** Remaining Shopify Plus-tier backend differentiators (Waves 1–3 below) that go beyond Umbraco Commerce.
- **Scope Boundary:** Backend domain models, persistence (SQLite + SQL Server), factories, services, providers, notifications, background jobs, backoffice APIs, headless storefront/M2M APIs, backoffice Lit UI, and opt-in drop-in storefront Web Components (`<merchello-checkout>`, `<merchello-account-portal>`, `<merchello-mini-cart>`). Full bespoke storefront themes remain the responsibility of site builders consuming Merchello's APIs.

### Already Completed in Merchello `2.x` (`v17/main`) — Do Not Re-Implement
The following eight capabilities are **already shipped in `2.x`** (`v17/main`) and serve as the verified baseline:

1. **Manual Payment Capture (`Authorize -> Capture / Void`)** — `PaymentCaptureStatus`, `InvoicePaymentStatus.Authorized`, `CapturePaymentAsync`, `VoidAuthorizationAsync`, provider `VoidPaymentAsync`, backoffice capture/void UI, notifications & handlers.
2. **Inbound Payment Webhook Reconciliation** — `RecordWebhookRefundAsync`, `RecordPaymentDisputeAsync`, `RecordPaymentFailureAsync`, `PaymentDisputeOrderHoldHandler`, and enriched provider webhook handlers (Stripe, Braintree, PayPal, Mollie, Quickpay, Revolut, WorldPay).
3. **`Customer.TaxExempt` & `TaxExemptionNumber` Checkout Wiring** — persisted on `Customer`, surfaced in backoffice UI, flowed through `BasketCalculationService`, `InvoiceService`, and tax providers (`AvalaraTaxProvider`).
4. **Multi-Node / Load-Balanced Background Job Safety** — Umbraco `IServerRoleAccessor` (`SchedulingPublisher` / `Single`) guards in `HostedServiceRuntimeGate` and across all clustered `BackgroundService` jobs.
5. **Anonymous Basket Cleanup Job** — `IBasketCleanupService`, `BasketCleanupService`, and `BasketCleanupJob` purging stale rows from `merchelloBaskets`.
6. **Immutable Inventory Movement Ledger & Stock Operations** — `merchelloInventoryMovements` (`InventoryMovement`, `InventoryMovementType`, `InventoryMovementFactory`), warehouse stock adjustment/transfer/movement-history APIs, and backoffice Inventory tab.
7. **Granular Role-Based Access Control (RBAC) & Anti-Split Refund Caps** *(formerly item #24)* — 18 native Umbraco User Group permission verbs (`MerchelloPermissions` + `MerchelloAuthorizationPolicies.*` + `BackofficeControllerAuthorizationCoverageTests`), native `MerchelloRefundCap` (`IGranularPermission` with per-invoice cumulative anti-split enforcement via `IRefundAuthorizationService`), `EnsureMerchelloPermissionsHandler`, `MerchelloUserGroupPrivilegeGuardHandler`, and `IMerchelloAIToolAuthorizer` enforcement.
8. **GDPR / Privacy Compliance & Customer Lifecycle Operations** *(formerly item #25)* — Manual `POST /customers` & guarded `DELETE /customers/{id}` (`CustomersApiController`), Art. 15/20 portable JSON DSAR export (`IDsarExportContributor`), 24-table Right-to-Erasure anonymization (`ICustomerPrivacyService.EraseCustomerAsync` preserving statutory financial/tax integrity + revoking vaulted cards + optional Umbraco Member deletion), and atomic Customer Merge (`ICustomerMergeService` with token re-signing).

### Companion Blueprints Already in `docs/future/`
The following capabilities have dedicated architectural blueprints in `docs/future/` (note the **four promoted into the Pre-v19 `2.x`/`3.x` Parity Track**):

| Blueprint | Track & Target | Focus |
| --- | --- | --- |
| [umbraco-commerce-parity-plan.md](umbraco-commerce-parity-plan.md) | **P0 — Pre-v19 (`2.x`/`3.x`, Non-Breaking)** | Master non-breaking execution plan (Milestones `P1`–`P7`) covering all 24 Umbraco Commerce parity gaps + full Documentation & Positioning Revamp |
| [gift-cards.md](gift-cards.md) | **P0 (`P2`) — Pre-v19 (`2.x`/`3.x`)** | Digital, physical, and store-credit gift cards (`merchelloGiftCards`, `merchelloGiftCardTransactions`) |
| [customer-account-portal.md](customer-account-portal.md) | **P0 (`P2`) — Pre-v19 (`2.x`/`3.x`)** | Member-authenticated storefront backend APIs (order history/tracking, saved addresses CRUD, profile, reorder) + drop-in `<merchello-account-portal>` & `<merchello-mini-cart>` |
| [subscriptions.md](subscriptions.md) | **P0 (`P5`) — Pre-v19 (`2.x`/`3.x`)** | Multi-gateway provider-managed recurring billing & mixed carts (`merchelloSubscriptions`, `merchelloSubscriptionInvoices`) |
| [product-search.md](product-search.md) | **P0 (`P5`) — Pre-v19 (`2.x`/`3.x`)** | Pluggable full-text/faceted product search (`ISearchProvider`, `merchelloSearchProviderSettings`) powering Headless Catalog API |
| [returns-rma.md](returns-rma.md) | **Post-Parity (`4.x` / `v19/main`)** | Line-item RMA workflow, condition grading, restocking, refunds, exchanges (`merchelloReturns*`) |
| [audit-trail.md](audit-trail.md) | **Post-Parity (`4.x` / `v19/main`)** | Immutable compliance audit trail driven by notifications (`merchelloAuditTrailEntries` — already written by MCP & Customer Privacy/Merge) |
| [rate-limiting-v2.md](rate-limiting-v2.md) | **Post-Parity (`4.x` / `v19/main`)** | Centralized config-driven HTTP rate limiting + distributed Redis backend |

---

## Summary Matrix (43 Capabilities — Pre-v19 Parity + Post-Parity Enterprise)

| # | Domain | Capability | Current Codebase Status (Verified on `v17/main`) | Priority & Target Track |
| --- | --- | --- | --- | --- |
| 1 | Pricing & Markets | Multi-Store / Multi-Site / Multi-Brand | **Implemented (`P3` — `2.x`)** (`IStoreContext`, `IMerchelloMultiStoreService`, `merchelloStoreDomains`/`Products`/`Warehouses`, per-store provider credential isolation, store-scoped webhooks, Backoffice Store Switcher & `StorePicker`) | **P0 (`P3`) — Implemented (`2.x` Non-Breaking)** |
| 2 | Pricing & Markets | Markets & Fixed Multi-Currency Price Lists (+ Member/Tier Pricing) | **Implemented (`P4` — `2.x`)** (`IMarketService`, `IPriceListService`, `IPriceResolutionService`, `MarketsApiController`, `ListMarketsTool`, Backoffice Markets & Price Lists workspace) | **Completed (`P4` — `2.x`)** |
| 3 | Pricing & Markets | Tax-Inclusive Catalog Pricing (VAT/GST Gross Base) | **Implemented (`P4` — `2.x`)** (`PricesIncludeTax`, `ShippingPricesIncludeTax`, `EnableCrossBorderDynamicVat`, gross VAT back-out, B2B `TaxExempt` VAT stripping, Stripe/Avalara inclusive wiring, live VAT preview) | **Completed (`P4` — `2.x`)** |
| 4 | Pricing & Markets | Multi-Language Catalog, Routing, Checkout & Emails | **Implemented (`P4` — `2.x`)** (7 translation tables, `ICatalogLocalizationService`, `ICheckoutLocalizationService`, `ProductContentFinder` + `hreflang`, localized emails, `Merchello.Condition.MultiLanguage`, 6 Backoffice language packs) | **Completed (`P4` — `2.x`)** |
| 5 | Pricing & Markets | Cross-Border Duties & Import Taxes (DDP / Landed Cost) | `Product.HsCode` exists; no `CountryOfOrigin` or duties engine | Post-Parity Wave 3 (`4.x`) |
| 6 | Catalog | Product Status (`Draft`/`Active`/`Archived`) & Scheduled Publishing | Only variant-level `AvailableForPurchase`/`CanPurchase` | **P0 (`P5`) — Pre-v19 (`2.x`/`3.x` Non-Breaking)** |
| 7 | Catalog | Automated / Smart Collections | `ProductCollection` is manual assignment only | Post-Parity Wave 2 (`4.x`) |
| 8 | Catalog | Product Bundles / Kits / Multipacks | No bundle/BOM entity or component stock deduction | **P0 (`P5`) — Pre-v19 (`2.x`/`3.x` Non-Breaking)** |
| 9 | Catalog | First-Class Product Tags & Vendor, Cloning & Bulk Edit | Tags/Vendor only in `ExtendedData`; no clone/bulk APIs | Post-Parity Wave 1 (`4.x`) |
| 10 | Catalog | Automatic 301 URL Redirects & Virtual Product Sitemap | Updating `ProductRoot.RootUrl` causes 404s; no product sitemap | Post-Parity Wave 1 (`4.x`) |
| 11 | Inventory | Extended Inventory States (`Incoming`/`Unavailable`) & Cycle Counts | `Stock` + `ReservedStock` + `merchelloInventoryMovements` live (`2.x`) | Post-Parity Wave 2 (`4.x`) |
| 12 | Inventory | Backorders & Pre-Orders ("Continue Selling Out of Stock") | `OrderStatus.AwaitingStock` enum exists (`DbSeeder`-only) | Post-Parity Wave 1 (`4.x`) |
| 13 | Inventory | Purchase Orders (Inbound Supplier Replenishment) | `Supplier`, `ReorderPoint`, `ReorderQuantity` exist; no PO workflow | Post-Parity Wave 2 (`4.x`) |
| 14 | Inventory | Local Pickup (BOPIS / Click & Collect) & Local Delivery | Flat-rate and parcel shipping carriers only | Post-Parity Wave 2 (`4.x`) |
| 15 | Orders & Fulfilment | True Draft Orders / Backoffice Carts & Quotes (with Expiring Payment Links) | **Shipped in `2.x` (`P2.3`)** (`IDraftOrderService`, `DraftOrdersApiController`, `DraftOrderCheckoutController`, `DraftOrderExpiryJob`, Quote PDF) | **Completed (`P2` — `2.x`)** |
| 16 | Orders & Fulfilment | In-House Shipping Label Purchase, Customs & Carrier Tracking Sync | Shipping providers quote rates only (`IShippingProvider`) | Post-Parity Wave 2 (`4.x`) |
| 17 | Orders & Fulfilment | Printable Backoffice Documents (Invoice PDFs, Packing Slips, Pick Lists) | **Shipped in `2.x` (`P1.6`)** (`PdfOrderDocumentRenderer`, `DefaultOrderExportRenderer`, `DocumentTemplatesApiController`) | **Completed (`P1` — `2.x`)** |
| 18 | Orders & Fulfilment | Order Tags, Archiving, Bulk Order Operations, Holds & Warehouse Reassignment | No order tags, archive state, bulk ops, hold reasons, or rerouting | Post-Parity Wave 1 (`4.x`) |
| 19 | Orders & Fulfilment | Checkout Order Notes, Gift Messages & Free-Text Line-Item Properties | `ShipBobFulfilmentProvider` reads `ExtendedData` keys; no first-class fields | **P0 (`P5`) — Pre-v19 (`2.x`/`3.x` Non-Breaking)** |
| 20 | Discounts & Credits | Bulk Unique Single-Use Coupon Code Sets | **Shipped in `2.x` (`P2.4`)** (`DiscountCouponCode`, `merchelloDiscountCouponCodes`, atomic single-use pool redemption) | **Completed (`P2` — `2.x`)** |
| 21 | Discounts & Credits | Tiered / Volume Discounts | **Shipped in `2.x` (`P2.4`)** (`DiscountTier`, `TieredConfigJson`, spend/quantity brackets in `DiscountEngine`) | **Completed (`P2` — `2.x`)** |
| 22 | Discounts & Credits | First-Order Eligibility & Channel/Market Scoping | Customer/segment eligibility only | Post-Parity Wave 2 (`4.x`) |
| 23 | Discounts & Credits | Native Store Credit Wallet | Planned as `GiftCardType.StoreCredit` in `gift-cards.md` (P2) | Post-Parity Wave 2 (`4.x`) |
| 24 | Enterprise / Plus | Granular Role-Based Access Control (RBAC) & Anti-Split Refund Caps | **Shipped in `2.x`** (`MerchelloPermissions`, `MerchelloRefundCap`) | **Completed (`2.x`)** |
| 25 | Enterprise / Plus | GDPR / Privacy Compliance & Customer Lifecycle Ops (DSAR, Erasure, Merge, CRUD) | **Shipped in `2.x`** (`ICustomerPrivacyService`, `ICustomerMergeService`) | **Completed (`2.x`)** |
| 26 | Enterprise / Plus | Enterprise B2B (Companies, Price Lists/MOQ, Credit Holds, VAT VIES, Deposits) | Customer-level terms + soft `CreditLimit` + `TaxExempt` (`2.x`) | Post-Parity Wave 3 (`4.x`) |
| 27 | Enterprise / Plus | Fraud Prevention & Risk Rules Engine | `Payment.RiskScore` & `Customer.IsFlagged` stored; dispute hold only | Post-Parity Wave 2 (`4.x`) |
| 28 | Enterprise / Plus | Financial & Operational Reporting Depth + Exports | 6 high-level endpoints in `ReportingApiController` | Post-Parity Wave 1 (`4.x`) |
| 29 | Enterprise / Plus | Scoped M2M API Keys, **Public Headless Storefront Catalog API** & Growth Hooks | `StorefrontApiController` has no catalog browse; M2M keys MCP-only | **Catalog API: P0 (`P5`) Pre-v19**; M2M/Waitlist/CAPI: Wave 2 (`4.x`) |
| 30 | Enterprise / Plus | Merchant Workflow Automation Engine (Shopify Flow Equivalent) | 168+ domain notifications & `IMerchelloAction` exist; no rule engine | Post-Parity Wave 3 (`4.x`) |
| 31 | **UC Parity (P0)** | **Zero-Value (`$0`) Checkout** (100%-discounted / free / gift-card-covered orders) | **Shipped in `2.x` (`P1.1`)** (`ZeroPaymentProvider`, `CompleteZeroTotalCheckoutAsync`) | **Completed (`P1` — `2.x`)** |
| 32 | **UC Parity (P0)** | **Order-Value & Item-Quantity Shipping Rate Tiers** | **Shipped in `2.x` (`P1.2`)** (`ShippingPriceTier`, `ShippingQuantityTier`, `ShippingCostResolver`) | **Completed (`P1` — `2.x`)** |
| 33 | **UC Parity (P0)** | **Payment Method Fees / Surcharges** (fixed/`%` + tax class) | **Shipped in `2.x` (`P1.3`)** (`PaymentMethodSetting`, `LineItemType.PaymentFee`, checkout fee sync) | **Completed (`P1` — `2.x`)** |
| 34 | **UC Parity (P0)** | **Composable Discount Rules (`ALL`/`ANY`/`FUNNEL`), Pluggable Rules & Per-Currency Amounts** | **Shipped in `2.x` (`P2.4`)** (`IDiscountRuleProvider`, 5 built-in rules, `IPriceAdjuster`/`IAmountAdjuster`, `PaymentFee` rewards, `CurrencyValues`, `Tiers`, bulk coupon pools) | **Completed (`P2` — `2.x`)** |
| 35 | **UC Parity (P0)** | **Custom Order Sub-Statuses / Workflow Labels** (names, colors, triggers) | **Shipped in `2.x` (`P1.5`)** (`CustomOrderStatus`, `ICustomOrderStatusService`, Automate/AI/email/webhook support) | **Completed (`P1` — `2.x`)** |
| 36 | **UC Parity (P0)** | **Store Calculation Controls** (`Unit`/`Line`/`Total` Rounding, Origin Tax Source, Metric/Imperial, Cart Price Freezing, Pluggable `IInvoiceNumberGenerator`) | **Shipped in `2.x` (`P1.4`)** (`OrderRoundingMode`, `TaxCalculationSource`, `MeasurementSystem`, `IPriceFreezerService`, `IInvoiceNumberGenerator`) | **Completed (`P1` — `2.x`)** |
| 37 | **UC Parity (P0)** | **Customizable Razor Print & Export Template Engine** (single & bulk) | **Shipped in `2.x` (`P1.6`)** (`DocumentTemplate`, `IDocumentTemplateService`, PDFsharp + Razor + CSV/XML/JSON) | **Completed (`P1` — `2.x`)** |
| 38 | **UC Parity (P0)** | **External Product Adapter (`IProductAdapter`) & Dynamic Pricing Hook** | Catalog strictly bound to Merchello DB tables | **P0 (`P5`) — Pre-v19 (`2.x`/`3.x` Non-Breaking)** |
| 39 | **UC Parity (P0)** | **Agency Config Sync (`Umbraco.Community.Merchello.uSync`, Deploy Connector & JSON Export/Import)** | No Deploy or uSync serializers for Merchello config tables | **P0 (`P6`) — Pre-v19 (`2.x`/`3.x` Non-Breaking)** |
| 40 | **UC Parity (P0)** | **Drop-In Storefront Components (`<merchello-account-portal>` & `<merchello-mini-cart>`)** | **Shipped in `2.x` (`P2.2`)** (`/App_Plugins/Merchello/js/storefront/account-portal.js` & `mini-cart.js` + `CustomerAccountApiController`) | **Completed (`P2` — `2.x`)** |
| 41 | **UC Parity (P0)** | **Additional European Payment Providers** (Buckaroo, Nets, Opayo, Kustom, Standalone Klarna) | 10 built-in providers (Stripe, Braintree, PayPal, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, Manual/PO) | **P0 (`P6`) — Pre-v19 (`2.x`/`3.x` Non-Breaking)** |
| 42 | **UC Parity (P0)** | **Backoffice UI Extension Manifests & Protected Properties** (`merchelloAnalyticsWidget`, `merchelloOrderLineAction`, `merchelloOrderProperty`, `merchelloBulkAction`, server-only `ProtectedExtendedData`) | `IMerchelloAction` exists; no custom analytics widget, line action, or server-only property guard | **P0 (`P5`/`P6`) — Pre-v19 (`2.x`/`3.x` Non-Breaking)** |
| 43 | **UC Parity (P0)** | **Public Testing Utilities Package (`Umbraco.Community.Merchello.Testing`)** | Internal `Merchello.Tests` only; no agency mock-builder NuGet | **P0 (`P6`) — Pre-v19 (`2.x`/`3.x` Non-Breaking)** |

---

## Part 0: Umbraco Commerce Parity Additions (Priority 0 — Pre-v19 `2.x` / `3.x`, Non-Breaking)

Items **#31–#43** above were added directly from the Umbraco Commerce competitive audit and are fully architected alongside promoted items (**#1–#4, #6, #8, #15, #17, #19, #29 Catalog API**, plus [gift-cards.md](gift-cards.md), [customer-account-portal.md](customer-account-portal.md), [subscriptions.md](subscriptions.md), and [product-search.md](product-search.md)) in **[umbraco-commerce-parity-plan.md](umbraco-commerce-parity-plan.md)**.

Key non-breaking design rules for all Pre-v19 Parity work (Milestones `P1`–`P6`):
- **Additive-only migrations** (SQLite + SQL Server via `.\scripts\add-migration.ps1`), using paired filtered unique indexes for `StoreId` scoping and backward-compatible SQL defaults (`ProductRoot.Status = 10`, `PricesIncludeTax = 0`, `FreezeBasketPrices = 0`).
- **Zero breaking C# interface or constructor signatures** — evolve contracts via C# Default Interface Methods (DIMs), companion interfaces (`IMerchelloMultiStoreService`, `ISubscriptionPaymentProvider`), or optional properties on RORO parameter/request models.
- **Ambient `IStoreContext`** defaulting to `"default"` so existing single-store code and UI behave identically after upgrade.

See [umbraco-commerce-parity-plan.md](umbraco-commerce-parity-plan.md) for full entity schemas, API contracts, provider designs, and verification gates for **#31–#43**.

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

### 6.1 Granular Role-Based Access Control (RBAC) — **Completed in `2.x`**
- **Implemented (`2.x`):** Shipped natively on Umbraco User Groups via `MerchelloPermissions` (18 granular `Merchello.*` verbs), `MerchelloAuthorizationPolicies.*` + `MerchelloPermissionAuthorizationHandler` + `IMerchelloPermissionEvaluator` (verified by `BackofficeControllerAuthorizationCoverageTests`), native `MerchelloRefundCap` (`IGranularPermission` with per-invoice cumulative anti-split enforcement via `IRefundAuthorizationService`), `EnsureMerchelloPermissionsHandler` backfill, `MerchelloUserGroupPrivilegeGuardHandler`, and `IMerchelloAIToolAuthorizer` enforcement.
- **Pre-v19 Follow-Up (`P3` Multi-Store):** Add optional per-store access restriction in Umbraco User Group settings (empty = access to all stores, preserving `2.x` behavior) and add new policy verbs only as new subsystems (`GiftCards`, `DraftOrders`, `Subscriptions`) ship.

### 6.2 GDPR / Privacy Compliance & Customer Lifecycle Operations — **Completed in `2.x`**
- **Implemented (`2.x`):** Shipped via `CustomersApiController` (`POST /customers`, guarded `DELETE /customers/{id}` requiring zero financial/legal history), `ICustomerPrivacyService` (privacy footprint summary, Art. 15/20 portable JSON DSAR export via extensible `IDsarExportContributor`, and 24-table Right-to-Erasure anonymization preserving statutory financial/tax totals + revoking vaulted cards + deleting disk email attachments + optional Umbraco Member deletion), and `ICustomerMergeService` (atomic merge with conflict strategies, unique-index deduplication, and `DownloadLinkFactory.ReSignToken()`).
- **Pre-v19 / `4.x` Follow-Up:** Extend `IDsarExportContributor`, erasure scrubbing, and customer merge whenever new customer-linked tables ship (Gift Cards `P2`, Draft Orders `P2`, Subscriptions `P5`, Returns/Store Credit `4.x`).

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
- **Status (Superseded by `Umbraco.Community.Merchello.Automate`):** Rather than building and maintaining a proprietary workflow engine inside core Merchello, this capability is delivered natively via the optional companion package **`Umbraco.Community.Merchello.Automate`** (`src/Merchello.Automate/`, shipped for Umbraco 17 LTS `2.x` and Umbraco 18 `3.x`) integrating with **Umbraco Automate** (28 triggers, 25 actions, human approvals, schedules, branching, 4 Backoffice pickers, Service Account RBAC, opt-in financial mutations with store-currency refund caps, and zero-PII GDPR erasure).
- **Future `4.x` Incremental Additions:** As `4.x` ships Multi-Store (`StoreId` filter on `MerchelloNotificationTriggerBase`), Gift Cards, Returns/RMA, and Subscriptions, add incremental triggers and actions to `Umbraco.Community.Merchello.Automate` with zero breaking changes.

---

## Recommended Implementation Sequencing (Priority 0 Pre-v19 → Post-Parity `4.x`)

### Priority 0 — Pre-v19 Umbraco Commerce Parity & Superiority (`v17/main` `2.x` & `v18/main` `3.x`, Zero Breaking Changes)
**Must be completed BEFORE all remaining `4.x` (`v19/main`) waves.** Full engineering details live in [umbraco-commerce-parity-plan.md](umbraco-commerce-parity-plan.md):
- **Milestone P1:** Zero-Value (`$0`) Checkout (#31), Order-Value & Quantity Shipping Tiers (#32), Payment Method Fees (#33), Store Calculation Controls / Rounding / Origin Tax / Metric-Imperial / Price Freezing / `IInvoiceNumberGenerator` (#36), Custom Order Sub-Statuses (#35), Printable Backoffice PDFs + Customizable Print/Export Templates (#17, #37).
- **Milestone P2:** Gift Cards ([gift-cards.md](gift-cards.md)), Customer Account Portal + `<merchello-account-portal>` + `<merchello-mini-cart>` ([customer-account-portal.md](customer-account-portal.md), #40), True Draft Orders / Backoffice Carts with Expiring Payment Links (#15), Composable Discount Rule Engine (`ALL`/`ANY`/`FUNNEL`, pluggable rules, per-currency amounts, #34; optionally bundling Bulk Coupons #20 & Tiered Discounts #21).
- **Milestone P3:** Multi-Store Foundation (`StoreId` + Ambient `IStoreContext` + Filtered Unique Indexes + `Store Picker`, #1).
- **Milestone P4:** Tax-Inclusive Gross Pricing (#3), Markets & Fixed Multi-Currency / Member-Tier Price Lists (#2), Multi-Language Catalog/Routing/Checkout/Emails/Backoffice (#4).
- **Milestone P5:** Multi-Gateway Subscriptions & Mixed Carts ([subscriptions.md](subscriptions.md)), Product Bundles (#8), Product Publishing Lifecycle (#6), External `IProductAdapter` / Dynamic Pricing & Custom Line-Item Inputs + Protected Properties (#19, #38, #42), Public Headless Storefront Catalog API + Pluggable Search (#29 Catalog API, [product-search.md](product-search.md)).
- **Milestone P6:** `Umbraco.Community.Merchello.uSync` / Deploy Connector / Core JSON Config Sync (#39), `Umbraco.Community.Merchello.Testing` (#43), Backoffice UI Extension Manifests (#42), Additional European Payment Gateways (#41).
- **Milestone P7:** Ground-up Documentation Architecture Revamp (`mkdocs.yml` redesign, human-first "Why Merchello?" & migration positioning, fresh screenshots, Marketplace/NuGet README sync, `llms.txt`/skills refresh, and `docs/internal/` update — `mkdocs build --strict`).

---

### Post-Parity Wave 1 (`4.x` / `v19/main`) — Commercial Operations & Reporting Depth
*(Note: Granular RBAC #24 and GDPR/Customer Lifecycle #25 are already shipped in `2.x`; Multi-Store #1, Draft Orders #15, Printable Docs #17, and Product Status #6 are completed in Priority 0 above.)*
1. **Financial & Operational Reporting + Exports** ([6.5](#65-financial--operational-reporting-depth--exports)) — unlock deep margin/tax/FX reconciliation from data already captured in `2.x`.
2. **Full Compliance Audit Trail** ([audit-trail.md](audit-trail.md)) — expand existing `merchelloAuditTrailEntries` into a domain-wide notification handler + Backoffice viewer.
3. **Catalog & Order Operational Essentials:** First-Class Tags/Vendor + Cloning/Bulk Edit ([2.4](#24-first-class-product-tags--vendor-product-cloning--bulk-editing)), 301 Redirects + Product Sitemap ([2.5](#25-automatic-301-url-redirects--virtual-product-sitemap)), Backorders/Pre-Orders ([3.2](#32-backorders--pre-orders-continue-selling-when-out-of-stock)), and Order Tags/Archiving/Bulk/Holds/Reassignment ([4.4](#44-order-tags-archiving-bulk-order-operations-fulfilment-holds--warehouse-reassignment)).

### Post-Parity Wave 2 (`4.x` / `v19/main`) — Shopify Plus Operations & Growth Depth
1. **Catalog & Inventory Depth:** Automated Collections ([2.2](#22-automated--smart-collections)), Extended Inventory States & Cycle Counts ([3.1](#31-extended-inventory-states-incoming--unavailable--cycle-count-workflows)), Purchase Orders ([3.3](#33-purchase-orders-inbound-supplier-replenishment)), Local Pickup/Delivery ([3.4](#34-local-pickup-bopis--click--collect--local-delivery)).
2. **Fulfilment, Promotions & Protection:** In-House Carrier Labels & Tracking Sync ([4.2](#42-in-house-shipping-label-purchase-customs-forms--carrier-tracking-sync)), First-Order & Channel/Market Discount Scoping ([5.3](#53-first-order-eligibility--channelmarket-scoping)), Native Store Credit Wallet ([5.4](#54-native-store-credit-wallet)), Fraud Rules Engine ([6.4](#64-fraud-prevention--risk-rules-engine)).
3. **Enterprise APIs & Blueprints:** Scoped M2M Admin API Keys + Back-in-Stock Waitlist + Server-Side CAPI ([6.6](#66-scoped-m2m-admin-api-keys-headless-storefront-catalog-api--growth-hooks)), plus [returns-rma.md](returns-rma.md) and [rate-limiting-v2.md](rate-limiting-v2.md).

### Post-Parity Wave 3 (`4.x` / `v19/main`) — Enterprise / Shopify Plus Differentiators
1. **Enterprise B2B Suite** ([6.3](#63-enterprise-b2b-companies-catalogs-credit-enforcement-vat--deposits)) — builds cleanly on Priority 0 Multi-Store, Drafts, and Price Lists.
2. **Cross-Border Duties / Landed Cost (DDP)** ([1.5](#15-cross-border-duties--import-taxes-ddp--landed-cost)) — builds cleanly on Priority 0 Markets and Wave 2 Carrier Customs Labels.
3. **Merchant Workflow Automation Engine** ([6.7](#67-merchant-workflow-automation-engine-shopify-flow-equivalent)) — leverages all domain notifications, tags, holds, and `IMerchelloAction` plugins.

---

## Architectural Guardrails for `4.x` Contributors

Every feature in this roadmap must preserve Merchello's core invariants (see `AGENTS.md`):
- **Layering:** Thin controllers (HTTP orchestration + RBAC policy attributes only; no `DbContext`), RORO parameter models + `CrudResult<T>` in services, singleton factories for entity construction, and modular DI under `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs`.
- **Single Source of Truth:** All basket, tax, price list, discount, currency, and payment-status calculations remain exclusively in backend services; storefront and backoffice UI consume DTO previews and labels only.
- **Dual-Provider EF Core:** Every schema addition ships paired SQLite + SQL Server migrations via `.\scripts\add-migration.ps1`; avoid `Min()`/`Max()` in EF projections (SQLite compatibility); unwrap `Dictionary<string, object>` via `.UnwrapJsonElement()`.
- **Cluster-Safe Background Jobs:** Every new scheduled job inherits `BackgroundService`, uses `HostedServiceRuntimeGate` with `IServerRoleAccessor` (`SchedulingPublisher` / `Single`) gating and `ISeedDataInstallationState` guards, and creates scoped DI containers via `IServiceScopeFactory`.
- **OpenAPI & Backoffice Contracts:** Never return closed generic `PaginatedList<T>` directly from controller actions (use concrete `*PageDto` classes); keep C# DTO names canonical across JSON/TypeScript.
- **Store Settings Ownership:** Merchant-facing settings belong in `MerchelloStore` via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()`, never raw `IOptions<MerchelloSettings>`.
