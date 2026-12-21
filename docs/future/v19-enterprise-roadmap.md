# Merchello `4.x` Enterprise Backend Roadmap (`v19/main`)

Post-parity enterprise ecommerce backend capabilities (benchmarked against Shopify Plus) targeting **Merchello `4.x`** on **`v19/main`** (**Umbraco v19 / .NET 11**).

All Pre-v19 Umbraco Commerce parity milestones (`P1`–`P7`), baseline `2.x` capabilities (Manual Capture, Webhook Reconciliation, `Customer.TaxExempt`, Multi-Node Job Safety, Basket Cleanup, `InventoryMovement` Ledger, Granular RBAC & Refund Caps, GDPR/Customer Merge), Built-In MCP, `Umbraco.AI`, and `Umbraco.Automate` (superseding a proprietary workflow engine) are **already shipped in `2.x`/`3.x`** — see [architecture.md](../internal/architecture.md) and [multi-store-pricing-and-commerce.md](../internal/subsystems/multi-store-pricing-and-commerce.md).

Companion unbuilt blueprint in `docs/future/`: [rate-limiting-v2.md](rate-limiting-v2.md) (Returns/RMA and Compliance Audit Trail are shipped and documented in [returns-and-rma.md](../documentation/orders/returns-and-rma.md) and [audit-trail.md](../documentation/store-configuration/audit-trail.md)). Follow all architectural invariants in [AGENTS.md](../../AGENTS.md).

---

## Summary Matrix (Unbuilt `4.x` Capabilities)

