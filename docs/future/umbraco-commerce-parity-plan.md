# Umbraco Commerce Parity & Superiority Plan (Pre-v19, Non-Breaking `2.x` / `3.x`)

**Priority:** **P0 — Highest Roadmap Priority** (supersedes all remaining `v19/main` / `4.x` items in [v19-enterprise-roadmap.md](v19-enterprise-roadmap.md)).  
**Status:** **100% Implemented, Audited & Verified (`P1`–`P7`)** on `v17/main` (`2.x`).  
**Target Releases:** Additive minor versions on **`v17/main` (`2.x` — Umbraco 17 LTS)** and **`v18/main` (`3.x` — Umbraco 18)** — **100% complete before Umbraco v19 (`4.x`)**.  
**Compatibility Guarantee:** **Zero breaking changes** (binary API, source API, SQLite & SQL Server migrations, REST/OpenAPI contracts, and existing single-store runtime behavior).

See also: [Planned Features Index](README.md) · [Enterprise Roadmap](v19-enterprise-roadmap.md) · [Gift Cards](gift-cards.md) · [Subscriptions](subscriptions.md) · [Customer Account Portal](customer-account-portal.md) · [Product Search](product-search.md) · [Architecture](../internal/architecture.md)

---

## 1. Strategic Mandate & Feasibility Verdict