| Wave | Domain | Capability | Existing Foundation (`2.x`/`3.x`) |
| --- | --- | --- | --- |
| **Wave 1** | Reporting | Deep Financial/Operational Reporting & CSV/XLSX Exports (§1.1) | **Shipped in `2.x` (Phase 7):** `IFinancialReportingService`, `IReportExportService`, 7-tab Analytics UI, streaming CSV/OpenXML XLSX *(scheduled email digest optional future follow-up)* |
| **Wave 1** | Auditing | Domain-Wide Compliance Audit Trail ([docs](../documentation/store-configuration/audit-trail.md)) | **Shipped in `2.x`:** `AuditTrailEntry.StoreId`, `AuditTrailOptions`, `IAuditTrailService`, `IAuditChangeDetector` + `[NotAudited]`, `AuditTrailHandler` (55 notifications), `AuditTrailCleanupJob`, `AuditTrailApiController` (CSV/JSON/PDF export), and Backoffice Audit Trail UI |
| **Wave 1** | Catalog | First-Class Product `Vendor`/`ProductTag`, Cloning & Bulk Edit (§2.1) | **Shipped in `2.x` (Phase 8):** Indexed `ProductRoot.Vendor`, normalized `ProductTag`/`ProductRootTag` (+ startup backfill), `IProductCatalogOpsService`, `/products/{tags,vendors,{id}/clone,bulk-edit}`, Backoffice Clone/Bulk Edit modals & inline Variants grid |
| **Wave 1** | Catalog | Product URL Change History, Explicit 301/302 Redirects & Virtual Product Sitemap (§2.2) | **Shipped in `2.x` (Phase 12):** `ProductUrlHistory` immutable `Pending` change flags (zero automatic 301s by design), `UrlRedirect` explicit opt-in & manual 301/302 redirects (cached O(1) `ProductContentFinder` fallback, chain flattening, CSV import/export), `IProductSitemapService` + `/sitemap-products.xml` (50k index pagination, `hreflang`, `ETag`/`304`), Backoffice SEO view & Product SEO tab panel |
| **Wave 1** | Inventory | Backorders & Pre-Orders (§3.1) | **Shipped in `2.x` (Phase 8):** `ProductWarehouse.{AllowBackorder,BackorderLimit}`, `Product.{IsPreOrder,ExpectedReleaseDateUtc}`, negative reservation up to limit, `OrderStatus.AwaitingStock` routing + 3PL block, storefront/email expected dates, `IBackorderPromotionService` strict FIFO promotion, and dedicated Inventory workspace for both Simple & Enterprise modes |
| **Wave 1** | Orders | Order Tags, Archiving, Bulk Ops, Structured Holds & Warehouse Reassignment (§4.1) | **Tags, Archiving, Bulk Ops, Partial-Shipment Editing & Duplicate/Resend shipped in `2.x`**; structured holds & warehouse reassignment remain optional backlog |
| **Wave 1** | Orders | Checkout Order Notes, Delivery Instructions & Gift Mode (§4.2) | **Shipped in `2.x`:** `CustomerNote`, `DeliveryInstructions`, `IsGift`, `GiftMessage` wired across checkout, packing slips, emails, and 3PL payloads |
| **Wave 2** | Catalog | Automated / Smart Collections (§2.3) | **Shipped in `2.x` (Phase 9):** Rich `ProductCollection` (`Slug`, `Description`, `ImageMediaKey`, SEO, `DefaultSortOrder`, `CollectionType`, `RuleMatchMode`, `RulesJson`, `LastEvaluatedAtUtc`), explicit `ProductRootCollection` (`SortOrder` Featured ordering + `IsAutomatic`), `ISmartCollectionService` + `CollectionRuleEvaluator` (9 fields × 6 operators), `SmartCollectionSyncNotificationHandler` (1600), `SmartCollectionReconciliationJob`, `EnsureProductCollectionSlugBackfillHandler`, full Backoffice Collection Detail Workspace (rules builder, live preview, drag/keyboard Featured reorder), headless `/collections/{slug}` & `<merchello-product-grid show-collection-header>` |
| **Wave 2** | Inventory | Extended Inventory States (`Incoming`/`Unavailable`) & Cycle Counts (§3.2) | `Stock`, `ReservedStock`, `InventoryMovement` live |
| **Wave 2** | Inventory | Purchase Orders / Inbound Supplier Replenishment (§3.3) | `Supplier`, `ReorderPoint`, `ReorderQuantity` exist |
| **Wave 2** | Inventory | Local Pickup (BOPIS) & Local Delivery (§3.4) | Click & Collect Local Pickup shipped in `2.x` Phase 15; local delivery slots intentionally omitted |
| **Wave 2** | Fulfilment | In-House Carrier Labels, CN22/CN23 Customs & Carrier Tracking Sync (§4.3) | `IShippingProvider` quotes rates only |
| **Wave 2** | Discounts | First-Order Eligibility & Channel/Market Scoping (§5.1) | **Shipped in `2.x`:** `FirstOrderOnly`, `MaxDiscountAmount`, `AllowedChannelsJson`, `AllowedMarketIdsJson`, `BestDiscountWins`, scheduled sales & streaming coupon CSV |
| **Wave 2** | Credits | Native Store Credit Wallet with FIFO Expiring Grants (§5.2) | **1-Click Store Credit shipped in `2.x`** reusing reloadable `GiftCardType.StoreCredit` (no separate wallet ledger needed) |
| **Wave 2** | Security | Fraud Prevention & Risk Rules Engine (§6.1) | `Payment.RiskScore`, `Customer.IsFlagged`, dispute hold exist |
| **Wave 2** | Platform | Scoped M2M Admin API Keys, Back-in-Stock Waitlist & Server-Side CAPI (§6.2) | **M2M Admin API Keys (`CommerceApiKey`, Phase 21) & Back-in-Stock Waitlist (`BackInStockSubscription`, Phase 19) shipped in `2.x`**; Server-Side CAPI deferred on-demand |
| **Wave 2** | Operations | Returns / RMA ([docs](../documentation/orders/returns-and-rma.md)) & Rate Limiting v2 ([rate-limiting-v2.md](rate-limiting-v2.md)) | **Returns / RMA shipped in `2.x`**; Rate Limiting v2 unbuilt |
| **Wave 3** | B2B | Enterprise B2B Suite: Companies, MOQ, Credit Holds, VIES VAT & Deposits (§6.3) | Customer terms, soft `CreditLimit`, `TaxExempt`, Price Lists, Draft Orders live |
| **Wave 3** | Global | Cross-Border Duties & Import Taxes / DDP Landed Cost (§6.4) | `Product.HsCode`, Markets & Gross Pricing live; no `CountryOfOrigin` on `ProductRoot`/`Product` or duties engine |

---

## Wave 1: Reporting, Catalog & Order Operations

### 1.1 Deep Financial & Operational Reporting + Exports *(Shipped in `2.x` Phase 7)*
Implemented via companion services `IFinancialReportingService` & `IReportExportService`, extended `ReportingService` (`TimeSeriesGranularity`), `ReportingApiController` (concrete OpenAPI-safe `*ReportDto`s, SQLite-safe in-memory aggregation), pure-BCL streaming CSV + OpenXML `.xlsx` (`OpenXmlWorkbookWriter`), and the 7-tab Backoffice Analytics workspace:
1. **Tax Liability Report:** Net/taxable/exempt/zero-rated sales & tax collected by Country, Region, Tax Group, Rate, and VAT Reverse-Charge status (with shipping tax reconciliation).
2. **Product Performance & Margin + Best Sellers:** Units sold, gross/net revenue, discounts, COGS (`LineItem.CostInStoreCurrency`), gross profit/margin %, and RMA return rate by SKU, ProductRoot, Collection, Vendor.
3. **Payment, Refund, Settlement & FX Variance Reconciliation:** Captured/authorized/refunded/charged-back/disputed totals, `Payment.SettlementAmount`, and realized FX variance (`SettlementAmount` vs expected store currency) by provider & currency.
4. **Inventory Valuation, Sell-Through, Low Stock & Dead Stock:** On-hand × `CostOfGoods` & retail value per warehouse, sell-through rate, days of inventory remaining, reorder alerts, zero-sales aged stock (with multi-store catalog/warehouse isolation).
5. **Customer LTV, Cohort Retention & Dimensional Breakdowns:** First-time vs returning, monthly cohort retention matrix, LTV percentiles (P50/P75/P90), plus 8-dimension sales breakdown (`Channel`, `Store`, `Market`, `Country`, `Currency`, `PaymentProvider`, `DiscountCode`, `Vendor`).
- Streaming `format=csv|xlsx` export on all report endpoints + unified `/reporting/export/{reportType}` with UTF-8 BOM & formula-injection sanitization *(optional scheduled email digest delivery remains a future follow-up)*.

### 2.1 First-Class Product `Vendor`/`ProductTag`, Cloning & Bulk Edit *(Shipped in `2.x` Phase 8)*
- Promote indexed `Vendor` (`string(200)?`) onto `ProductRoot` (backfilling from `ExtendedData["Vendor"|"VendorId"]`) and add normalized `ProductTag` + `ProductRootTag` tables.
- **Clone (`POST /umbraco/api/v1/products/{id}/clone`):** Deep-clones `ProductRoot`, options/values, variants, packages, warehouse links (optional zeroed stock), collections, and media refs into `Draft` with unique SKUs/slug.
- **Bulk Edit (`POST /umbraco/api/v1/products/bulk-edit`):** Sync batch (≤200) or background job for larger sets: price/compare-at adjustments, status, tax group, vendor, add/remove tags/collections, warehouse assignment.

### 2.2 Product URL Change History, Explicit 301/302 Redirects & Virtual Product Sitemap *(Shipped in `2.x` Phase 12)*
- Added `UrlRedirect` (`StoreId`, `Culture?`, `CultureKey`, paired filtered unique indexes on `(StoreId, CultureKey, SourcePath)`, `TargetPath`, `StatusCode = 301|302`, `ProductRootId?`, `IsFromHistory`) and `ProductUrlHistory` (`ProductRootId`, `ProductId?`, `Culture?`, `PreviousPath`, `NewPath`, `ChangeKind`, `Resolution`: `Pending|RedirectActive|Dismissed`, `UrlRedirectId?` with `NoAction` FK).
- On `ProductSavedNotification`, `ProductUrlHistoryNotificationHandler` (`1650`) records immutable `Pending` URL change history and flags the product in Backoffice **without** auto-creating 301 redirects; merchants explicitly **Activate 301/302**, **Dismiss**, or **Export CSV** (plus manual redirect CRUD & CSV import/export with two-way chain flattening, loop/open-redirect guards, and cached O(1) `ProductContentFinder` fallback execution after live content/products).
- Added `IProductSitemapService` & `ProductSitemapController` (`/sitemap-products.xml`, store-prefixed & 50k-URL index pagination, `hreflang` alternates + `x-default`, `ETag`/`304`, rate limited, excluding `Draft`/`Archived`/scheduled-unpublished/`NoIndex`/missing-URL products).
- *Intentional design decision (do NOT add automatic 301s):* Automatic 301 creation on product save was explicitly omitted by product decision so typo fixes, draft/staging edits, or external redirect layers never silently cache unwanted permanent redirects.