Merchello already exceeds Umbraco Commerce across enterprise logistics (multi-warehouse, inventory ledger, split shipments), 3PL & dropship fulfilment (ShipBob, Supplier Direct), upsells & 1-click post-purchase offers, vaulted payments, digital product delivery, tax providers (Manual, Avalara, Stripe Tax, TaxJar), parcel carriers (FedEx, UPS, DHL, EasyPost, Shipmondo), DataSync & Shopify migration, Google/OpenAI feeds, GDPR compliance, granular RBAC with anti-split refund caps, B2B credit terms, and AI/Agentic commerce (OAuth 2.1 MCP Server, Umbraco.AI Companion, UCP `2026-08-25`) — all under the MIT license (versus Umbraco Commerce's $3,250/yr commercial license).

To eliminate **every single capability where Umbraco Commerce can currently do something Merchello cannot**, **all 24 verified parity gaps** plus a **full Documentation & Positioning Revamp** are consolidated into this 7-milestone **Pre-v19 Non-Breaking Parity Track (`P1`–`P7`)**.

### Can ALL 24 Gaps Ship Pre-v19 Without Breaking Changes?

**Yes — 100% of them.** Merchello's codebase already employs C# Default Interface Methods (e.g., `IPaymentProvider.CapturePaymentAsync` overloads), RORO parameter/request objects (`TaxCalculationRequest`, `GetBasketParameters`), EF Core dual-provider additive migrations, and a `MerchelloStore` table already keyed by `StoreKey` (`"default"`). Every gap — including the three hardest foundational ones (**Multi-Store**, **Tax-Inclusive Gross Pricing**, and **Multi-Language**) — can be introduced purely additively by enforcing the seven guardrails below.

---

## 2. The 7 Non-Breaking Engineering Guardrails

Every PR across Milestones `P1`–`P6` MUST satisfy all seven constraints:

1. **Additive-Only Dual-Provider EF Core Migrations (SQLite + SQL Server)**
   - Always generate paired migrations via `.\scripts\add-migration.ps1`.
   - Only add new tables, nullable columns, or non-null columns with an explicit SQL `DEFAULT` matching legacy runtime behavior (e.g., `ProductRoot.Status` defaults to `10` / `Active`; `PricesIncludeTax` defaults to `false`; `FreezeBasketPrices` defaults to `false`).
   - When widening existing unique indexes for Multi-Store (`StoreId`), use **paired filtered unique indexes** (`WHERE StoreId IS NULL` for legacy/global rows and `WHERE StoreId IS NOT NULL` for store-scoped rows — the exact SQLite + SQL Server pattern already used in `ShippingTaxOverrideDbMapping` and `TaxGroupRateDbMapping`).
2. **Zero Breaking Public C# Interface or Constructor Signatures**
   - Never rename, move, or remove public types, enum members/integers, or methods.
   - Never add abstract methods to existing public interfaces (`IPaymentProvider`, `IShippingProvider`, `ITaxProvider`, `IMerchelloStoreSettingsService`, `ICheckoutService`, `ICustomerService`, `IProductService`, `IDiscountService`).
   - Always evolve contracts via **C# Default Interface Methods (DIMs)**, **companion capability interfaces** (e.g., `ISubscriptionPaymentProvider`, `IMerchelloMultiStoreService`), or **optional `init`/defaulted properties on RORO request/parameter classes**.
   - Never add required constructor parameters to public `abstract` base classes (`PaymentProviderBase`, `ShippingProviderBase`, `TaxProviderBase`, `ExchangeRateProviderBase`).
3. **Strict Opt-In / Backward-Compatible Runtime Defaults**
   - Existing single-store, single-language, NET-priced installations must calculate identical penny-for-penny totals and render identical URLs/emails immediately after upgrading NuGet packages and running migrations.
4. **Ambient Store & Culture Resolution Over Signature Churn**
   - Multi-Store resolves via scoped `IStoreContext` (defaulting to `"default"` store when unmapped), so zero-arg calls like `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()` keep working seamlessly while automatically scoping to the active store.
5. **Backward-Compatible REST, OpenAPI & Checkout Assets**
   - Never rename or remove existing routes or JSON fields; only append nullable/defaulted DTO properties.
   - Never return closed generic `PaginatedList<T>` from controllers (always concrete `*PageDto` types).
   - Keep checkout runtime script URLs stable at `/App_Plugins/Merchello/js/checkout/*`.
6. **Zero UX Disruption for Simple Single-Store Installs**
   - Hide the Backoffice Store Switcher when `stores.length <= 1` and hide translation pickers when only 1 Umbraco language is configured.
7. **Full Architecture, RBAC, Upgrade & Cluster-Safety Compliance (`AGENTS.md`)**
   - Every new Backoffice action declares an explicit `MerchelloAuthorizationPolicies.*` policy (verified by `BackofficeControllerAuthorizationCoverageTests`). To avoid locking out upgraded non-admin User Groups whose `Merchello.GranularPermissionsSeeded.v1` backfill already ran, **prefer reusing existing `Merchello.*` capability verbs** (e.g., `Discounts.*` for Gift Cards, `Orders.*` for Draft Orders/Print/Export, `Settings.*` for Multi-Store/Markets/Statuses), or—if introducing a brand-new verb—add a **versioned idempotent backfill key** (e.g., `.v2`) in `EnsureMerchelloPermissionsHandler` granting it to groups holding the parent capability.
   - All calculations remain exclusively in backend single-source-of-truth services; all new background jobs inherit `BackgroundService` and use `HostedServiceRuntimeGate` + `IServerRoleAccessor` + `ISeedDataInstallationState` guards.
   - **Dual-Branch Migration ID Parity (`v17/main` → `v18/main`):** Generate every EF Core migration **once** on `v17/main` (`2.x`) via `.\scripts\add-migration.ps1` and **merge/cherry-pick the exact same migration files (identical migration IDs)** onto `v18/main` (`3.x`) so sites upgrading from Umbraco 17 (`2.x`) to Umbraco 18 (`3.x`) never collide on duplicate `CREATE TABLE` / `ADD COLUMN` migrations.
   - Preserve `UpgradeDetectionHelper.IsV1ToV2Upgrade` compatibility so direct `v1.0.x → latest 2.x/3.x` jumps still trigger the 4-step Upgrade Assistant and pause `UnpaidInvoiceExpirationJob` cleanly.

---

## 3. Non-Breaking Compatibility Matrix (All 24 Gaps)

| # | Gap vs. Umbraco Commerce | Milestone | Binary / Source Safe? | DB Migration Safe? | Behavior Safe on Upgrade? | Existing Spec / Notes |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Zero-Value (`$0`) Checkout | **P1 — Implemented** | Additive fast-path + `ZeroPaymentProvider` | None required | Only triggers when `total == 0` | Completed in P1 (`AddMilestoneP1Features`) |
| 2 | Order-Value & Quantity Shipping Tiers | **P1 — Implemented** | Additive properties on `ShippingOption`/DTOs | 2 nullable JSON cols | `null` = existing flat/weight behavior | Completed in P1 (`AddMilestoneP1Features`) |
| 3 | Payment Method Fees / Surcharges | **P1 — Implemented** | Additive nullable fields on `PaymentMethodSetting`, `LineItemType.PaymentFee` | Nullable cols on `Invoice` / `PaymentMethodSetting` JSON | `null` = `0` fee | Completed in P1 (`AddMilestoneP1Features`) |
| 4 | Configurable Rounding (`Unit`/`Line`/`Total`), Origin Tax Source, Metric/Imperial, Price Freezing, `IInvoiceNumberGenerator` | **P1 — Implemented** | Additive store JSON settings + new `IPriceFreezerService` & `IInvoiceNumberGenerator` | Additive cols/JSON on `MerchelloStore` & `LineItem` | Defaults match current behavior (`Default`, `Destination`, `Metric`, `false`, `{Prefix}{Seq}`) | Completed in P1 (`AddMilestoneP1Features`) |
| 5 | Custom Order Sub-Statuses / Workflow Labels | **P1 — Implemented** | Keeps canonical `OrderStatus` enum untouched; new `CustomOrderStatus` entity | New table + nullable `Order.CustomOrderStatusId` | `null` = canonical status label/badge | Completed in P1 (`AddMilestoneP1Features`) |
| 6 | Customizable Print & Export Templates (Backoffice Invoice/Packing Slip/Pick List PDFs + CSV/XML) | **P1 — Implemented** | New `IOrderDocumentRenderer` + `IOrderExportRenderer` + new controller endpoints | New `merchelloDocumentTemplates` table | Purely additive endpoints/UI | Completed in P1 (`AddMilestoneP1Features`) |
| 7 | Gift Cards (Full Runtime + Split Tender) | **P2 — Implemented** | New services/DTOs/controllers; DIM/companion split-tender support | Paired `AddMilestoneP2Features` (`PinHash`, `ConcurrencyStamp`) | Opt-in when gift cards exist | Completed in P2 ([gift-cards.md](gift-cards.md)) |
| 8 | Customer Account Portal API + Drop-In `<merchello-account-portal>` & `<merchello-mini-cart>` | **P2 — Implemented** | New `CustomerAccountApiController` + `ICustomerAddressService` CRUD + opt-in Web Components | `merchelloCustomerAddresses` reused | Purely additive APIs & widgets | Completed in P2 ([customer-account-portal.md](customer-account-portal.md)) |
| 9 | True Draft Orders / Backoffice Carts + Expiring Payment Links | **P2 — Implemented** | New `DraftOrder` entities/service/controller; existing `POST /orders/manual` untouched | New `merchelloDraftOrders*` tables (`AddMilestoneP2Features`) | Purely additive | Completed in P2 (extends roadmap §4.1) |
| 10 | Composable Discount Rules (`ALL`/`ANY`/`FUNNEL`) + Pluggable `IDiscountRuleProvider` / `IPriceAdjuster` + Payment/Shipping/Country/Property Rules & Per-Currency Amounts | **P2 — Implemented** | New `ExtensionManager` interfaces; additive JSON cols + `merchelloDiscountCouponCodes` | Nullable `RuleTreeJson`, `CurrencyValuesJson`, `TieredConfigJson`, `IsBulkCodePool`, `RewardType` | `null` = existing discount evaluation | Completed in P2 (`AddMilestoneP2Features`) |
| 11 | Multi-Store / Multi-Site (`StoreId` + Ambient `IStoreContext` + `Store Picker`) | **P3 — Implemented** | Ambient `IStoreContext` + companion `IMerchelloMultiStoreService`; zero existing signature breaks | Paired `AddMilestoneP3MultiStore` (`merchelloStoreDomains`/`Products`/`Warehouses`, nullable `StoreId`, filtered unique indexes) | `"default"` store resolved automatically; hidden UI when 1 store | Completed in P3 (extends roadmap §1.1) |
| 12 | Tax-Inclusive (Gross) Base Catalog Pricing | **P4 — Implemented** | Additive `bool PricesIncludeTax = false` on RORO inputs & `TaxCalculationRequest` | Non-null `DEFAULT 0` on `MerchelloStore`/`Invoice`/`Basket` | `false` by default = identical NET math | Completed in P4 (extends roadmap §1.3) |
| 13 | Markets & Fixed Multi-Currency Price Lists (+ Member/Tier Pricing) | **P4 — Implemented** | New `IPriceListService` + optional pricing resolution inside `StorefrontContextService` | New `merchelloMarkets*` & `merchelloPriceLists*` tables | Falls back to live FX when no price list matches | Completed in P4 (extends roadmap §1.2) |
| 14 | Multi-Language / Localization (Catalog, URLs, Checkout, Emails, Backoffice) | **P4 — Implemented** | Additive `*Translation` tables + `ICheckoutLocalizationService`; base cols remain default culture | New `*Translation` tables + nullable `Culture` cols | Fallback to default culture = zero change on single-language sites | Completed in P4 (extends roadmap §1.4) |
| 15 | Multi-Gateway Subscriptions & Mixed Carts (Stripe, PayPal, Braintree) | **P5 — Implemented** | Companion `ISubscriptionPaymentProvider` interface (no breaking `IPaymentProvider` changes) | Tables & `ProductRoot` cols **already exist** | Opt-in per `IsSubscriptionProduct` | Completed in P5 ([subscriptions.md](subscriptions.md)) |
| 16 | Product Bundles / Composite Products | **P5 — Implemented** | Additive `IsBundle` (default `false`) + `ProductBundleComponent` + component stock branch | New table + `DEFAULT 0` cols on `Product` | Only runs when `product.IsBundle == true` | Completed in P5 (extends roadmap §2.3) |
| 17 | Product Publishing Lifecycle (`Draft`/`Active`/`Archived`/Scheduled) | **P5 — Implemented** | Additive `ProductStatus` enum + schedule dates | `Status DEFAULT 10 (Active)` + nullable dates | All existing products default to `Active` | Completed in P5 (extends roadmap §2.1) |
| 18 | External `IProductAdapter` / Dynamic Pricing & Custom Line-Item Inputs + Protected Properties | **P5 — Implemented** | New `IProductAdapter` / `IProductPricingResolver` (default DB impl) + `OptionInputType DEFAULT 0` | Nullable `CustomPropertiesJson` / `ProtectedExtendedDataJson` | Default `Select` + default DB adapter = zero change | Completed in P5 (extends roadmap §4.5) |
| 19 | Public Headless Storefront Catalog API + Pluggable Product Search | **P5 — Implemented** | Purely additive `/api/merchello/storefront/catalog/*` + `ISearchProvider` | `merchelloSearchProviderSettings` **already exists** | Purely additive endpoints | Completed in P5 (roadmap §6.6 + [product-search.md](product-search.md)) |
| 20 | Agency Config Sync (`Umbraco.Community.Merchello.uSync`, Deploy Connector, Core JSON Config Export/Import) | **P6 — Implemented** | Separate optional companion NuGet packages + additive Core service | None required | Opt-in companion packages | Completed in P6 |
| 21 | Public `Umbraco.Community.Merchello.Testing` NuGet Package | **P6 — Implemented** | New standalone companion NuGet package | None required | Zero runtime impact | Completed in P6 |
| 22 | Backoffice UI Extension Manifests (`merchelloAnalyticsWidget`, `merchelloOrderLineAction`, `merchelloOrderProperty`, `merchelloBulkAction`) | **P6 — Implemented** | Additive Umbraco Backoffice manifest types | None required | Purely additive UI slots | Completed in P6 |
| 23 | Additional European Payment Providers (Buckaroo, Nets, Opayo, Kustom, Standalone Klarna) | **P6 — Implemented** | Additive `IPaymentProvider` implementations (built-in or companion packages) | None (reuses TPH `merchelloProviderConfigurations`) | Disabled until merchant configures | Completed in P6 |
| 24 | Measurement Units & Storefront Polish (Metric/Imperial + Drop-In Mini-Cart) | **P1 & P2 — Implemented** | Additive settings + standalone Lit Web Component | Store JSON setting | Defaults to Metric | Measurement Units done in P1; Mini-Cart & Account Portal done in P2 |

---

## 4. Detailed Milestone Execution Plan (`P1` → `P7`)

```mermaid
flowchart TD
    P1["Milestone P1 (2.x+1 / 3.x+1)\nCheckout, Shipping, Calc Controls,\nCustom Sub-Statuses & Print/Export Templates"]
    P2["Milestone P2 (2.x+2 / 3.x+2)\nGift Cards, Customer Portal + Mini-Cart,\nDraft Orders & Composable Discount Engine"]
    P3["Milestone P3 (2.x+3 / 3.x+3)\nMulti-Store Foundation\n(Ambient IStoreContext + Filtered Indexes)"]
    P4["Milestone P4 (2.x+4 / 3.x+4)\nTax-Inclusive Gross Pricing,\nMarkets/Price Lists & Multi-Language (i18n)"]
    P5["Milestone P5 (2.x+5 / 3.x+5)\nMulti-Gateway Subscriptions, Bundles,\nProduct Lifecycle, Adapters & Headless Catalog"]
    P6["Milestone P6 (2.x+6 / 3.x+6)\nuSync/Deploy Packages, Testing NuGet,\nUI Extension Hooks & EU Gateways"]
    P7["Milestone P7 (Final Polish)\nDocumentation Architecture Revamp,\nPositioning, Screenshots & Marketplace Refresh"]

    P1 --> P2
    P2 --> P3
    P3 --> P4
    P4 --> P5
    P5 --> P6
    P6 --> P7
```

---

### Milestone P1 — Checkout, Shipping, Calculation Controls, Custom Sub-Statuses & Print/Export Templates *(Implemented)*

**Goal:** Eliminate every quick-win functional nitpick in 1–2 sprints with minimal schema churn and immediate merchant value.

#### P1.1 Zero-Value (`$0`) Checkout
- **Backend:**
  - Add `CompleteZeroTotalCheckoutAsync` in `CheckoutPaymentsOrchestrationService` (`POST /api/merchello/checkout/complete-free-order`) AND register an internal `ZeroPaymentProvider` (`"zero"`, auto-enabled for `$0` baskets, never displayed when `total > 0`).
  - Re-verify server-side via `ICheckoutService.CalculateBasketAsync()` that `basket.Total == 0m` (reject with `400` if stale/non-zero), validate addresses, digital-product auth, and stock, create `Invoice` + `Order`(s) atomically, record a `$0` `Payment` (`PaymentMethod = "zero"`, `PaymentSuccess = true`), publish deferred notifications, and auto-complete digital-only orders.
- **Frontend (`Client/src/checkout/`):**
  - When calculated basket total equals `0`, hide payment gateway widgets and display a clean *"No payment required — Complete Order"* button posting to `/complete-free-order`.
- **Tests:** 100%-off discount checkout, free digital product checkout, tamper attempt where cart changes to `> 0` before submission.

#### P1.2 Order-Value & Item-Quantity Shipping Rate Tiers
- **Schema:** Add nullable `ShippingPriceTiersJson` and `ShippingQuantityTiersJson` columns to `merchelloShippingOptions` (EF migration SQLite + SQL Server).
- **Models (`Merchello.Core/Shipping/Models/`):**
  - `ShippingPriceTier` (`CountryCode`, `RegionCode?`, `MinOrderTotal`, `MaxOrderTotal?`, `RateMode`: `FixedPerOrder | PercentageOfSubtotal`, `Rate`, `IncludeTaxInThreshold`)
  - `ShippingQuantityTier` (`CountryCode`, `RegionCode?`, `MinQuantity`, `MaxQuantity?`, `RateMode`: `FixedPerOrder | FixedPerItem`, `Rate`)
- **Logic (`FlatRateShippingProvider` & `IShippingCostResolver`):** Evaluate region-matched price/quantity tiers alongside existing weight tiers and postcode surcharges/exclusions; when both are `null`, existing logic runs untouched.
- **Backoffice UI:** Add Price Tiers and Quantity Tiers tabs inside the Flat-Rate Shipping Option editor modal.

#### P1.3 Payment Method Fees / Surcharges
- **Schema & Models:**
  - Add optional `FeeType` (`None = 0`, `FixedAmount = 1`, `Percentage = 2`), `FeeAmount` (`decimal?`), `FeeTaxGroupId` (`Guid?`), and `FeeSku` (`string?`) to `PaymentMethodSetting` (persisted inside existing provider `SettingsJson` — **zero breaking schema impact**).
  - Add `LineItemType.PaymentFee = 50` (additive enum member) and nullable `PaymentFee` / `PaymentFeeInStoreCurrency` columns on `Invoice` and `Basket`.
- **Calculation & UX:** Wire into `ICheckoutService.CalculateBasketAsync()` and `ITaxOrchestrationService` when a payment method with a fee is selected in `CheckoutSession`; render a clear fee badge (`+£2.50 fee`) on payment method cards in the Checkout SPA and break out the fee line in the order summary.
- **Compliance Note:** Add a Backoffice help notice warning merchants about UK/EU PSD2 consumer card surcharge restrictions (intended primarily for B2B, COD, invoice, or region-permitted payment methods).

#### P1.4 Store Calculation Controls, Price Freezing & Order Number Templates
- **Store Settings (persisted in `MerchelloStore` additive JSON/columns, all backward-compatible defaults):**
  - `OrderRoundingMode` enum (`Default = 0` [matches existing `2.x` math], `Unit = 10`, `Line = 20`, `Total = 30`) honored in `ITaxCalculationService` & `BasketCalculationService`.
  - `TaxCalculationSource` enum (`Destination = 0` [default], `Origin = 10`) honored in `TaxOrchestrationService` (when `Origin`, resolves tax rate from warehouse/store origin address rather than shipping address).
  - `MeasurementSystem` enum (`Metric = 0` [default], `Imperial = 10`) controlling Backoffice weight/dimension input/display conversion (`kg <-> lb`, `cm <-> in`) while keeping canonical DB storage in metric (`WeightKg`, `LengthCm`, `WidthCm`, `HeightCm`).
  - `FreezeBasketPrices` (`bool`, default `false`) + `PriceFreezeDurationMinutes` (`int`, default `1440`) + `IPriceFreezerService` (`FreezePrice`, `ThawPricesAsync(ThawPricesParameters)`) using additive nullable `FrozenUnitPrice` / `PriceFrozenAtUtc` columns on basket `LineItem`s.
  - `InvoiceNumberTemplate` (`string?`, default `null` → existing `{InvoiceNumberPrefix}{seq}`; supports tokens `{Prefix}`, `{Seq}`, `{Seq:D6}`, `{Year}`, `{Month}`, `{StoreKey}`) backed by a new DI-replaceable `IInvoiceNumberGenerator` (default `SequentialInvoiceNumberGenerator`, plus optional `CompactSortableInvoiceNumberGenerator`).
- **Backoffice UI:** Surface under `Settings > Store Settings` (General / Tax / Orders sections) with a live preview badge for `InvoiceNumberTemplate` (e.g., `Preview: INV-2026-000042`) and clear unit labels (`kg`/`lb`, `cm`/`in`) across product & package forms.

#### P1.5 Custom Order Sub-Statuses / Workflow Labels
- **Design (Preserves Core State-Machine Integrity):** Never modify existing `OrderStatus` enum values (`Pending`..`FulfilmentFailed`) so inventory, fulfilment, and reporting invariants remain 100% bulletproof.
- **Schema:**
  - New `merchelloCustomOrderStatuses` table (`Id`, `Alias` unique, `Name`, `ColorHex`, `MappedOrderStatus` (`OrderStatus`), `SortOrder`, `IsActive`, `TriggerEmailTopic?`, `TriggerWebhookTopic?`).
  - Nullable `CustomOrderStatusId` FK (`SetNull`) on `merchelloOrders`.
- **Services & Notifications:** `ICustomOrderStatusService`, `CustomOrderStatusesApiController` (`MerchelloAuthorizationPolicies.SettingsWrite` / `OrdersWrite`), publishes `OrderCustomStatusChangedNotification` + optional email/webhook dispatch via `OutboundDelivery`.
- **Backoffice UI:** Manage statuses under `Settings > Order Statuses`; render custom badge color & label on order lists/detail views with quick status switcher.

#### P1.6 Customizable Print & Export Templates (Invoice PDF, Packing Slip PDF, Pick List PDF, CSV/XML)
- **Schema:** New `merchelloDocumentTemplates` table (`Id`, `StoreId?`, `TemplateType`: `Print = 0 | Export = 1`, `EntityType`: `Invoice | Order | Shipment`, `Alias` unique, `Name`, `ViewPath` or `TemplateContent`, `OutputFormat`: `Pdf | Html | Csv | Xml | Json`, `IsDefault`, `IsEnabled`, `SortOrder`).
- **Services (`Merchello.Core/Accounting/Documents/`):**
  - Pluggable `IOrderDocumentRenderer` (default built-in PDFsharp/Razor renderer generating **Invoice / Tax Receipt PDF**, **Packing Slip PDF**, and **Batch Warehouse Pick List PDF**; agency-overridable via `~/Views/Merchello/Print/` and `~/Views/Merchello/Export/`).
  - Pluggable `IOrderExportRenderer` rendering single or multi-order CSV/XML/JSON exports.
- **API (`OrdersApiController`):**
  - `GET /umbraco/api/v1/orders/{invoiceId:guid}/invoice-pdf`
  - `GET /umbraco/api/v1/orders/{orderId:guid}/packing-slip-pdf`
  - `POST /umbraco/api/v1/orders/batch-print` (`DocumentType` / `TemplateId`, `Ids[]`)
  - `POST /umbraco/api/v1/orders/batch-export` (`TemplateId`, `Ids[]`)
- **Backoffice UI:** Single-order *"Print Invoice"*, *"Print Packing Slip"*, *"Export"* buttons + multi-select bulk Print/Export toolbar on Orders workspace + `Settings > Document Templates` manager.

---

### Milestone P2 — Gift Cards, Customer Portal + Mini-Cart, Draft Orders & Composable Discount Engine *(Implemented)*

**Goal:** Deliver the biggest storefront & backoffice commercial features already scaffolded in DB or requested daily by Umbraco Commerce users.

#### P2.1 Gift Cards (Full Runtime + Split Tender)
- Implement [gift-cards.md](gift-cards.md) on the **already-migrated** `merchelloGiftCards` and `merchelloGiftCardTransactions` tables:
  - `GiftCardFactory`, `IGiftCardService` / `GiftCardService` (create, purchase-triggered generation on configurable `OrderStatus` or payment, configurable code template & expiry, activate, redeem with row-level concurrency safety, reload, refund-back, suspend, cancel, balance lookup).
  - Split-tender checkout support: apply 1+ gift cards in `CheckoutSession` (reduces remaining gateway charge; if remaining balance hits `$0`, completes cleanly via **P1.1 Zero-Value Checkout**!).
  - New `GiftCardEmailHandler` (digital delivery email with code, PIN, personal message, expiry) + `GiftCardExpirationJob` (`HostedServiceRuntimeGate` + `SchedulingPublisher`).
  - Backoffice `GiftCardsApiController` + `Client/src/gift-cards/` workspace under **Catalog & Marketing** (`<uui-table>` list, issue/bulk-generate modal, balance adjustment, transaction ledger, resend email) + Storefront Checkout SPA multi-gift-card input & applied balance chips showing remaining gateway due.
  - **GDPR & Merge Alignment:** Register a `GiftCard` `IDsarExportContributor`, scrub `RecipientEmail`/`RecipientName`/`PersonalMessage` in `CustomerPrivacyService.EraseCustomerAsync` (preserving financial ledger amounts), and repoint `PurchasedByCustomerId`/`IssuedToCustomerId` in `CustomerMergeService`.

#### P2.2 Customer Account Portal API + Drop-In `<merchello-account-portal>` & `<merchello-mini-cart>`
- Implement [customer-account-portal.md](customer-account-portal.md) on the **already-migrated** `merchelloCustomerAddresses` table:
  - Complete `ICustomerAddressService` CRUD (add/update/delete/set-default billing & shipping addresses) + expose in Backoffice `CustomersApiController` AND Member-authenticated `CustomerAccountApiController` (`/api/merchello/account/*`: `GET/PUT /profile`, `GET /orders`, `GET /orders/{id}`, `POST /orders/{id}/reorder`, `GET/POST/PUT/DELETE /addresses`, `GET /gift-cards`, `GET /downloads`, `GET /payment-methods`).
  - Add `GET /api/merchello/checkout/saved-addresses` so logged-in members pick saved addresses in checkout.
  - **Drop-In Storefront Web Components (`Client/src/storefront-widgets/`):**
    - Compiled via Vite alongside `checkout-app.js` to stable unhashed URLs (`/App_Plugins/Merchello/js/storefront/account-portal.js` & `mini-cart.js`), zero CDN dependencies, sharing checkout CSS custom properties (`--color-primary`, `--color-accent`, `--color-error`) and Umbraco Member cookie auth (`credentials: "same-origin"`).
    - `<merchello-account-portal>`: drop-in My Account UI (sign-in prompt, profile, saved addresses CRUD, order history/tracking, 1-click reorder, gift card balances, saved cards, digital downloads — matching & exceeding `Umbraco.Commerce.Portal`).
    - `<merchello-mini-cart>`: drop-in slide-out cart drawer Web Component wired to `/api/merchello/storefront/basket` with live quantity stepper, discount code input, upsell strip, and checkout CTA (matching `Umbraco.Commerce.Cart`).

#### P2.3 True Draft Orders / Backoffice Quotes (with Expiring Payment Links)
- **Schema:** New `merchelloDraftOrders` & `merchelloDraftOrderLineItems` tables (`DraftNumber`, `Status`: `Open | LinkSent | Completed | Expired | Cancelled`, `CustomerId?`, addresses, `CurrencyCode`, `TaxExempt`, catalog/custom items, shipping & discount overrides, `ReserveInventoryUntilUtc?`, `PaymentLinkUrl?`, `PaymentLinkExpiresAtUtc?`, `PaymentLinkLandingUrl?`, `ConvertedInvoiceId?`, `Notes`).
- **Services & Jobs:** `IDraftOrderService`, `DraftOrderFactory`, `DraftOrderExpiryJob` (releases timed inventory holds & marks expired links).
- **Payment Link Flow:** Generate expiring pay-by-link (configurable validity minutes + custom landing URL + copy/email directly from Backoffice), routing customers to a hosted draft checkout (`/checkout/draft/{token}`) that converts atomically to a finalized `Invoice` + `Order` (`Invoice.Source = Constants.InvoiceSources.Draft`) only when paid/confirmed.
- **Backoffice UI & GDPR:** `Draft Orders` menu item under **Sales** + create/edit workspace (live tax/shipping preview, temporary stock hold toggle, *"Generate Payment Link"* modal with expiry minutes & landing URL, *"Download Quote PDF"*, *"Convert to Order"*). Keep existing `POST /orders/manual` untouched. Wire `DraftOrder` PII scrubbing into `CustomerPrivacyService`, `IDsarExportContributor`, and `CustomerMergeService`.

#### P2.4 Composable Discount Rule Engine (`ALL`/`ANY`/`FUNNEL`) & Pluggable Providers
- **Schema:** Add nullable `RuleTreeJson` and `CurrencyValuesJson` (`Dictionary<string, decimal>` per-currency fixed overrides) to `merchelloDiscounts`.
- **Extensibility (`ExtensionManager`):**
  - `IDiscountRuleProvider` (evaluates order or order-line rule nodes; supports `ALL`, `ANY`, and sequential `FUNNEL` item filtering).
  - `IPriceAdjuster` & `IAmountAdjuster` (custom developer-registered order/line price & tender adjustments with audit metadata, matching Umbraco Commerce's adjuster pipeline).
- **Built-In New Rule & Reward Providers:**
  - `PaymentMethodDiscountRule` (e.g., 5% off for Bank Transfer)
  - `ShippingMethodDiscountRule` (e.g., discount for specific carrier/service)
  - `CountryDiscountRule` (billing or shipping country rule usable on **any** discount category, not just Free Shipping)
  - `OrderPropertyDiscountRule` & `LineItemPropertyDiscountRule` (matches custom/extended data keys)
  - `PaymentFeeReward` (waive or reduce P1.3 payment method fees)
  - Plus **Bulk Unique Coupon Code Sets** (roadmap §5.1) & **Tiered/Volume Discounts** (roadmap §5.2) when touching the discount engine.
- **Backoffice UI & Compatibility:** Existing discounts with `RuleTreeJson == null` run through the exact existing `DiscountEngine` path untouched. Discount editor gains an opt-in **"Advanced Rule Builder"** card UI supporting nested `Match ALL` / `Match ANY` / `FUNNEL (Filter Items)` groups, pluggable rule dropdowns, and a per-currency fixed-amount override table.

---

### Milestone P3 — Multi-Store Foundation (100% Non-Breaking Additive Architecture) *(Implemented)*

**Goal:** Match Umbraco Commerce's flagship multi-site / multi-store capability inside a single Umbraco installation without breaking a single existing `2.x`/`3.x` API or database!

#### P3.1 Additive Schema & Filtered Unique Indexes
- **Extend `merchelloStores`:** Add `IsDefault` (`bool`, SQL migration backfills `StoreKey == "default"` to `true`), `DisplayName` (`string(200)`), `IsActive` (`bool`, default `true`), `SortOrder` (`int`, default `0`).
- **New `merchelloStoreDomains` table:** `Id`, `StoreId` (FK → `merchelloStores`), `UmbracoRootKey` (`Guid?`, indexed), `Hostname` (`string(255)?`, normalized lowercase), `Culture` (`string(20)?`), `IsPrimary` (`bool`).
- **New `merchelloStoreProducts` & `merchelloStoreWarehouses` optional visibility tables:** When empty for a store, store inherits all products/warehouses (zero setup friction); when populated, restricts catalog/warehouses per store.
- **Add nullable `StoreId` (`Guid?`, indexed, FK `Restrict`/`NoAction`) to store-scoped tables:**
  - Transactional: `Basket`, `Invoice`, `Order`, `AbandonedCheckout`, `DraftOrder`, `GiftCard`, `OutboundDelivery`.
  - Configuration: `ProviderConfiguration`, `Discount`, `EmailConfiguration`, `WebhookSubscription`, `ProductFeed`, `ShippingTaxOverride`, `CustomOrderStatus`, `DocumentTemplate`.
  - **Filtered Unique Indexes (SQLite + SQL Server):** Replace global unique indexes on `ProviderConfiguration(ProviderType, ProviderKey)`, `Discount(Code)`, `Invoice(InvoiceNumber)`, `ProductFeed(Slug)`, `ShippingTaxOverride(CountryCode, RegionCode)` with paired filtered unique indexes using the exact SQLite + SQL Server syntax already verified in `ShippingTaxOverrideDbMapping.cs` (`.HasFilter("[StoreId] IS NULL")` for legacy/global rows and `.HasFilter("[StoreId] IS NOT NULL")` including `StoreId` for store-scoped rows), so legacy `StoreId = NULL` rows migrate cleanly with zero data rewrite risk!

#### P3.2 Ambient `IStoreContext` & Zero-Break Service Layer
- **New `IStoreContext` (scoped):**
  - Exposes `CurrentStoreId` (`Guid`), `CurrentStoreKey` (`string`), `IsMultiStoreActive` (`bool`), and `IDisposable BeginScope(Guid storeId)` for background jobs & cross-store operations.
- **Resolution Middleware (`MerchelloStoreContextMiddleware`):**
  1. Explicit `X-Merchello-Store` header or `?storeId=` query param (validated against Backoffice RBAC store access when on `/umbraco/api/v1/*`).
  2. Umbraco `IPublishedRequest` root node ancestor lookup → `Store Picker` property (`merchelloStorePicker`) OR `merchelloStoreDomains.UmbracoRootKey`.
  3. Request `Host` (+ optional path prefix) match in `merchelloStoreDomains`.
  4. Fallback to the `IsDefault = true` (`"default"`) store.
- **Zero-Break Existing Services:**
  - `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()` reads `IStoreContext.CurrentStoreId` automatically; add companion `IMerchelloMultiStoreService` for store CRUD, domain bindings, and store cloning.
  - Partition `ICacheService` keys/tags with `store:{storeId}:` prefix while retaining invalidation compatibility in `MerchelloCacheRefresher`.
  - Add optional per-store access restriction in Umbraco User Group permissions (empty list = access to all stores, matching existing `2.x` behavior!).

#### P3.3 Multi-Store Backoffice UI, UX & Client Architecture
Follows `docs/internal/backoffice-ui.md` strictly (UUI/Umbraco primitives, grouped RBAC sidebar, zero single-store clutter):

- **Zero Clutter for Single-Store Installs:**
  - Introduce a reactive manifest condition `Merchello.Condition.MultiStore` (`stores.length > 1`).
  - While only 1 store exists, the sidebar Store Switcher, workspace store badges, and "All Stores" filter pills stay **completely hidden** — existing single-store merchants see zero UI change.
  - A new `Stores` menu item under **Configuration & Developer** (gated on `MERCHELLO_PERMISSIONS.settingsRead`) provides a clean discovery path to click **"Add Store"** whenever a merchant is ready to expand to multi-store.
- **Pinned Sidebar Store Switcher (Superior to Umbraco Commerce's Duplicated Trees):**
  - Register a custom `sectionSidebarApp` (`alias: "Merchello.SidebarApp.StoreSwitcher"`, `weight: 500` — pinned right above `Sales` `weight: 400`, gated by `Umb.Condition.SectionAlias` + `Merchello.Condition.MultiStore`) instead of duplicating Orders/Discounts/Analytics trees under every store node.
  - Renders a compact `uui-popover-container` / combobox trigger showing **Store Name**, **Currency pill** (e.g., `UK Brand · GBP`), and **Store Mode indicator**, with instant search when managing 5+ stores and a quick *"Manage Stores"* link for users with `Settings.Read`.
  - Users restricted to a single store via User Group permissions see a read-only store badge (no switcher dropdown) so they cannot attempt unauthorized switches.
- **Tab-Isolated Client State & Automatic Header Propagation (`Client/src/stores/` + `Client/src/api/`):**
  - Add `active-store.ts` + Lit reactive controller `MerchelloActiveStoreController` (mirroring `MerchelloPermissionsController`).
  - Persist `activeStoreId` in **`sessionStorage`** (tab-isolated so opening Store A in Tab 1 and Store B in Tab 2 never clobbers each other) with fallback to the user's last accessible store / default store.
  - Wire `apiConfig.getActiveStoreId` into `MerchelloApi.getHeaders()` (`src/api/merchello-api.ts`) so **every** `/umbraco/api/v1/*` request automatically carries `X-Merchello-Store: <storeId>` (and SignalR hubs `MerchelloPresenceHub` / `MerchelloDataSyncHub` include store context).
  - On store switch:
    1. If the user is on a store-scoped **detail/edit workspace** (e.g., editing Order `#1042` from UK Brand), trigger `MerchelloSaveShortcutController`'s dirty-changes guard (`UMB_DISCARD_CHANGES_MODAL`) and cleanly redirect to that section's **list view** (`Orders`) rather than throwing a `404` on the other store.
    2. Call `refreshStoreSettings()` (`src/api/store-settings.ts`) so currency symbol, formatting, and `StoreMode` (`Simple` vs `Advanced` — driving `Merchello.Condition.StoreMode` in the Logistics sidebar!) update immediately for the newly selected store.
    3. Emit `merchello:store-changed` so mounted list/dashboard views re-fetch cleanly without a full page reload.
- **Clear Mental Model — Store-Scoped vs. Shared (Global) Views:**
  - **Store-Scoped (filtered automatically by Active Store; subtle header context pill `Store: UK Brand (GBP)`):** Orders, Draft Orders, Outstanding, Abandoned Checkouts, Analytics & Overview Dashboard (with an optional **"All Stores"** aggregate toggle on Orders & Overview Dashboard for users with access to 2+ stores, showing a Store column/badge and converting totals via locked FX rates), Discounts, Gift Cards, Upsells, Product Feeds, Store Settings, Markets/Price Lists (`P4`), Custom Order Statuses, Document Templates, Emails, and Webhooks.
  - **Shared / Global with Optional Store Visibility (prevents duplicating 10,000 SKUs across brands):**
    - **Products, Collections, Filters, Types:** Shared master catalog by default. `ProductRoot` editor adds a **"Store Availability"** `uui-box` (shown only when `isMultiStore`) letting merchants pick `All Stores (Default)` vs specific store checkboxes; Products list adds a filter pill (`Current Store` | `All Catalog`).
    - **Warehouses & Suppliers:** Shared physical inventory network by default; each Store's workspace can optionally restrict which warehouses fulfil for that store (`All Warehouses` vs `Assigned Warehouses`).
    - **Customers & Segments:** Shared customer directory (preserving unique email & cross-store GDPR/Merge integrity), with a `Current Store Customers` / `All Customers` filter pill and a **Store badge** next to each order on the Customer detail screen.
  - **DataSync Safety Banner:** When importing orders/sessions in multi-store mode, DataSync displays an explicit target banner (`Target Store: UK Brand (GBP)`) so staff never import data into the wrong store by mistake.
- **Dedicated `Stores` Management Workspace (`Client/src/stores/`):**
  - **List View (`<uui-table>`):** Store Name, `StoreKey`, Currency, Store Mode, Bound Umbraco Sites/Domains count, `Default` / `Active` badges, and row actions (`Switch to Store`, `Edit`, `Clone`, `Archive`).
  - **Create / Clone Store Sidebar Modal (`umb-body-layout` + `modalLayoutStyles`):** Name, `StoreKey`, Currency, Default Country, Store Mode, optional **"Clone settings from existing store"** toggle (copies Tax Groups, Shipping Options, Email/Print Templates, Custom Statuses, Checkout Branding — never orders, customers, or encrypted provider secrets), and Umbraco Site binding via `<umb-input-document>`.
  - **Store Detail Workspace (`umb-workspace-editor` with tabs):**
    1. `General & Branding` (identity, currency, store mode, checkout/policies/reminders — seamlessly reusing existing `StoreConfiguration` tabs scoped to this store)
    2. `Domains & Umbraco Sites` (bind Umbraco root nodes via `<umb-input-document>` + hostnames/cultures + primary domain toggle)
    3. `Catalog & Warehouses` (`All Products` vs restricted store catalog; `All Warehouses` vs assigned warehouses + default warehouse)
    4. `Providers` (**Inherit Global vs. Store Override UX:** each Payment/Shipping/Tax/Fulfilment provider shows a `Global` or `Store Override` badge; merchants configure Stripe once globally or click **"Override for {Store Name}"** to supply separate entity credentials, with a 1-click **"Revert to Global"** action and standard `MASKED_PROVIDER_SECRET` handling)
    5. `Permissions` (select allowed Umbraco User Groups via `<umb-user-group-input>`; empty = accessible to all groups with `Merchello.Section`)
- **Umbraco CMS Content Editor Integration (`Merchello.PropertyEditorUi.StorePicker`):**
  - Native Umbraco v17/v18 `propertyEditorUi` (`propertyEditorSchemaAlias: "Umbraco.Plain.String"`) allowing content editors to pick a Merchello Store directly on any site root Document Type (displaying Store Name, `StoreKey`, Currency, and Default badge) — matching Umbraco Commerce's `Store Picker` ergonomics.

#### P3.4 Critical Cross-Cutting Multi-Store Safeguards (Verified Against `src/`)
1. **Stateful `*ProviderManager` Credential Isolation (CRITICAL):**
   - `PaymentProviderManager`, `TaxProviderManager`, `ShippingProviderManager`, `FulfilmentProviderManager`, `ExchangeRateProviderManager`, and `AddressLookupProviderManager` currently hold a single cached provider list (`_cachedProviders`) where `provider.ConfigureAsync(setting)` mutates state on the instance.
   - **Required design:** Partition the cache into `ConcurrentDictionary<Guid, StoreProviderCacheEntry>` keyed by `storeId` (with `Guid.Empty` for Global defaults). For any store having a **Store Override** row (`StoreId == storeId`), instantiate a **dedicated isolated provider instance** (`extensionManager.GetInstances<T>(useCaching: false, ...)`) inside that store's scope and configure it independently — **never share a configured provider instance between two stores with different credentials**. Stores inheriting Global config share the `Guid.Empty` entry cleanly.
2. **Store-Scoped Inbound Webhooks (`PaymentWebhookController` & `FulfilmentWebhookController`):**
   - Inbound webhooks from Stripe/PayPal/Mollie/ShipBob carry no `X-Merchello-Store` header. Keep existing `[HttpPost("{providerAlias}")]` working identically for global/default store webhooks, AND add `[HttpPost("{providerAlias}/{storeKey}")]` on both controllers, resolving `storeKey → StoreId` and entering `storeContext.BeginScope(storeId)` *before* loading the provider and validating signatures.
   - Display the exact copyable store-scoped webhook URL (`.../webhooks/payments/{providerAlias}/{storeKey}`) in the Backoffice Provider Override modal.
3. **Background Jobs Outside HTTP Context:**
   - Verified jobs calling `GetRuntimeSettingsAsync()` without an HTTP request (`InvoiceReminderJob`, `UnpaidInvoiceExpirationJob`, `AbandonedCheckoutDetectionJob`, `ExchangeRateRefreshJob`, plus `ProductFeedRefreshJob`, `DiscountStatusJob`, `UpsellStatusJob`, `DraftOrderExpiryJob`, `GiftCardExpirationJob`) MUST iterate active `MerchelloStore` records inside `using (storeContext.BeginScope(store.Id))` (or scope from `entity.StoreId` per record for `OutboundDeliveryJob`) so each store uses its own currency, email sender/branding, expiration window, and schedule. `ExchangeRateRefreshJob` must refresh rates for every distinct `StoreCurrencyCode` across active stores.
4. **`MerchelloCacheRefresher`-Safe Key Partitioning:**
   - `MerchelloCacheRefresher` clears all cache via `^merchello:` and prefixes via `^merchello:{prefix}:`. Store-partitioned keys MUST keep `merchello:` first — format: **`merchello:s:{storeId:N}:{domain}:{key}`** — and update `MerchelloCacheRefresher.ResolvePrefixForTag` so both store-scoped and global tag invalidation work reliably across load-balanced nodes.
5. **MCP Server, Umbraco.AI, Umbraco Automate & UCP Multi-Store Alignment (CRITICAL — Zero Breakage):**
   - **MCP Server (`src/Merchello.Core/Mcp/`):** Add nullable `StoreId` to `McpActionProposal`, `McpApiKey`, and `McpOAuthGrant` (`NULL` = default or user-permitted stores); accept optional `storeKey` on MCP tools enforcing live Umbraco User Group per-store access intersection.
   - **Umbraco.AI (`src/Merchello.AI/`, `Client/src/ai/`):** Keep all 6 `IAIEntityAdapter`s, 7 scopes, 18 tools, and `MerchelloKnowledgeSet` 100% backward-compatible and **singleton-safe** (always inject `IServiceScopeFactory` and resolve `IStoreContext`, `IMerchelloAIToolAuthorizer`, and scoped services inside a scope — never direct scoped constructor injection). Add optional `storeKey`/`storeId` filtering (defaulting to `"default"` store when omitted), enforce per-store User Group access in `IMerchelloAIToolAuthorizer`, and preserve zero-dependency `uaiEntityAdapter` manifests + reactive workspace `unique` observables.
   - **Umbraco Automate (`src/Merchello.Automate/`, `Client/src/automate/`):** Keep all 28 triggers, 25 actions, 4 passive Backoffice pickers, `MerchelloAutomateNotificationBridgeHandler` (`Priority 2250`), `MerchelloAutomateAuthorizationMiddleware`, `MerchelloTriggerDispatchAuthorizer`, loop protection (`MerchelloAutomateRecursionContext`), `AllowFinancialMutations`, store-currency refund caps + anti-split checks, zero-PII `CustomerErased`, and zero-secret digital delivery **100% intact and singleton-safe** (`IServiceScopeFactory` only). Add optional `StoreId`/`StoreKey` output fields on `MerchelloAutomateBridgeNotificationBase`, optional `StoreId` trigger filter on `MerchelloNotificationTriggerBase` (empty = match all stores, matching `Umbraco.Commerce.Automate` with zero breaking changes), optional `StoreId` on `MerchelloActionBase` (entering `IStoreContext.BeginScope(storeId)` when set), store-access checks in middleware/dispatch authorizer, and Store Picker support for workflow configuration.
   - **UCP (`2026-08-25`):** Resolve `IStoreContext` on `/.well-known/ucp`, `/api/v1/catalog`, `/api/v1/carts`, `/api/v1/checkout-sessions`, and `/api/v1/orders` via host/domain binding or `X-Merchello-Store`.

---

### Milestone P4 — Tax-Inclusive (Gross) Pricing, Markets / Fixed Price Lists & Multi-Language (i18n) — *Implemented & Verified (`2.x`)*

**Goal:** Deliver full UK/EU/Global commercial parity (the #1 reason European agencies pick Umbraco Commerce today).

#### P4.1 Tax-Inclusive (Gross) Base Catalog Pricing
- **Schema & Settings:** Add `PricesIncludeTax` (`bool`, `DEFAULT 0`) + `ShippingPricesIncludeTax` (`bool`, `DEFAULT 0`) + `EnableCrossBorderDynamicVat` (`bool`, `DEFAULT 0`) + `HomeTaxCountryCode` (`string(2)?`) to `MerchelloStore` (with per-`Market` override), plus snapshot `PricesIncludeTax` on `Basket` and `Invoice`.
- **Single-Source-of-Truth Math (`ITaxCalculationService` & `ITaxOrchestrationService`):**
  - Extend RORO models `LineItemTaxInput`, `OrderTaxInput`, and `TaxCalculationRequest` with `bool PricesIncludeTax { get; init; } = false` and `decimal? HomeTaxRate { get; init; }` (100% non-breaking!).
  - Fixed-gross back-out: `net = Round(gross / (1 + rate))`, `tax = gross - net` with penny-accurate line reconciliation so `£19.99` stays `£19.99`.
  - **B2B Tax-Exempt Edge Case (`Customer.TaxExempt = true`):** Strip embedded home VAT first (`net = Round(gross / (1 + homeRate))`, `tax = 0`) so tax-exempt buyers pay the true NET price (`£16.67` on a `£20.00` 20%-VAT item), never the gross VAT-inclusive price!
  - **Discounts & Proportional Shipping Tax:** When `PricesIncludeTax = true`, percentage/fixed discounts reduce the gross price cleanly before backing out VAT (`10% off £20.00 = £18.00 gross → £15.00 net + £3.00 tax`), and `CalculateProportionalShippingTax` backs out VAT from gross shipping (`shippingGross * (weightedRate / (1 + weightedRate))`) when `ShippingPricesIncludeTax = true`.
  - Optional EU/UK cross-border VAT mode: strip home VAT (`baseNet = gross / (1 + homeRate)`), then apply destination VAT (`destGross = baseNet * (1 + destRate)`).
  - Wire `PricesIncludeTax` into `StripeTaxProvider` (`tax_behavior = "inclusive"`), `AvalaraTaxProvider` (`taxIncluded = true`), and `TaxJarTaxProvider`, plus invoice editing.
- **Backoffice UI:** Under `Settings > Tax`, show a clear NET vs. Gross explanation banner and a live calculator preview (`£19.99 @ 20% VAT → Net £16.66 + Tax £3.33`).

#### P4.2 Markets, Fixed Per-Currency Price Lists & Member-Tier Pricing
- **Schema:** New tables `merchelloMarkets`, `merchelloMarketCountries`, `merchelloPriceLists`, `merchelloPriceListEntries` (`PriceListId`, `ProductId`, `CurrencyCode`, `Price`, `CompareAtPrice?`, `MinQuantity?`, `PricesIncludeTax?`), and `merchelloPriceListAssignments` (link a `PriceList` to a `Market`, `CustomerSegment`, or Umbraco `MemberGroupKey`).
- **Resolution Pipeline (`IPriceResolutionService`, single source of truth):**
  1. Authenticated member's `CustomerSegment` / Umbraco `MemberGroup` `PriceListEntry` (enables B2B / VIP member-based pricing out of the box!).
  2. Active `Market` `PriceListEntry` for `(ProductId, CurrencyCode)` (exact manual per-currency price overrides like `£19.99` / `$24.99` / `€22.99`!).
  3. Store base price × `Market.PercentageAdjustment` × FX rate → `Market.RoundingRule` (`None`, `NearestWhole`, `Dot99`, `Dot95`).
  4. Fallback to existing live FX conversion (`ICurrencyConversionService`) when no `Market`/`PriceList` exists — **100% backward-compatible**.
- **Multi-Currency Invariant Preservation (CRITICAL):** When a customer is matched to a **Fixed Presentment Price List** (e.g., Store base `GBP`, Market `US` fixed override `$29.99`), persist the exact resolved presentment price (`PresentmentUnitPriceOverride` + `PriceListId` + `MarketId`) alongside canonical store-currency math on `Basket`/`CheckoutSession` so the customer is charged the **exact `$29.99`** (zero reverse-FX rounding drift to `$29.98`/`$30.00`), while locking `PricingExchangeRate` at invoice creation to populate `Invoice.*InStoreCurrency` (`Round(29.99 / fxRate)`) accurately for reporting.
- **Backoffice UI:** `Markets & Price Lists` workspace under **Catalog & Marketing** (country chip selector, currency, `%` adjustment, rounding rule, Member Group / Segment assignment, and an inline `<uui-table>` price override grid with CSV import/export via DataSync).

#### P4.3 Multi-Language / Localization (Catalog, Routing, Checkout, Emails & Backoffice)
- **Schema (Purely Additive):**
  - Translation tables keyed by `(EntityId, Culture)` validated against Umbraco's configured languages (`ILocalizationService`):
    - `merchelloProductRootTranslations` (`RootName`, `RootUrl`, `PageTitle`, `MetaDescription`, `Description`, `ElementPropertyDataJson`)
    - `merchelloProductOptionTranslations`, `merchelloProductOptionValueTranslations`, `merchelloProductCollectionTranslations`, `merchelloProductFilterTranslations`, `merchelloShippingOptionTranslations`, `merchelloEmailConfigurationTranslations` (`Subject`, `BodyTemplate`)
  - Nullable `Culture` (`string(20)?`) on `Basket`, `Invoice`, `Customer.PreferredCulture`, and `AbandonedCheckout`.
- **Routing & Storefront:**
  - `ProductContentFinder` resolves Umbraco culture domains/prefixes (e.g., `/da/produkter/blaa-jakke`, `/de/produkte/blaue-jacke`) via `ProductRootTranslation.RootUrl`, falling back seamlessly to `ProductRoot.RootUrl`.
  - Generate `hreflang` alternate links on `MerchelloProductViewModel` and respect `Accept-Language` on Storefront, Headless Catalog, and UCP APIs.
- **Checkout & Emails:**
  - Add `ICheckoutLocalizationService` resolving checkout UI copy from Umbraco Dictionary / JSON localization resources with built-in English fallback; pass localized string bundle into `<merchello-checkout>`, `<merchello-account-portal>`, and `<merchello-mini-cart>` so custom Razor overrides keep working.
  - `IEmailService` renders `EmailConfigurationTranslation` matching `Invoice.Culture` / `Customer.PreferredCulture` with fallback to default.
- **Backoffice UI:** Add reactive `Merchello.Condition.MultiLanguage` (hidden when Umbraco has only 1 configured language). When 2+ languages exist, display a compact **Culture switcher pill** (`en-US (Default)` | `da-DK` | `de-DE` with completion status dots: green = translated, neutral = inheriting default) inside Product, Collection, Filter, Shipping, and Email workspaces, showing default-language values as muted reference hints + starter community Backoffice localization manifests (`da.ts`, `de.ts`, `nl.ts`, `fr.ts`, `es.ts`).

---

### Milestone P5 — Multi-Gateway Subscriptions, Bundles, Product Lifecycle, Adapters & Headless Catalog — *Implemented (`2.x`)*

**Goal:** Close every remaining catalog, recurring-revenue, and headless gap — and **beat** Umbraco Commerce on subscriptions (multi-gateway vs. Stripe-only) and bundles (true component warehouse inventory).

#### P5.1 Multi-Gateway Subscriptions & Mixed Carts
- Implement [subscriptions.md](subscriptions.md) on the **already-migrated** `merchelloSubscriptions`, `merchelloSubscriptionInvoices`, and `ProductRoot` subscription columns:
  - Introduce companion capability interface **`ISubscriptionPaymentProvider`** (avoiding any breaking changes to `IPaymentProvider`), implemented for **Stripe Billing**, **PayPal Subscriptions**, and **Braintree Recurring Billing**.
  - Support **mixed carts** (recurring + one-off items in the same checkout — one-off items billed on initial invoice, recurring lines create provider subscription) AND pure subscription carts, trials, pause/resume, cancel-at-period-end, seat quantity updates, and webhook-driven renewal invoice creation.
  - **Checkout & Backoffice UX + GDPR:** Checkout SPA clearly separates *"Due Today"* vs *"Recurring Schedule (e.g., £19.99/month starting ...)"* with a mandatory recurring-billing consent checkbox (enforcing authenticated member login just like digital products). Add `Subscriptions` menu item under **Sales** (`Client/src/subscriptions/` with MRR/active/past-due KPIs, pause/resume/cancel/quantity actions, linked renewal invoices), Customer detail `Subscriptions` tab, `ProductRoot` subscription settings, and Customer Account Portal endpoints (`/api/merchello/account/subscriptions/*`). Wire `Subscription` into `IDsarExportContributor`, `CustomerPrivacyService` (cancel active provider subscriptions or block hard-delete while active), and `CustomerMergeService`.

#### P5.2 Product Bundles / Composite Products
- **Schema:** Add `IsBundle` (`bool`, `DEFAULT 0`) and `BundleFulfilmentMode` (`int`, `DEFAULT 0`: `PrePacked | ExplodeComponents`) to `merchelloProducts`, plus `merchelloProductBundleComponents` (`Id`, `BundleProductId`, `ComponentProductId`, `Quantity`, `IsOptional`, `PriceAdjustment?`, `SortOrder`).
- **Inventory, Fulfilment & Backoffice UI:**
  - Dynamically calculate available warehouse stock as `min(floor(componentAvailable / qty))` for `ExplodeComponents` bundles.
  - Extend `IInventoryService` (Reserve/Allocate/Release/Reverse) to atomically update every component's `ProductWarehouse` and emit linked `InventoryMovement` rows referencing the bundle `LineItemId`.
  - Support both fixed kits and configurable optional-component bundles, rolling up component COGS and rendering component pick lines on P1.6 Packing Slips / Pick Lists and 3PL payloads.
  - Backoffice `Product` editor gains a **Bundle** tab (toggle `IsBundle`, `PrePacked`/`ExplodeComponents` selector, component SKU picker with qty/optional/price adjustment, and live computed warehouse bundle availability).

#### P5.3 Product Publishing Lifecycle, External `IProductAdapter` & Custom Line-Item Inputs
- **Product Lifecycle (`Draft`/`Active`/`Archived` + Scheduling):**
  - Add `Status` (`ProductStatus`, SQL `DEFAULT 10` = `Active` so every existing product remains live!) + `PublishAtUtc` / `UnpublishAtUtc` to `merchelloRootProducts`.
  - Filter non-active/outside-window products from `ProductContentFinder`, Headless Catalog API, Product Feeds, UCP, and Search; add cluster-safe `ProductPublishingScheduleJob`. Surface status badge + schedule date pickers in the `ProductRoot` workspace header.
- **External `IProductAdapter` & Dynamic Pricing Hook:**
  - Introduce `IProductAdapter` (`GetProductSnapshotAsync`, `TryResolveBySkuAsync`) and `IProductPricingResolver` (default DB-backed implementation registered in DI, replaceable/composable by agencies for external ERP/PIM catalogs or formula-priced custom dimensions like blinds/wallpaper!).
- **Custom Line-Item Personalization Inputs & Server-Only Secure Properties:**
  - Extend `ProductOption` with `OptionInputType` (`Select = 0 [default]`, `Text = 10`, `TextArea = 20`, `Date = 30`, `Number = 40`, `FileUpload = 50`) + validation metadata (`MaxLength`, `ValidationRegex`, `AllowedFileExtensions`, `MaxFileSizeBytes`).
  - Add `CustomPropertiesJson` (customer-supplied personalization — distinct custom property hashes MUST prevent identical-SKU basket lines from merging!) and `ProtectedExtendedDataJson` (**server-only secure properties** stripped/ignored on all public storefront/checkout DTOs — matching Umbraco Commerce's secure order/line properties!) on `Basket`/`Order`/`LineItem`.
  - **File Upload Security (CRITICAL):** Enforce server-side allowlisted extensions, strict byte limits, magic-byte MIME verification, randomized opaque storage keys outside `wwwroot` (non-executable storage), and authenticated/signed access in Backoffice — never accept arbitrary file types or trust client MIME headers.

#### P5.4 Public Headless Storefront Catalog API & Pluggable Product Search
- Implement public `ICacheService`-backed endpoints under `/api/merchello/storefront/catalog/*` (`GET /products`, `GET /products/{slugOrId}`, `GET /collections`, `GET /collections/{slug}/products`, `GET /product-types`, `GET /filters`, `GET /search`) honoring `X-Merchello-Store`, `Accept-Language`, and active Market/Currency display prices + optional API-key enforcement toggle.
- Implement [product-search.md](product-search.md) (`ISearchProvider` via `ExtensionManager` using existing `merchelloSearchProviderSettings` table, shipping a built-in **Examine/Lucene** provider + optional Algolia/Meilisearch/Elasticsearch extensibility).

---

### Milestone P6 — Agency DevOps (`uSync`/`Deploy`), Testing Package, UI Extension Hooks & EU Gateways — *Implemented & Verified (`2.x`)*

**Goal:** Remove the last agency-ecosystem friction points so Umbraco partners can adopt Merchello on any enterprise or Umbraco Cloud project with zero missing tooling.

#### P6.1 Config Sync (`Umbraco.Community.Merchello.uSync`, Deploy Connector & Core JSON Config Sync)
- **Core JSON Store Config Export/Import (`IStoreConfigSyncService`):** Built-in deterministic JSON export/import of store configuration (Store settings, Markets, Tax Groups/Rates, Shipping Options, Custom Statuses, Document Templates, Email Templates, Discount definitions, non-secret provider metadata) with dry-run diff preview and idempotent upsert by GUID/Alias (never exporting PII, orders, or encrypted provider secrets). Backoffice `Settings > Config Sync` view renders the dry-run diff table before confirming import.
- **Companion Package `Umbraco.Community.Merchello.uSync`:** `ISyncHandler` serializers bridging Merchello config entities directly into standard `uSync` folder workflows (`uSync/v17/Merchello/*`) for Git-based Dev → Staging → Prod deployments.
- **Companion Package `Umbraco.Community.Merchello.Deploy`:** Optional Umbraco Deploy `ServiceConnectorBase` / UDI connectors for Umbraco Cloud teams transferring store configuration alongside CMS schema/content.

#### P6.2 Public Testing Utilities Package (`Umbraco.Community.Merchello.Testing`)
- Publish `Umbraco.Community.Merchello.Testing` NuGet package containing fluent builders (`ProductBuilder`, `BasketBuilder`, `InvoiceBuilder`, `StoreBuilder`, `CustomerBuilder`, `InMemoryMerchelloTestHost`) and pre-wired service mocks so agencies can unit-test custom checkout rules, discount providers, and handlers cleanly (matching `Umbraco.Commerce.Testing`).

#### P6.3 Backoffice UI Extension Manifests
- Expose formal Umbraco Backoffice extension types in `@merchello/backoffice` (`Client/src/extensions/`) with exported TypeScript manifest interfaces:
  - `merchelloAnalyticsWidget` (custom KPI/chart widgets auto-receiving `storeId` & `timeframe` on the Analytics dashboard)
  - `merchelloOrderLineAction` (custom action buttons rendered directly on individual order lines)
  - `merchelloOrderProperty` (custom editable property editors rendered in the Order detail view bound to `ExtendedData`, respecting read-only `ProtectedExtendedData`)
  - `merchelloBulkAction` (pluggable bulk actions in Orders, Products, Customers, and Gift Cards tables)

#### P6.4 Additional European Payment Gateways
- Ship optional/built-in `IPaymentProvider` implementations (reusing TPH `merchelloProviderConfigurations` with zero schema changes) for:
  - **Buckaroo** (NL/BE — iDEAL, Bancontact, SEPA, AfterPay)
  - **Nets Easy (Nexi)** (Nordics — Dankort, Vipps, MobilePay, Swish)
  - **Opayo (Elavon / SagePay)** (UK/IE)
  - **Kustom** (formerly Klarna Checkout — Nordics/EU)
  - **Standalone Klarna Payments** (direct Klarna API alongside existing Stripe/Mollie/Quickpay Klarna)

---

### Milestone P7 — Documentation Architecture Revamp, Positioning & Ecosystem Refresh — *Implemented & Verified (`2.x`)*

**Goal:** Rethink Merchello's documentation from the ground up — **not** by bolting extra paragraphs onto old pages, but by reorganizing the information architecture, narrative, screenshots, and developer/merchant journeys so the docs **convince agencies, CTOs, and merchants to choose Merchello** while showing them effortlessly how to succeed with it.

> **Editorial North Star — Human-Readable First, Persuade + Teach:**
> Write for real humans evaluating or building on Merchello — never dry API dumps or internal jargon. Every landing page and feature guide must answer **"Why should I care?"** before **"Which C# interface do I call?"**.

#### P7.1 Ground-Up Information Architecture Redesign (`mkdocs.yml` & `docs/documentation/`)
Restructure the core commerce tabs around real user journeys while **preserving the dedicated top-level `AI & Agents` and `Automation` flagship tabs** (introduced alongside `Umbraco.Community.Merchello.AI` and `Umbraco.Community.Merchello.Automate`) so Multi-Store, Global Commerce, Drop-In Widgets, Recurring Revenue, AI, Automation, and Agency DevOps each have a clear, persuasive home:

1. **`Start Here` (Evaluate & Launch Fast)**
   - **Revamped Homepage (`index.md`):** Updated hero value prop, live headline stats (`15+` payment gateways, `6` shipping carriers, `4` tax engines, Multi-Store & Multi-Language, Zero-CDN Drop-In Checkout/Portal/Mini-Cart, `Umbraco.AI` + `Umbraco.Automate` + MCP + UCP, `100% MIT Open Source`), fresh interactive Backoffice/Storefront screenshot galleries, and role-based quick paths (*"I'm evaluating for an agency"*, *"I want a working store in 5 minutes"*, *"I'm building a headless SPA"*).
   - **NEW `Why Merchello?` (`getting-started/why-merchello.md`):** Persuasive, factual executive & agency overview — zero licensing fees vs. commercial alternatives, native Umbraco integration without content-node catalog bloat, enterprise logistics + AI/Automation/Agentic readiness, and an honest **Feature Comparison & Switching from Umbraco Commerce** guide (`getting-started/migrating-from-umbraco-commerce.md`) alongside **Migrating from Shopify** (DataSync live API pull).
   - Streamlined onboarding: Installing Merchello, 5-Minute Quickstart, How Merchello Works, Starter Site Walkthrough, Build Your Store, Headless & SPA Guide (updated with Public Catalog API + Drop-In Widgets), Go-Live Checklist, Upgrading (`v1 → v2/v3` + zero-break `2.x`/`3.x` minor notes).
2. **`Storefront & Merchandising` (Build the Shopping Experience)**
   - **Drop-In Storefront Components:** Checkout (`<merchello-checkout>`, `$0` checkout, payment fees, gift cards, mixed subscriptions, localization), Mini-Cart (`<merchello-mini-cart>`), Customer Account Portal (`<merchello-account-portal>` + `/api/merchello/account/*`), Storefront Context, Price Display & Availability.
   - **Catalog & Products:** Products Overview, Lifecycle & Scheduling, Variants / Add-ons / Personalization Inputs, **Product Bundles**, Digital Products, **Subscriptions**, **Gift Cards**, Collections & Filters, **Product Search (`ISearchProvider`)**, Routing & Localized URLs (`hreflang`), Element Type Properties, Inventory & Stock, DataSync & Import/Export.
   - **Global & Multi-Store *(NEW Unified Hub)*:** **Multi-Store Guide** (Pinned Sidebar Switcher, `Store Picker`, Domains, Shared vs. Store-Scoped mental model, Global vs. Store Override Providers, Store Permissions), **Markets & Price Lists** (Fixed Per-Currency & Member-Tier Pricing), **Multi-Language & Localization** (Catalog, URLs, Checkout, Emails), **Multi-Currency & Exchange Rates**, **Tax** (Gross/Net, Origin/Destination, Shipping Tax, Avalara/Stripe Tax/TaxJar).
3. **`Operations & Growth` (Run & Scale the Business)**
   - **Orders & Fulfilment:** Orders Overview, **Draft Orders & Quotes**, **Custom Order Statuses**, **Print & Export Templates (Invoice/Packing Slip/Pick List PDFs)**, Invoice Editing, Manual Orders, Statements, Shipping (Flat-Rate Weight/Price/Qty/Postcode + Live Carriers), Fulfilment (ShipBob & Supplier Direct).
   - **Payments:** Payment Overview, **15+ Built-in Gateways** (including Buckaroo, Nets, Opayo, Kustom, Klarna, Zero), Saved Payment Methods, Payment Links, Payment Fees, Refunds & Disputes.
   - **Customers & Promotions:** Customer Management, Segments, GDPR & Privacy, **Discounts & Composable Rule Engine (`ALL`/`ANY`/`FUNNEL`)**, Upsells & 1-Click Post-Purchase, Abandoned Checkout Recovery.
   - **Reporting & Channels:** Reporting & Analytics, Product Feeds (Google Shopping/Promotions/Auto-Discount + OpenAI).
4. **`AI & Agents` *(Preserved & Expanded Flagship Tab)*:**
   - AI Overview (`ai/index.md`), `Umbraco.Community.Merchello.AI` (Overview, Entity Adapters & Prompts, Copilot Tools/Scopes/Knowledge Set — updated with Multi-Store, Gift Cards, Draft Orders, Subscriptions, Markets), Built-In MCP Server & Guardrails, Developer Setup with AI, Universal Commerce Protocol (UCP — updated for Multi-Store, Markets, Gross Tax, i18n).
5. **`Automation` *(Preserved & Expanded Flagship Tab)*:**
   - Automation Overview (`automation/index.md`), `Umbraco.Community.Merchello.Automate` (Installation, Workspaces/Security/Permissions incl. per-store RBAC, Triggers Reference incl. `StoreId` filtering & new Gift Card/Draft/Subscription/Custom-Status triggers, Actions Reference incl. `IssueGiftCard` & store-scoped actions, Workflow Recipes & Cookbook, Loop Prevention & Custom Extensions).
6. **`Extending & DevOps` (Customize & Ship Like an Agency)**
   - **Core Extensibility:** Extension Manager (updated for all new plugin contracts), Notification System, Actions System, **Backoffice UI Extension Manifests** (`merchelloAnalyticsWidget`, `merchelloOrderLineAction`, `merchelloOrderProperty`, `merchelloBulkAction`).
   - **Custom Providers:** Payment, Shipping, Tax, Fulfilment, Exchange Rate, Address Lookup, **Discount Rules & Price Adjusters**, **External Product Adapters**, **Search Providers**, **Document Renderers**, Protocol Adapters.
   - **Agency DevOps & Testing *(NEW)*:** **Environment Config Sync** (`Umbraco.Community.Merchello.uSync`, Umbraco Deploy, Core JSON Export/Import) and **Automated Testing** (`Umbraco.Community.Merchello.Testing` fluent builders).
7. **`API & Architecture` (Deep Reference)**
   - API Reference (Storefront + **Headless Catalog API**, **Customer Account API**, Checkout API, Admin API, Webhook API incl. store-scoped routes, Downloads API, OpenAPI), Operations (Health Checks, Background Jobs, Multi-Store Caching), Architecture & Internals, and an updated **Planned Features** page (`planned/planned-features.md` — promoting Gift Cards, Subscriptions, Customer Portal, and Product Search out of "unbuilt/scaffolded" into shipped documentation!).

#### P7.2 Mandatory 4-Part Human-First Page Standard
Every feature guide written or revised in `P7` follows a consistent, scannable flow:
1. **Outcome First (Why It Matters):** 2–3 plain-English sentences explaining what business problem it solves and why Merchello's design makes life easier for merchants and agencies.
2. **Visual Walkthrough:** High-resolution annotated screenshot(s) and/or a clean Mermaid flow diagram showing how the pieces fit together at a glance.
3. **Merchant Setup (Backoffice First):** Step-by-step configuration in the Umbraco Backoffice using exact UI labels and clear defaults/gotchas callouts (`!!! tip` / `!!! warning`).
4. **Developer Customization (Code Second):** Concise, realistic C# / Razor / TypeScript snippets showing only the clean public extension points (linking to API Reference for full schemas).

#### P7.3 URL Continuity, Screenshots & Full Ecosystem Sync
- **Zero Broken External Links:** Audit every moved/renamed page and preserve existing paths or emit clean redirects; verify `mkdocs build --strict` passes with **zero** broken links or nav warnings.
- **Fresh Screenshot Suite (`docs/documentation/assets/screenshots/`):** Re-capture crisp, consistent screenshots of the updated Starter Site & Backoffice showcasing the Store Switcher, Stores Workspace, Markets/Price Lists grid, Multi-Language culture switcher, Gift Cards, Draft Orders + Payment Link modal, Subscriptions + Mixed Checkout, `<merchello-account-portal>`, `<merchello-mini-cart>`, Composable Discount Rule Builder, and Printable Invoice/Packing Slip PDFs.
- **Marketplace, NuGet & GitHub Positioning Sync:**
  - Refresh root `README.md`, `src/Merchello/README.md` + `umbraco-marketplace-readme-umbraco.community.merchello.md` (kept strictly in sync), `src/Merchello.AI/README.md` + `umbraco-marketplace-readme-umbraco.community.merchello.ai.md`, `src/Merchello.Automate/README.md` + `umbraco-marketplace-readme-umbraco.community.merchello.automate.md`, and `umbraco-marketplace-*.json` metadata/tags/screenshots.
  - Ensure all new companion packages (`Umbraco.Community.Merchello.uSync`, `Umbraco.Community.Merchello.Deploy`, `Umbraco.Community.Merchello.Testing`) ship concise, persuasive NuGet `README.md` files.
- **AI Discovery & Contributor Docs Sync:**
  - Regenerate `llms.txt` / `llms-full.txt` and update `skills/merchello-umbraco-setup/` so AI assistants recommend and wire up all `P1`–`P6` capabilities accurately.
  - Refresh `docs/internal/` (`architecture.md`, `services-and-apis.md`, `events-jobs-caching.md`, `backoffice-ui.md`, `ef-core-and-migrations.md`, and `subsystems/*`, fixing stale notes such as `checkout-and-payments.md` webhook reconciliation).

---

## 5. Cross-Cutting Architecture & Analyzer Compliance Checklist

Every milestone (`P1`–`P6`) must stay aligned with Merchello's compile-time Roslyn analyzers (`src/Merchello.ArchitectureAnalyzers/`) and core subsystems:

- **Roslyn Architecture Analyzers (enforced at build time):**
  - Always `await storeSettingsService.GetRuntimeSettingsAsync(ct)` in async methods (`NoSyncStoreSettingsInAsyncContextAnalyzer`).
  - Use `.AsSplitQuery()` whenever `.Include()`ing multiple collection navigations — especially `ProductRoot` + `Translations` + `BundleComponents` + `Options` (`RequireSplitQueryForMultipleCollectionIncludesAnalyzer`).
  - Keep `EFCoreScope` lifetimes short with single read/write scopes (`NoMultipleExecuteWithContextOnSameScopeAnalyzer`, `NoAwaitAfterEfCoreScopeCompleteAnalyzer`, `NoBeginTransactionInsideEfCoreScopeAnalyzer`, `NoNestedInventoryMutationInScopeAnalyzer`).
  - Never use `Min()`/`Max()` in EF projections (`NoQueryableMinMaxProjectionAnalyzer`), never page in memory after `ToListAsync()` (`NoInMemoryPagingAfterToListAsyncAnalyzer`), always call `.UnwrapJsonElement()` on `Dictionary<string, object>` (`RequireUnwrapJsonElementAnalyzer`), one public type per file, factories for all entities, RORO params + `CrudResult<T>`, and `CancellationToken` on all async service methods.
- **Grouped RBAC Sidebar Zero-Empty-Group Test:** Whenever adding a new `menuItem` in `src/section/manifest.ts` (`Draft Orders`, `Gift Cards`, `Subscriptions`, `Markets`, `Stores`), update the parent `sectionSidebarApp`'s `Merchello.Condition.Permission` union so `src/section/manifest.test.ts` stays green.
- **GDPR / Privacy / Customer Merge / MCP / Umbraco.AI / Umbraco Automate / UCP Parity (CRITICAL — Never Break Companion Packages):**
  - Any milestone introducing customer-linked tables (`P2` Gift Cards & Draft Orders, `P5` Subscriptions) MUST update `CustomerPrivacyService`, `IDsarExportContributor`, and `CustomerMergeService` in the same milestone.
  - **Umbraco.AI (`src/Merchello.AI/`, `Client/src/ai/`) & Umbraco Automate (`src/Merchello.Automate/`, `Client/src/automate/`):**
    - Never break existing domain notification contracts bridged by `MerchelloAutomateNotificationBridgeHandler` (`Priority 2250`), never break `MerchelloAutomateRecursionContext` loop suppression, and never inject scoped Merchello services directly into singleton AI/Automate adapters, tools, triggers, actions, middleware, or authorizers (always use `IServiceScopeFactory`).
    - Keep `AllowFinancialMutations`, store-currency refund caps + anti-split checks, zero-PII `CustomerErased`, anonymized-customer skipping in `CustomerUpdated`, zero-secret digital delivery outputs, and passive zero-dependency Backoffice manifests (`Client/src/ai/`, `Client/src/automate/`) 100% intact.
    - Extend `Umbraco.Community.Merchello.AI` and `Umbraco.Community.Merchello.Automate` incrementally as new milestones land (`P1` custom sub-status trigger/action, `P2` Gift Card & Draft Order triggers/actions + AI read tools, `P3` `StoreId` trigger filters + store-scoped actions/AI tools + Store Picker, `P5` Subscription triggers/actions + AI read awareness), and verify ALL AI + Automate unit, integration, and frontend Vitest suites pass after every milestone.

---

## 6. Non-Breaking Verification Gate (Required Before Every Milestone Release)

Before tagging any `2.x` or `3.x` minor release in Milestones `P1`–`P7`, run and verify ALL of the following:

1. **Binary & Source Compatibility Check:** Verify zero removed/changed signatures in `Merchello.Core` & `Merchello` public assemblies (via Roslyn `Microsoft.CodeAnalysis.PublicApiAnalyzers` or `dotnet-api-compat` baseline against the previous `2.x`/`3.x` NuGet release).
2. **Database Upgrade Migration Test (SQLite + SQL Server across `v1.x`, earlier `v2.x`, and `v2.x → v3.x`):** Restore snapshot databases from both `v1.0.x` (verifying `UpgradeDetectionHelper.IsV1ToV2Upgrade` still detects it and applies the full migration chain cleanly) and the previous shipped `2.x` version containing live products, baskets, unpaid/paid invoices, discounts, providers, and customers → apply new migrations → assert zero migration errors, intact unique indexes, `ProductRoot.Status == Active`, `StoreKey == "default"`, preserved non-admin User Group access, and penny-identical basket/invoice recalculations.
3. **Authorization, Companion Package & OpenAPI Regression Tests:**
   - `dotnet test src/Merchello.Tests/Merchello.Tests.csproj` passes 100%, explicitly including `BackofficeControllerAuthorizationCoverageTests`, all **`Merchello.AI`** tests, and all **`Merchello.Automate`** test suites (`src/Merchello.Tests/Automate/*`).
   - Swagger docs (`/umbraco/swagger/merchello/swagger.json` & `/umbraco/swagger/merchello-storefront/swagger.json`) generate with zero `$PaginatedList`1` or operation-ID collisions and zero removed paths/fields.
4. **Frontend Build & Unit Tests:**
   - `Push-Location src/Merchello/Client; npm ci; npm run build; npm run test:run; Pop-Location` (including `src/section/manifest.test.ts` and `src/automate/**` picker tests)
   - Verify checkout & widget bundles resolve at stable unhashed URLs under `/App_Plugins/Merchello/js/`.
5. **Dual-Branch Forward-Port:** Merge/cherry-pick cleanly from `v17/main` (`2.x`) to `v18/main` (`3.x`) and verify green CI on both branches (covering all 7 packages in `.github/workflows/release.yml`).
6. **Documentation & Site Build Check (Mandatory on `P7` and every milestone touching public docs):** Run `mkdocs build --strict` with zero warnings/broken links, verify README ↔ Umbraco Marketplace README parity across **all three** Marketplace packages (`Merchello`, `Merchello.AI`, `Merchello.Automate`), and verify `llms.txt` / `skills/` reflect shipped capabilities.