### 3.1 Backorders & Pre-Orders *(Shipped in `2.x` Phase 8)*
- Add `AllowBackorder` (`false`), `BackorderLimit` (`int?`) on `ProductWarehouse` (with product defaults), plus `IsPreOrder` (`bool`) and `ExpectedReleaseDateUtc` (`DateTime?`) on `Product`.
- Allow `IInventoryService.ReserveStockAsync()` to reserve below zero up to `BackorderLimit` (with `InventoryMovement` records), route orders to `OrderStatus.AwaitingStock`, surface expected dates in availability/emails, and promote oldest `AwaitingStock` orders (FIFO) to `ReadyToFulfill` on replenishment.

### 4.1 Order Tags, Archiving, Bulk Ops, Holds & Warehouse Reassignment
- Add `Tags`, `IsArchived`, `ArchivedAtUtc` on `Invoice` (default `IncludeArchived = false`; optional auto-archive on paid+completed).
- Add structured `OrderHoldReason` (`FraudReview`, `PaymentDispute`, `CreditLimitExceeded`, `InventoryShortage`, `AddressVerification`, `CustomerRequest`, `Manual`), `HoldReasonNotes`, `HoldReleasedBy/AtUtc` on `Order` unifying dispute, fraud, and B2B holds.
- Add `POST /umbraco/api/v1/orders/bulk/*` (tag/untag, archive/unarchive, mark-fulfilled, cancel, batch print).
- **Warehouse Reassignment / Split (`POST /umbraco/api/v1/orders/{orderId}/reassign-warehouse`):** Reassigns all or selected unfulfilled items (splitting a new `Order` under the same `Invoice` if partial), atomically releasing source reservations and reserving at target with correlated `InventoryMovement`s.

### 4.2 Checkout Order Notes, Delivery Instructions & Gift Mode
*(Custom line-item inputs & `ProtectedExtendedDataJson` already shipped in `P5.3`.)*
- Promote first-class `CustomerNote` (`2000`), `DeliveryInstructions` (`1000`), `IsGift` (`bool`), and `GiftMessage` (`1000`) onto `Basket`, `CheckoutSession`, and `Invoice` with store UI visibility toggles.
- Flow directly into packing slips (auto-hiding prices when `IsGift == true`), emails, and 3PL payloads (e.g. ShipBob).

---

## Wave 2: Shopify Plus Operations & Growth Depth

### 2.3 Automated / Smart Collections *(Shipped in `2.x` Phase 9)*
- Extended `ProductCollection` with rich merchandising metadata (`Slug` with filtered unique index + idempotent startup backfill, `Description`, `ImageMediaKey`, `PageTitle`, `MetaDescription`, `NoIndex`, `DefaultSortOrder`), `CollectionType` (`Manual=0`, `Automated=10`), `RuleMatchMode` (`All=0`, `Any=10`), `RulesJson` (`CollectionRule` across 9 fields × 6 operators), and `LastEvaluatedAtUtc`; upgraded `merchelloProductRootCollections` to explicit `ProductRootCollection` with `SortOrder` (manual `"Featured"` merchandising order) and `IsAutomatic`.
- Materialized system-managed rows into `merchelloProductRootCollections` via `ISmartCollectionService` + pure SQLite-safe `CollectionRuleEvaluator` for O(1) indexed storefront reads; refreshed incrementally by `SmartCollectionSyncNotificationHandler` (priority `1600`, walking `ExplodeComponents` parent bundles) + periodic scheduling-node `SmartCollectionReconciliationJob`. Built the routable Backoffice Collection Detail Workspace (rules builder, pre-save preview, drag/keyboard Featured reordering, read-only Automated indicator on Product Detail) and headless `/collections/{slug}` + `<merchello-product-grid>` support.

### 3.2 Extended Inventory States & Cycle Counts
- Extend `ProductWarehouse` with `IncomingStock` (open POs) and unavailable buckets (`UnavailableDamaged`, `UnavailableQualityControl`, `UnavailableSafetyStock`, `UnavailableOther` or normalized `InventoryUnavailableBucket`).
- Add `InventoryAdjustmentReason` (`CycleCount`, `Damaged`, `Shrinkage`, `Restock`, `Transfer`, `Return`, `PurchaseOrderReceipt`, `BundleAssembly`, `Other`) and `InventoryMovementType` values (`MovedToUnavailable`, `ReleasedFromUnavailable`, `PurchaseOrderReceived`, `CycleCountReconciled`).
- Add **Cycle Count Sessions** (`InventoryCountSession` + `InventoryCountLine`): snapshot expected on-hand, enter/import counts, review unit/valuation variance, post atomic adjustment movements on approval.

### 3.3 Purchase Orders (Inbound Supplier Replenishment)
- Add `PurchaseOrder` (`PoNumber`, `SupplierId`, `DestinationWarehouseId`, `Status`: `Draft|Ordered|PartiallyReceived|Received|Cancelled`, `CurrencyCode`, `PaymentTerms`, `ExpectedArrivalUtc`, `ShippingCost`, `CustomsCost`, `Notes`) & `PurchaseOrderLineItem` (`ProductId`, `SupplierSku`, `QuantityOrdered/Received/Rejected`, `UnitCost`, `TaxRate`, `LandedUnitCost`).
- `Draft → Ordered` increments `IncomingStock` and optionally emails PO PDF; receiving decrements `IncomingStock`, increments `Stock`, logs `InventoryMovement` (`PurchaseOrderReceived`), optionally updates `Product.CostOfGoods`, and triggers FIFO backorder promotion (§3.1). Add 1-click Low-Stock Reorder Suggestions grouped by Supplier + Warehouse.

### 3.4 Local Pickup (BOPIS) & Local Delivery *(Local Pickup shipped in `2.x` Phase 15)*
- **Shipped (`AddLocalPickupAndOrderStatusSecret`):** Extended `Warehouse` with `AllowLocalPickup`, `PickupInstructions`, `ExpectedReadyTimeLabel`, and `PickupOperatingHoursJson`; exposed `pickup:{warehouseId}` via `IShippingService.GetShippingOptionsForBasket()` / `DefaultOrderGroupingStrategy` with stock/backorder/multi-store validation; added `Order.FulfillmentType` & `Shipment.ShipmentType` (`Parcel | LocalPickup`), 3PL submission guard, `ShipmentStatus.{ReadyForPickup,PickedUp}`, `shipment.ready_for_pickup` / `shipment.picked_up` MJML emails & starter presets, Checkout Ship-vs-Pickup selector with local warehouse tax jurisdiction, and Backoffice staff pickup confirmation UI.
- *Intentionally omitted to stay lean:* Local delivery radius/time-slot scheduling (`AllowLocalDelivery`, `local:{warehouseId}`).

### 4.3 In-House Carrier Labels, Customs & Tracking Sync
- Non-breaking companion interfaces on shipping providers:
  - `IShippingLabelProvider`: `PurchaseLabelAsync`, `VoidLabelAsync`, `GetSupportedLabelFormats()` (`PDF`/`ZPL`/`PNG`).
  - `IShippingTrackingProvider`: `GetTrackingStatusAsync`, `ParseTrackingWebhookAsync` (EasyPost/Shipmondo/FedEx/UPS/DHL).
- Persist `LabelUrl`/`LabelDocumentKey`, `LabelFormat`, `LabelCost`/`Currency`, `ProviderShipmentId`, `LabelVoidedUtc`, `CustomsDeclarationUrl` on `Shipment`. Populate CN22/CN23/commercial invoices from `HsCode`, `CountryOfOrigin`, weight, and values. Sync `InTransit`/`OutForDelivery`/`Delivered`/`Exception` into `IShipmentService` and complete fully delivered orders.

### 5.1 First-Order Eligibility & Channel/Market Discount Scoping
- Add `FirstOrderOnly` (`bool`) checking neither `CustomerId` nor normalized email (and optional shipping address hash) has prior non-cancelled, non-draft invoices.
- Add `AllowedChannels` (`Constants.InvoiceSources`), `AllowedStoreIds`, `AllowedMarketIds` evaluated in `IDiscountEngine`.

### 5.2 Native Store Credit Wallet
- Add `StoreCreditAccount` (unique `(StoreId, CustomerId, CurrencyCode)`, `Balance`, `RowVersion`) + immutable `StoreCreditTransaction` ledger (`Grant`, `RefundCredit`, `CheckoutDebit`, `CheckoutReversal`, `ManualAdjustment`, `Expiry`; `ExpiresAtUtc?`, `RemainingAmount?`, `InvoiceId?`, `ReturnId?`).
- Support FIFO consumption of expiring grants first, scheduled expiry job, 1-click authenticated checkout application, and direct integration with [Returns & Exchanges (RMA)](../documentation/orders/returns-and-rma.md).

### 6.1 Fraud Prevention & Risk Rules Engine
- Add `FraudRule` (`Name`, `IsEnabled`, `Priority`, `ConditionsJson`, `Action`: `AddRiskPoints|FlagForReview|HoldFulfilment|RequireManualCapture|AutoCancel|NotifyStaff`) and `FraudBlocklistEntry` (`Email|EmailDomain|IpAddress|IpCidr|ShippingAddressHash|CardFingerprint`, `Value`, `Reason`, `ExpiresAtUtc?`).
- Evaluate provider `RiskScore`/AVS/CVV, billing/shipping/IP mismatch, high-value first orders, sliding-window velocity, blocklists, and `Customer.IsFlagged` at checkout / `PaymentCreatedNotification` (priority 500–1000).
- Persist `FraudAssessment` (`CompositeRiskScore`, `RiskLevel`, `TriggeredRulesJson`, `ReviewStatus`) and add Backoffice **Fraud Review Queue** (Approve releases `OrderHoldReason.FraudReview` & optionally captures; Reject voids/refunds, cancels, optionally blocklists).

### 6.2 Scoped M2M Admin API Keys, Waitlist & Server-Side CAPI *(API Keys shipped in Phase 21; Waitlist shipped in Phase 19)*
*(Public Headless Catalog API already shipped in `P5.4`.)*
- **M2M Admin API Keys (`CommerceApiKey`, Shipped in Phase 21):** `StoreId?`, `KeyPrefix` (`mk_live_...`), per-key salted HMAC-SHA256 hash, RBAC `Permissions`, per-key `RateLimitPerMinute`, optional IP/CIDR allowlist, `ExpiresAtUtc?`, `IsRevoked`; `CommerceApiKeyMiddleware` + `CommerceApiKeyAuthenticationHandler` (`X-Merchello-Api-Key` / `Bearer mk_...`) on `/umbraco/api/v1/*`, attributing `API Key: <Name> (<Prefix>)` (`Source = "API"`) in `AuditTrailEntry`, plus Backoffice `API Keys` workspace.
- **Back-in-Stock Waitlist (`BackInStockSubscription`, Shipped in Phase 19):** Unique active `(StoreId, ProductId, NormalizedEmail)`, rate-limited public subscribe/unsubscribe, batched restock emails when available stock crosses `<= 0` → `> 0`.
- **Server-Side Conversion Tracking (`IConversionTrackingProvider`, `ExtensionManager` — Deferred on-demand):** Built-in **Meta CAPI** & **GA4 Measurement Protocol**, triggered on `PaymentCreatedNotification` (`2200`, never throwing) via `OutboundDelivery` with shared `CheckoutSession` `EventId` echoed by `analytics.js` for deduplication, honoring consent.

---

## Wave 3: Enterprise B2B & Cross-Border Duties

### 6.3 Enterprise B2B Suite
- **Companies & Locations:** `Company` (`StoreId`, `ExternalId`, `TaxExemptionNumber`, `VatNumber`, `HasAccountTerms`, `PaymentTermsDays`, `CreditLimit`, `CreditEnforcementMode`, `DefaultPriceListId?`), `CompanyLocation` (multi Ship-To/Bill-To branches with overrides), `CompanyContact` (`Buyer|Approver|CompanyAdmin` + per-buyer `ApprovalThreshold`), consolidated Company Statements.
- **MOQ & Case Packs:** `QuantityRule` per `(PriceListId, ProductId)` or product (`MinOrderQuantity`, `MaxOrderQuantity`, `QuantityIncrement`), enforced server-side in basket & checkout.
- **Hard Credit Limits & Approvals:** `CreditEnforcementMode` (`WarnOnly|HoldForApproval|HardBlock`) evaluating `(Outstanding + NewOrder) > CreditLimit`; approval holds use `OrderHoldReason.CreditLimitExceeded` / `B2BApprovalRequired` and notify `Approver` contacts.
- **EU VIES / UK HMRC VAT Validation (`IVatValidationService`):** Cached live format + registration check persisting `VatNumber`/`ValidationStatus`/`Reference`/`ValidatedAtUtc` as audit proof, applying 0% B2B Reverse Charge and invoice legal text.
- **Deposits & Payment Schedules (`InvoicePaymentSchedule`):** Multi-installment schedules (`AtCheckout|OnShipment|FixedDate|NetDays`) wired into checkout, `InvoiceReminderJob`, and `IPaymentService.CalculatePaymentStatus()`.

### 6.4 Cross-Border Duties & Import Taxes (DDP / Landed Cost)
- Add `CountryOfOrigin` (`string(2)?`, ISO-3166-1 alpha-2) to `ProductRoot`/`Product` (note: `DataSync` & `FulfilmentProduct` already have the field).
- Add pluggable `ILandedCostProvider` (`ExtensionManager`: Avalara Cross-Border, Zonos, EasyPost/DHL Landed Cost, table fallback) + `Incoterms` (`DAP|DDP`) per Market/zone.
- Calculate duties, import VAT/GST, and brokerage in `ICheckoutService.CalculateBasketAsync()`, store `DutyAmount`/`ImportTaxAmount`/`DutyAmountInStoreCurrency` on `Invoice` (+ optional `LineItemType.Duty`), and pass to customs labels (§4.3) & 3PLs.

---

## Optional Incremental `2.x`/`3.x` Follow-Ups (Non-Breaking)

Small optional enhancements deferred from shipped `P5` Subscriptions & Search specs (and `Merchello.Automate` growth):
- **Subscriptions:** Plan switching with proration (`ChangeSubscriptionPlanAsync` + `ProrationBehavior`), manual admin sync (`POST /subscriptions/{id}/sync` using existing `GetProviderSubscriptionAsync`), `SubscriptionTrialEndingNotification` + `subscription.trial_ending` webhook (`WebhookEventType.SubscriptionTrialEnding = 107` enum already exists) + `SubscriptionStatusChangedNotification`, Payment Provider Test Modal subscription sandbox tab, and syncing Stripe Customer Portal payment-method changes back to `SavedPaymentMethod`.
- **Product Search:** Lifecycle notifications (`ProductIndexing`, `ProductIndexed`, `SearchReindexStarted/Completed`), inventory-event reindexing (`Stock{Adjusted,Allocated,Released}` in `SearchIndexNotificationHandler`), async/background catalog rebuild with progress, spelling/"did you mean" + fuzzy flag + facet swatch metadata (`HexColor`/`ImageUrl`), and `ValidateConfigurationAsync` / `POST /search-providers/{key}/test`.
- **Umbraco Automate:** Add incremental triggers/actions to `Umbraco.Community.Merchello.Automate` as `4.x` ships Returns/RMA, Fraud, B2B, and Store Credit.
