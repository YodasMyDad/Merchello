# Merchello Shopify Parity Roadmap (Phase-by-Phase Execution Tracker)

Actionable, code-verified, phase-by-phase roadmap for closing the real gaps between Merchello and Shopify / Shopify Plus—while leveraging Umbraco CMS and official Umbraco add-ons (`Umbraco Engage`, `Umbraco Search`, `Umbraco Forms`, `Umbraco Block Grid`, `Umbraco 19 Core Segments`, `Umbraco Automate`, `Umbraco AI`) rather than rebuilding what Umbraco already owns.

---

## How to Use This File (Agent Execution Protocol)

When assigned a phase (e.g. *"Implement Phase 2 from `docs/future/shopify-parity-roadmap.md`"*):

1. **Check prerequisites & branch:** Read [AGENTS.md](../../AGENTS.md) and confirm the target branch (`v17/main` for shared `2.x`/`3.x`/`4.x` work with tri-branch migration parity via `.\scripts\add-migration.ps1`, or `v19/main` for Umbraco 19-only work).
2. **Trace real code first:** Never assume a checkbox description is exhaustive—inspect the cited files and linked blueprints in `docs/future/` before coding.
3. **Claim the phase:** Change its status in the **Master Progress Table** below from `Pending` to `In Progress` (`[~]`).
4. **Stay scoped to the phase:** Deliver backend + API + Backoffice/Storefront UI + localization (all 28 languages if UI strings are added) + unit/integration tests for this phase only. Do not silently pull in later phases.
5. **Verify before marking complete:**
   - Frontend: `Push-Location src/Merchello/Client; npm run build; Pop-Location` (runs `test:run`, backoffice, checkout, widgets)
   - Backend: `dotnet build src/Merchello.sln` and `dotnet test src/Merchello.Tests/Merchello.Tests.csproj --no-build`
   - Upgrade safety: Verify existing DB rows with legacy defaults/nulls continue to work after applying the new migration cleanly (both SQLite & SQL Server migrations generated via `.\scripts\add-migration.ps1`)
   - Live browser verification against `Merchello.Site` for UI/storefront/checkout changes (per `AGENTS.md`), cleaning up any temporary DBs or `Merchello.Site` runtime artifacts afterwards
6. **Update docs, mark complete & commit:**
   - Update all affected documentation: `docs/internal/` (architecture, services/APIs, subsystems), `docs/documentation/` & `mkdocs.yml` (user/integrator-facing features—run `.\scripts\generate-llms-txt.ps1` and `mkdocs build --strict` if installed when public docs change), `AGENTS.md` (if new invariants/pitfalls were discovered), and `docs/future/README.md` (if a blueprint such as `returns-rma.md`, `audit-trail.md`, or `rate-limiting-v2.md` is now shipped).
   - Check off every `[x]` task under the phase and set its status to `[x] Done` in the Master Progress Table with completion date, migration name (if any), and concise notes.
   - Stage explicit files only (never `git add -A` over untracked temp files, secrets, or `Merchello.Site` test artifacts) and create a clean local commit (e.g. `feat(phase-X): <phase summary>`). Do not push or bypass hooks (`--no-verify`).

---

## Non-Breaking Upgrades & Migration Discipline (Mandatory for Every Phase)

Every phase MUST allow existing merchants to upgrade cleanly between versions (including `2.x → 3.x → 4.x`) with **zero breaking changes and zero manual database intervention**:

1. **Additive-Only Schema Migrations (Dual-Provider Parity):**
   - Generate every migration **once on `v17/main`** via `.\scripts\add-migration.ps1` (creating both SQLite and SQL Server migrations) and merge/cherry-pick the **exact same migration IDs** to `v18/main` and `v19/main`—never scaffold migrations separately on `v18/main` or `v19/main`.
   - **Never drop, rename, or tighten existing columns/tables** (`NOT NULL` without a SQL default, shrinking column lengths, or destructive rebuilds). New columns MUST be nullable or carry safe SQL defaults so existing rows migrate cleanly.
   - Any new unique index scoped by nullable `StoreId` MUST use **paired filtered unique indexes** (`WHERE [StoreId] IS NULL` and `WHERE [StoreId] IS NOT NULL`) across both SQLite and SQL Server.
   - Data backfills MUST be automatic and idempotent (safe to re-run, zero manual SQL scripts). Legacy data shapes (e.g. `ProductRoot.IsSubscriptionProduct`, manual `ProductCollection`s, legacy `Customer.AcceptsMarketing`, existing `Invoice`/`Order` rows) MUST continue working seamlessly via safe defaults/fallbacks.
2. **Non-Breaking C#, HTTP API, DTO & UI Contracts:**
   - Never add abstract methods to existing public interfaces or required parameters to existing public methods/constructors—use **C# Default Interface Methods (DIMs)**, companion interfaces (e.g. `IShippingLabelProvider`, `IShippingTrackingProvider`), or optional `init` properties with safe defaults on RORO parameter models and DTOs.
   - Never remove or rename existing public API routes, JSON DTO fields, Razor view paths, unhashed checkout/widget asset URLs, or custom element tag names/attributes.
   - Any new RBAC permission verb (`Merchello.*`) MUST use a new versioned idempotent backfill key in `EnsureMerchelloPermissionsHandler` (e.g., `.v2`, `.v3`) so upgrading admins automatically receive the new verbs without losing access.
   - Preserve existing live-store behavior by default: new restrictions or behavioral changes MUST be **opt-in** with backward-compatible defaults (e.g. `PurchaseOrder.RequireApprovedAccountTerms = false`, `AllowBackorder = false`, `CollectionType = Manual`, `IsArchived = false`) so upgrading never unexpectedly breaks a live checkout or storefront.

---

## Master Progress Table

Status legend: `[ ] Pending` · `[~] In Progress` · `[x] Done` · `[-] Skipped / Deferred`

| Phase | Wave | Title | Strategy | DB Migration | Depends On | Status | Notes |
| --- | --- | --- | --- | --- | --- | --- | --- |
| **Phase 1** | 1 — Stabilize | Compliance & Financial Ledger Bug Fixes | Core | Yes | None | `[x] Done` | 2026-12-16 · Migration: `AddCustomerMarketingConsentAuditFields` · GDPR consent audit + optional double opt-in (`RequireMarketingDoubleOptIn = false` default), explicit opt-out & express checkout preservation, cart-recovery unsubscribe propagation, lost chargeback ledger debit (`PaymentType.Chargeback` / `InvoicePaymentStatus.ChargedBack`), refund/chargeback date attribution by `Payment.DateCreated`. |
| **Phase 2** | 1 — Stabilize | Customer Account Portal Completion | Core | No | None | `[x] Done` | 2026-12-16 · No migration · Wired Saved Payment Methods mutations (`/setup`, `/confirm`, `/set-default`, `DELETE`) with Stripe/Braintree/PayPal redirect support, Country+Region dropdowns & full address fields (`company`, `addressTwo`, `regionCode`, `phone`), Orders pagination ("Load more") + full breakdown/addresses, customer-scoped `GET /orders/{invoiceId}/invoice-pdf`, header Sign Out + Profile password change + safe `returnUrl` polish, 63 new 28-language localization keys, Vitest + backend integration/IDOR/CSRF tests, and live browser QA. |
| **Phase 3** | 1 — Stabilize | Backoffice Quick-Win Wiring & PDF Branding | Core | No | None | `[x] Done` | 2026-12-16 · No migration · Upgraded Draft Orders UI with Customer Picker (saved-address auto-fill/quick-apply), Product Picker (tax/COGS catalog hydration), and full Billing/Shipping Country+Region addresses; wired Customer Edit modal Saved Addresses CRUD + `PreferredCulture`; exposed `ProductStatus` column/filter (`Draft`/`Active`/`Archived`) and `datecreated`/`dateupdated`/`popularity` sorts on Products List (with root-level completed-order popularity aggregation); kept multi-variant Filters tab visible with indeterminate `"Mixed"` batch delta apply (`GET/PUT products/{productRootId}/variant-filters`); added branded PDF Invoices, Packing Slips, Pick Lists, and Quotes (Umbraco logo via `IMediaContentResolver`, `TaxRegistrationNumber`, `IPaymentService`-backed Paid/Partially Paid/Unpaid/Cancelled status stamps, wrapped `DocumentFooterNotes`); added 57 28-language localization keys, Vitest + xUnit integration tests, and passed live Backoffice browser QA. |
| **Phase 4** | 1 — Stabilize | Starter Site & Storefront Widget Wiring | Core | No | None | `[x] Done` | 2026-12-16 · No migration · Fixed Starter PDP SEO (`NoIndex`, `OpenGraphImage`, self-referencing/custom `canonical`, `hreflang` from `AlternateUrls`, enriched JSON-LD `Product` schema with `@id`, `brand`, `gtin`, `aggregateRating`, and resolved Market/Member/Google-Auto-Discount price); wired `MerchelloStarRating`, `MerchelloProductReviews`, and `@id`-linked `MerchelloReviewSchema`; added `OptionInputType` (`Text`/`TextArea`/`Date`/`Number`/`FileUpload` + `/custom-uploads`) in `ProductAddonSelector` + custom-property chips on `/basket`; exposed `IPriceResolutionService.ResolvePriceTiersAsync` DIM + `CatalogProductDetailDto.PriceTiers`/`BundleComponents` + `CatalogProductSummaryDto` sale/compare-at fields + `StorefrontBasketDto.AppliedDiscounts`; rendered bundle "What's Included" & interactive volume pricing tables on PDP; added applied-discount chips + promo removal to `<merchello-mini-cart>` and pagination, compare-at prices, and sale badges to `<merchello-product-grid>` with 5 new 28-language localization keys; added Vitest + xUnit integration tests and passed live browser QA in `Merchello.Site`. |
| **Phase 5** | 2 — Merchant Cockpit | Returns, Exchanges & Item-Level Refunds (RMA) | Core + Automate/AI | Yes | Phase 1 | `[x] Done` | 2026-12-16 · Migration: `AddReturnMultiStoreAndLifecycleFields` · Full RMA engine (`ReturnFactory`, `IReturnService`/`ReturnService` with per-return locks, post-discount Gross/Net + FX refund math, restocking fees, `IInventoryService.ReverseAllocationAsync` with Damaged/Defective block, refund/store-credit/exchange settlement & deterministic idempotency keys), paired filtered unique `RmaNumber` indexes (`StoreId`), default `ReturnReason` startup seeding, GDPR `CancellationReason` erasure, 12 `Return*` notifications, Invoice timeline, 5 MJML email templates & 6 email/webhook topics, 4 Automate triggers, 2 AI tools + `MerchelloReturnEntityAdapter`, `ReturnsApiController` (RBAC + `IRefundAuthorizationService` refund caps), Account Portal self-service return endpoints & Returns tab, Backoffice Returns workspace + Order Detail RMA card + Store Settings Return Reasons tab, 28-language localization (181 Backoffice + 41 Storefront keys), Vitest + xUnit integration/IDOR/multi-store tests, and live Backoffice browser QA. |
| **Phase 6** | 2 — Merchant Cockpit | No-Code Email Copy & Document Template Customizer | Core | Yes | Phase 3 | `[x] Done` | 2026-12-16 · Migration: `AddEmailCopyAndDocumentTemplateCustomization` · Added editable no-code email copy on `EmailConfiguration` (`UseCustomCopy`, `HeadingExpression`, `BodyContent`, `CtaLabelExpression`, `CtaUrlExpression`, `FooterCopyExpression`, `IncludeOrderSummary`), store email branding (`HeaderLogoMediaKey`, `HeaderBackgroundColor`, `LogoMaxWidth`, `DefaultFooterText`, `SocialLinks`), `IEmailContentSanitizer` (strict email HTML allowlist + safe URLs + `<mj-*>` stripping), `ICustomEmailCopyRenderer` (MJML fail-closed + dynamic Order/Shipment/Cart/Return summaries while preserving host `/Views/Emails/*.cshtml` overrides when `UseCustomCopy = false`), `EmailStarterCopyProvider` (`GET emails/topics/{topic}/starter-copy`), and Backoffice **Content & Preview** tab with formatting toolbar, token cursor insertion, and sandboxed live desktop/mobile preview; wired `DocumentTemplate.PdfSettings` (`PdfSettingsJson`: A4/Letter/Legal, logo override, accent color, tax reg ID, bank details, custom header/footer, column/section toggles), built-in template customization & reset (`POST document-templates/{alias}/reset`), `IDocumentHtmlToPdfRenderer` (sanitized HTML + `{{token}}`/`{{block:...}}` → multi-page PDFsharp PDF), custom CSV columns in `TemplateContent`, live sample preview (`POST document-templates/preview`), Backoffice Document Template Customizer modal, ConfigSync roundtrip, 120 28-language localization keys, Vitest + xUnit/XSS/upgrade tests, and live browser QA. |
| **Phase 7** | 2 — Merchant Cockpit | Merchant Financial/Tax Analytics & CSV/XLSX Exports | Core | No | Phase 1 | `[x] Done` | 2026-12-16 · No migration · Surfaced COGS, Gross Profit & Gross Profit Margin in `analytics-breakdown.element.ts`; exposed `GET reporting/best-sellers`; fixed inclusive `Last 7 days`/`Last 30 days` date ranges; added `TimeSeriesGranularity` (`Auto`/`Hourly`/`Daily`/`Weekly`/`Monthly`) with 24-hour single-day charts & hourly KPI sparklines; added companion `IFinancialReportingService` & `IReportExportService` covering Tax Liability (Country/Region/Tax Group/Rate/VAT Reverse-Charge + shipping tax reconciliation), Product & SKU Performance (SKU/Product/Collection/Vendor + RMA return rate), 8-Dimension Sales Breakdown (Channel/Store/Market/Country/Currency/PaymentProvider/DiscountCode/Vendor), Payment/Refund/Dispute/Settlement FX Reconciliation, Inventory Valuation/Sell-Through/Low/Out/Dead Stock (multi-store catalog/warehouse scoped), and Customer LTV Percentiles + Monthly Cohort Retention Matrix; added pure-BCL streaming UTF-8 BOM CSV + OpenXML `.xlsx` exports (`format=csv\|xlsx` + `/reporting/export/{reportType}`) with formula-injection neutralization; built 7-tab Backoffice Analytics UI, 120 28-language localization keys, Vitest + xUnit/upgrade/multi-store tests, and passed live Backoffice browser QA. Traffic/funnels → Phase 16. |
| **Phase 8** | 2 — Merchant Cockpit | Catalog Ops, Simple-Mode Inventory & Backorders | Core | Yes | Phase 3 | `[x] Done` | 2026-12-16 · Migration: `AddCatalogOpsTagsVendorAndBackorders` · Promoted indexed `ProductRoot.Vendor` (`nvarchar(200)?`) + normalized `ProductTag`/`ProductRootTag` tables (with idempotent `EnsureProductVendorAndTagsBackfillHandler` startup backfill from legacy `ExtendedData`, autocomplete APIs, Products list filtering, and Reporting/DataSync/ProductSync/Headless Catalog wiring); added `IProductCatalogOpsService` (`POST /products/{id}/clone` deep-cloning options/values with remapped `VariantOptionsKey`, variants, packages, warehouse links with optional zeroed stock, collections, tags, filters, bundles, shipping restrictions, and media into `Draft` with unique SKUs/slugs; `POST /products/bulk-edit` ≤200 products for status/tax/vendor/price/compare-at/tags/collections/warehouses with per-root cancel rollback & store scoping); built Backoffice Clone & Bulk Edit modals, Vendor autocomplete + Tag chips, and inline SKU/Price/Stock editing on the Variants tab; added first-class **Inventory** workspace (`Merchello.MenuItem.Inventory` without `StoreMode` gate, `GET /inventory`, `GET /inventory/movements`) visible in both Simple and Enterprise modes with inline Adjust/Set/Transfer + Movement History; implemented Backorders & Pre-Orders (`ProductWarehouse.{AllowBackorder,BackorderLimit}`, `Product.{IsPreOrder,ExpectedReleaseDateUtc}`, `ReserveStockDetailedAsync` negative reservation up to limit, `OrderStatus.AwaitingStock` routing + 3PL submission block, storefront/headless/email expected dates, and `IBackorderPromotionService`/`BackorderPromotionHandler` strict FIFO promotion + `FulfilmentHoldReleaseHandler` 3PL release); added 125 28-language localization keys, Vitest + xUnit/upgrade-compatibility tests, and passed live Backoffice + Storefront browser QA. |
| **Phase 9** | 2 — Merchant Cockpit | Rich & Automated (Smart) Collections | Core | Yes | Phase 8 | `[x] Done` | 2026-12-16 · Migration: `AddRichAndSmartCollections` · Extended `ProductCollection` with rich merchandising metadata (`Slug` with filtered unique index `WHERE [Slug] IS NOT NULL` + idempotent `EnsureProductCollectionSlugBackfillHandler`, `Description`, `ImageMediaKey`, SEO `PageTitle`/`MetaDescription`/`NoIndex`, `DefaultSortOrder`), `CollectionType` (`Manual`/`Automated`), `RuleMatchMode` (`All`/`Any`), `RulesJson` (`CollectionRule` across 9 fields × 6 operators), and `LastEvaluatedAtUtc`; upgraded `merchelloProductRootCollections` to explicit `ProductRootCollection` (`SortOrder` for `Featured` merchandising order + `IsAutomatic`); implemented pure SQLite-safe `CollectionRuleEvaluator`, `ISmartCollectionService`/`SmartCollectionService` (per-collection locks, pre-save preview, incremental product/bundle sync, full refresh & reconciliation), `SmartCollectionSyncNotificationHandler` (priority 1600), and cluster-safe `SmartCollectionReconciliationJob`; preserved manual `SortOrder` & automated memberships across product save/clone/bulk-edit; exposed Backoffice Collection CRUD/products/reorder/preview/refresh endpoints, Delivery API rich fields + `ImageUrl`, Headless `GET /collections/{slug}` & `DefaultSortOrder`/`Featured` sorting, and `<merchello-product-grid show-collection-header>`; built full routable Backoffice Collection Detail Workspace (drag/keyboard Featured reordering, smart rules builder + live preview, media picker, SEO, translations, read-only Automated badge on Product Detail); added 113 28-language localization keys, Vitest + xUnit/multi-store/upgrade-compatibility tests, and passed live Backoffice + Storefront API browser QA. |
| **Phase 10** | 2 — Merchant Cockpit | Order Ops Cockpit & Configurable Checkout Fields | Core | Yes | None | `[ ] Pending` | |
| **Phase 11** | 2 — Merchant Cockpit | Unified Customer Profile & Usable Segmentation | Core | No | Phase 1, Phase 3 | `[ ] Pending` | |
| **Phase 12** | 2 — Merchant Cockpit | Product SEO: Virtual XML Sitemap & Auto 301 Redirects | Core | Yes | None | `[ ] Pending` | |
| **Phase 13** | 3 — Storefront & Conversion | Storefront Search Overhaul & Umbraco Search Hook | Core + Umbraco Search | No | None | `[ ] Pending` | |
| **Phase 14** | 3 — Storefront & Conversion | Block Grid Commerce Starter Kit | Umbraco Core Block Grid | No | Phase 4, Phase 13 | `[ ] Pending` | |
| **Phase 15** | 3 — Storefront & Conversion | Checkout Polish & Local Pickup (BOPIS) | Core | Yes | Phase 10 | `[ ] Pending` | |
| **Phase 16** | 3 — Storefront & Conversion | Umbraco Add-On Hooks (`Engage`, `Forms`, Segments), UTMs & Social Feeds | Core + Companion Packages | Yes | Phase 11 | `[ ] Pending` | |
| **Phase 17** | 4 — Fulfilment & Growth | In-House Shipping Labels & Live Carrier Tracking Sync | Core Providers | Yes | None | `[ ] Pending` | |
| **Phase 18** | 4 — Fulfilment & Growth | Production-Grade Subscriptions (Selling Plans & Dunning) | Core | Yes | Phase 2 | `[~] Partial` | Core physical/digital renewals, dunning & 8 emails/webhooks, PayPal auto-plan + approval CTA, Braintree guard, AI/Automate shipped; Selling Plans (`SellingPlanGroup`/`SellingPlan`), `$0` trials & shopper skip/reschedule/swap remain |
| **Phase 19** | 4 — Fulfilment & Growth | Conversion Boosters (Waitlist, Store Credit, Wishlists, Discounts) | Core | Yes | Phase 5 | `[ ] Pending` | |
| **Phase 20** | 4 — Fulfilment & Growth | Airtight Shopify-to-Merchello Migration (`DataSync`) | Core | No | Phase 9, Phase 12 | `[ ] Pending` | |
| **Phase 21** | 5 — Enterprise / Plus | M2M Admin API Keys, Rich Webhooks & Compliance Audit Trail | Core | Yes | None | `[ ] Pending` | Spec: [audit-trail.md](audit-trail.md) |
| **Phase 22** | 5 — Enterprise / Plus | Enterprise B2B / Wholesale Suite | Core + Forms | Yes | Phase 10 | `[ ] Pending` | |
| **Phase 23** | 5 — Enterprise / Plus | Advanced Warehouse Ops, Smart Routing, BYOB Bundles & Digital Keys | Core | Yes | Phase 8 | `[ ] Pending` | |
| **Phase 24** | 5 — Enterprise / Plus | EU Statutory Compliance, DDP Duties, Fraud Rules & Multi-Node Scale | Core | Yes | Phase 10, Phase 17 | `[ ] Pending` | Spec: [rate-limiting-v2.md](rate-limiting-v2.md) |

---

## Wave 1 — Stabilization & Finishing What Is Already Built

### Phase 1: Compliance & Financial Ledger Bug Fixes
**Goal:** Fix 3 confirmed GDPR and accounting defects in currently shipped code.
- [x] **GDPR marketing consent audit & opt-out:** Add `AcceptsMarketingUpdatedAtUtc`, consent source/opt-in level (plus optional double-opt-in confirmation flow) on `Customer` (`src/Merchello.Core/Customers/Models/Customer.cs`).
- [x] **Remove one-way marketing ratchet:** Fix `CustomerService.ApplyGetOrCreateUpdatesAsync` (`CustomerService.cs`) so explicit opt-out is respected instead of only upgrading `false → true`; stop hardcoding `AcceptsMarketing = false` on express checkout when consent was given.
- [x] **Propagate cart-recovery unsubscribe:** Update `AbandonedCheckoutService.UnsubscribeAsync` so unsubscribing also sets `Customer.AcceptsMarketing = false` (and updates consent timestamp) for matching customer records.
- [x] **Lost chargeback ledger reconciliation:** Update `PaymentService.RecordPaymentDisputeAsync` (`PaymentService.cs`) so resolving a dispute as `"lost"` records a proper chargeback debit/ledger adjustment and updates `InvoicePaymentStatus` (preventing lost chargebacks from counting as `Paid` revenue).
- [x] **Refund date attribution in reports:** Fix `ReportingService.LoadBreakdownPeriodRawAsync` (`ReportingService.cs`) to attribute refunds by refund `Payment.DateCreated` rather than original `Invoice.DateCreated` (so closed prior-month financials don't shift retroactively).
- [x] **Tests & Migration:** Add unit/integration tests for each fix; generate additive SQLite + SQL Server migration via `.\scripts\add-migration.ps1`.

### Phase 2: Customer Account Portal Completion
**Goal:** Make `<merchello-account-portal>` genuinely usable for real shoppers by wiring existing backend endpoints and closing portal UX gaps.
- [x] **Saved Payment Methods mutations:** Wire existing `POST /setup`, `POST /confirm`, `POST /{id}/set-default`, and `DELETE /{id}` endpoints from `StorefrontSavedPaymentMethodsController` into `src/Merchello/Client/src/storefront-widgets/account-portal.element.ts` (currently read-only).
- [x] **Fix Address Book form:** Replace raw text `"Country Name"` / `"Country Code"` inputs in `account-portal.element.ts` with populated Country + Region/State dropdowns and add `addressTwo`, `company`, `regionCode`, and `phone` fields.
- [x] **Orders tab pagination & full detail:** Remove the hardcoded `pageSize=25` cap with pagination / "Load more"; render already-returned `subTotal`, `discount`, `shipping`, `tax`, `total`, `billingAddress`, and `shippingAddress`.
- [x] **Customer PDF Invoice download:** Add customer-scoped `GET /api/merchello/account/orders/{invoiceId}/invoice-pdf` on `CustomerAccountApiController` (enforcing `IsAnonymized == false` + `CustomerId` IDOR check + `IOrderDocumentRenderer`) and wire a "Download Invoice" button in the portal.
- [x] **Account auth controls:** Add a **Sign Out** button and basic password-change / return-URL polish in `<merchello-account-portal>`.
- [x] **Tests & Localization:** Add Vitest + backend integration tests and 28-language localization keys.

### Phase 3: Backoffice Quick-Win Wiring & PDF Branding
**Goal:** Close high-friction Backoffice UI gaps where the backend already supports the capability.
- [x] **Draft Orders UI pickers & addresses:** Upgrade `src/Merchello/Client/src/draft-orders/components/draft-orders-list.element.ts` (or dedicated create/edit modal) with `MERCHELLO_PRODUCT_PICKER_MODAL`, searchable Customer Picker, and full Billing/Shipping address fields (replacing manual SKU text inputs and raw country code string).
- [x] **Backoffice Customer Address CRUD & culture:** Wire existing `POST/PUT/DELETE customers/{id}/addresses` endpoints from `CustomersApiController` and `Customer.PreferredCulture` into `customer-edit-modal.element.ts` (currently read-only cards).
- [x] **Products List status & sorts:** Display and filter by `ProductStatus` (`Draft` / `Active` / `Archived`) in `products-list.element.ts`, and expose `datecreated`, `dateupdated`, and `popularity` sorts already supported by `ProductsApiController`.
- [x] **Fix multi-variant Filters UX:** Keep Filters manageable at the product level (or allow batch-applying filters across variants) instead of hiding the Filters tab when a product has `> 1` variant (`product-detail.element.ts`).
- [x] **Branded PDF Invoices & Packing Slips:** Update `PdfOrderDocumentRenderer.cs` / `PdfService.cs` to render `MerchelloStore.StoreLogoMediaKey`, optional VAT/tax registration number, paid/unpaid status stamp, and configurable footer notes.
- [x] **Tests & Localization:** Add Vitest + .NET tests and verify live in Backoffice.

### Phase 4: Starter Site & Storefront Widget Wiring
**Goal:** Wire already-built Core commerce features into `Merchello.Site` / `StarterSite.Template` and polish existing drop-in widgets.
- [x] **Fix Starter PDP SEO:** Update `src/Merchello.Site/Views/Products/Default.cshtml` to emit `<meta name="robots" content="noindex">` when `ProductRoot.NoIndex == true`, honor `ProductRoot.OpenGraphImage`, emit `<link rel="alternate" hreflang="...">` from `Model.AlternateUrls`, and enrich JSON-LD `Product` schema (`brand`, `gtin`, `aggregateRating`, resolved display/market/Google-Auto-Discount price).
- [x] **Wire Reviews, Personalization, Bundles & Volume Pricing on PDP:** Render existing `MerchelloStarRating` / `MerchelloProductReviews` / `MerchelloReviewSchema`, support `OptionInputType` (`Text`, `TextArea`, `Date`, `Number`, `FileUpload`) in `ProductAddonSelector`, show included components for `IsBundle` products, and expose `PriceListEntry.MinQuantity` tier tables on `CatalogProductDetailDto` + PDP.
- [x] **Widget polish:** Add applied-discount chips + remove button to `<merchello-mini-cart>`; add pagination, compare-at/sale prices, and sale badges to `<merchello-product-grid>`.
- [x] **Tests & Browser QA:** Run Vitest + verify rendered HTML/JSON-LD and widgets live in `Merchello.Site`.

---

## Wave 2 — Core Merchant Cockpit (Day-1 Shopify Parity)

### Phase 5: Returns, Exchanges & Item-Level Refunds (RMA)
**Goal:** Ship end-to-end self-service and staff RMA workflows, replacing flat dollar-only refunds.
**Blueprint:** Follow [returns-rma.md](returns-rma.md) in full.
- [x] **Additive migration:** Add `StoreId` + paired filtered unique `RmaNumber` indexes to `merchelloReturns` (SQLite + SQL Server).
- [x] **Core engine:** Implement `ReturnFactory`, `IReturnService` / `ReturnService` (request, approve, reject, receive, inspect/grade condition, restock via `IInventoryService.ReverseAllocationAsync`, refund to original payment / store credit / exchange with restocking fee & multi-currency math).
- [x] **Events & integrations:** Add 12 `Return*` notifications and wire into `EmailTopicRegistry`, `WebhookTopicRegistry`, `Merchello.Automate`, and `Merchello.AI`.
- [x] **APIs & UI:** Build `ReturnsApiController` (with RBAC + `IRefundAuthorizationService` caps), Account Portal self-service return endpoints + tab, Backoffice `Returns` workspace + item-level refund/restock modal, and default `ReturnReason` seeding.
- [x] **Tests & Localization:** Unit/integration tests + 28-language keys + browser QA.

### Phase 6: No-Code Email Copy & Document Template Customizer
**Goal:** Let non-developer merchants customize default-language email copy and invoice/packing slip PDFs directly in Backoffice.
- [x] **Editable Email Copy & Branding:** Add store-editable email subject, heading, body blocks/rich text, CTA label, and footer copy on `EmailConfiguration` (with `{{token}}` picker, header logo/social links, and live sandboxed preview) while keeping host `/Views/Emails/*.cshtml` overrides working seamlessly.
- [x] **Editable Document Templates:** Wire `DocumentTemplate.TemplateContent` (currently unused) + structured PDF settings (logo, paper size A4/Letter, tax registration ID, bank details, custom header/footer, column toggles) into Backoffice `Document Templates` UI and renderer; support clean HTML-to-PDF rendering or editable template layouts for custom print documents instead of returning raw `text/html`.
- [x] **Tests & Migration:** Additive migration, rendering tests, XSS/sanitization tests, browser QA.

### Phase 7: Merchant Financial/Tax Analytics & CSV/XLSX Exports
**Goal:** Turn Analytics from 4 KPI cards into a real financial & operational reporting suite. *(Leave visitor/traffic/funnel/A-B analytics to Phase 16 `Merchello.Engage`.)*
**Reference:** [v19-enterprise-roadmap.md §1.1](v19-enterprise-roadmap.md#11-deep-financial--operational-reporting--exports)
- [x] **Immediate UI fixes:** Display already-computed `TotalCost`, `GrossProfit`, `GrossProfitMargin` in `analytics-breakdown.element.ts`; expose `GetBestSellersAsync` on `ReportingApiController`; fix `Last 7 days` off-by-one; add Hourly / Daily / Weekly / Monthly granularity so "Today" shows an hourly chart.
- [x] **Tax Liability Report:** Net/taxable/exempt sales and tax collected by Country, Region, Tax Group, Rate, and VAT Reverse-Charge status.
- [x] **Product & SKU Performance Report:** Units sold, gross/net revenue, discounts, COGS, gross profit, margin %, and return rate by SKU, Product, Collection, and Vendor.
- [x] **Dimensional & Reconciliation Reports:** Sales by Channel (`Invoice.Source`), Store, Market, Country, Currency, Payment Provider, and Discount Code; Payment/Refund/Settlement FX variance reconciliation; Inventory Valuation, Sell-Through, Low Stock & Dead Stock.
- [x] **Streaming Exports:** Add `format=csv|xlsx` download across all reports (SQLite-safe in-memory aggregation + concrete `*ReportDto`/`*PageDto` types for OpenAPI).
- [x] **Tests & UI:** Backoffice Analytics tabs/tables + unit/integration tests.

### Phase 8: Catalog Ops, Simple-Mode Inventory & Backorders
**Goal:** Give merchants Shopify-grade daily catalog and inventory workflows in both Simple and Enterprise modes.
**Reference:** [v19-enterprise-roadmap.md §2.1 & §3.1](v19-enterprise-roadmap.md)
- [x] **First-class Vendor & Product Tags:** Add indexed `Vendor` on `ProductRoot` and normalized `ProductTag` / `ProductRootTag` tables (with Backoffice autocomplete tag input and filtering).
- [x] **Product Cloning:** Add `POST /umbraco/api/v1/products/{id}/clone` deep-cloning root, options, variants, packages, warehouse links (optional zeroed stock), collections, tags, and media into `Draft` with unique SKUs/slug.
- [x] **Cross-Product Bulk Editor & Inline Variant Grid:** Add `POST /umbraco/api/v1/products/bulk-edit` (price/compare-at adjustments, status, tax group, vendor, add/remove tags/collections, warehouses) + Backoffice bulk-edit modal & inline price/SKU/stock editing on the product Variants table.
- [x] **Dedicated Inventory Screen (All Store Modes):** Expose a first-class **Inventory** navigation item visible in *both* Simple and Enterprise modes with cross-location stock search, inline adjustment with reason, and movement history.
- [x] **Backorders & Pre-Orders:** Add `AllowBackorder`, `BackorderLimit` on `ProductWarehouse`, plus `IsPreOrder` and `ExpectedReleaseDateUtc` on `Product`; allow negative reservation up to `BackorderLimit`, route orders to `OrderStatus.AwaitingStock`, surface expected dates on storefront/emails, and promote oldest `AwaitingStock` orders (FIFO) on stock replenishment.
- [x] **Tests & Migration:** Additive migration + full backend/frontend tests.

### Phase 9: Rich & Automated (Smart) Collections
**Goal:** Upgrade Collections from a bare `Name` string into full merchandising collections with automatic rule-based Smart Collections.
**Reference:** [v19-enterprise-roadmap.md §2.3](v19-enterprise-roadmap.md#23-automated--smart-collections)
- [x] **Rich Collection Metadata & Sorting:** Extend `ProductCollection` with `Slug`, `Description`, `ImageMediaKey`, SEO fields (`PageTitle`, `MetaDescription`, `NoIndex`), default sort order, and manual `"Featured"` product sort ordering (`SortOrder` on join table).
- [x] **Collection Workspace UI:** Let merchants view, reorder, add, and remove products directly inside a Collection (not only one-way from each product).
- [x] **Automated / Smart Collections:** Add `CollectionType` (`Manual` / `Automated`), `RuleMatchMode` (`All` / `Any`), and `CollectionRule` (`Price`, `CompareAtPrice`, `OnSale`, `InStock`, `Tag`, `Vendor`, `ProductType`, `Title`, `DateCreated`); materialize memberships into the join table for O(1) storefront reads and refresh incrementally on product/stock notifications + periodic reconciliation job.
- [x] **Tests & Migration:** Additive migration + headless catalog/widget support + tests.

### Phase 10: Order Ops Cockpit & Configurable Checkout Fields
**Goal:** Upgrade daily order operations and give merchants backoffice control over checkout fields, notes, and policies.
**Reference:** [v19-enterprise-roadmap.md §4.1 & §4.2](v19-enterprise-roadmap.md)
- [ ] **Order Tags, Archiving & Structured Holds:** Add `Tags`, `IsArchived`, `ArchivedAtUtc` on `Invoice` and structured `OrderHoldReason` / `HoldReasonNotes` / `HoldReleasedBy/AtUtc` on `Order`.
- [ ] **Orders List Filters, Saved Views & Bulk Actions:** Add filters for date range, custom order status, channel/source, warehouse, payment provider, currency, and risk level; saved filter views; bulk tag, archive, fulfill, capture, assign custom status, and cancel.
- [ ] **Order Detail Ops:** Add **"Resend Email"** (confirmation / invoice / shipping) and **"Duplicate Order"** buttons, show inline email delivery log in order timeline, allow editing unfulfilled items on partially shipped orders, and add **Warehouse Reassignment / Split** (`POST /orders/{orderId}/reassign-warehouse`).
- [ ] **Checkout Order Notes, Gift Mode & Field Toggles:** Promote/wire `CustomerNote`, `DeliveryInstructions`, `IsGift`, and `GiftMessage` into checkout, packing slips (auto-hiding prices when `IsGift == true`), emails, and 3PL payloads; add Backoffice Store Settings toggles for Guest Checkout policy, `Company` field (hidden/optional/required), `Address 2`, Marketing opt-in visibility/default, hiding Gift Card input when unused, plus **Refund Policy** and **Shipping Policy** settings.
- [ ] **Tests & Migration:** Additive migration + Checkout/Backoffice tests + browser QA.

### Phase 11: Unified Customer Profile & Usable Segmentation
**Goal:** Replace split customer modals with a true Customer Workspace and fix Segment Builder limitations.
- [ ] **Customer Detail Workspace:** Create a routable Backoffice Customer Detail workspace showing lifetime spend (LTV), AOV, order count, orders table, editable addresses, internal notes, tags, marketing consent history, saved payment methods, gift cards, subscriptions, abandoned checkouts, email log, and GDPR/Merge tools.
- [ ] **Customers List Upgrade:** Add LTV, location, marketing status, tags, and account-terms columns; add sorting, filtering (by tag, marketing consent, flagged, tax exempt, account terms, country, segment), and built-in bulk actions (bulk tag, add to segment, CSV export).
- [ ] **Segment Builder Upgrade:** Expand `SegmentCriteriaField` & `SegmentCriteriaEvaluator` with `AcceptsMarketing`, purchased product/SKU/collection, active subscription, abandoned checkout, tax exempt, account terms, flagged, registered member vs guest, preferred culture, and currency/channel; replace free-text `Country` with a `CountryCode` dropdown and `Tag` with autocomplete; support nested `AND`/`OR` groups, live preview before saving, clickable preview rows, and **1-click CSV export**.
- [ ] **Tests & Localization:** Unit/integration tests + Vitest + 28-language keys.

### Phase 12: Product SEO — Virtual XML Sitemap & Automatic 301 Redirects
**Goal:** Close the two biggest SEO migration blockers for virtual `ProductContentFinder` routes.
**Reference:** [v19-enterprise-roadmap.md §2.2](v19-enterprise-roadmap.md#22-automatic-301-url-redirects--virtual-product-sitemap)
- [ ] **Automatic 301 URL Redirects:** Add `UrlRedirect` table (store/culture-scoped), auto-create `301` redirects on `ProductSavedNotification` when `RootUrl` or localized slug changes, flatten chains (`A→B→C` ⇒ `A→C`), prevent loops, evaluate cached redirects in middleware/`ProductContentFinder`, and build Backoffice Redirect CRUD + CSV import/export.
- [ ] **Virtual Product XML Sitemap:** Add `IProductSitemapService` and `/sitemap-products.xml` (50k-URL index pagination, `hreflang` alternates, last-modified dates, excluding `Draft`/`Archived`/`NoIndex`, multi-store scoped).
- [ ] **Tests & Migration:** Additive migration + redirect/sitemap integration tests.

---

## Wave 3 — Storefront, Search & Conversion Polish (Umbraco Ecosystem Strengths)

### Phase 13: Storefront Search Overhaul & Umbraco Search Hook
**Goal:** Make storefront search tolerant of real shopper queries and integrate cleanly with Umbraco Search / Examine.
- [ ] **Fix Search Relevance & Query Handling:** Upgrade built-in search (`LuceneSearchProvider` / `ISearchProvider`) with stop-word stripping, stemming (so plurals like `"hoodies"` match `"Hoodie"`), Levenshtein fuzzy typo tolerance, merchant-managed **synonyms** & **pinned/boosted results**, and remove `DatabaseSearchProvider`'s silent 2,000-product alphabetical truncation.
- [ ] **Umbraco Search / Examine Provider:** Add a real `UmbracoSearchProvider` (`ISearchProvider`) backed by Umbraco Search / Examine (preserving store-currency indexing, multi-store isolation, and incremental `SearchIndexNotificationHandler` updates) + register Merchello entities in **Umbraco Backoffice Global Search** (enforcing Merchello RBAC & store scope).
- [ ] **Sort & Discovery UX:** Add `bestselling`, `newest`, `featured`, and `rating` sorts across search & catalog APIs; add a drop-in **AJAX Faceted Filter widget** (with live facet counts and zero full-page reloads) and a dedicated `/search` results page.
- [ ] **Tests:** Search relevance, typo/plural/synonym tests, RBAC global search tests.

### Phase 14: Block Grid Commerce Starter Kit *(Umbraco Core Block Grid)*
**Goal:** Turn `Merchello.Site` / `StarterSite.Template` into a true Online Store 2.0-class Umbraco storefront without rebuilding a theme engine.
- [ ] **Umbraco Block Grid Commerce Blocks:** Create Element Types, uSync definitions, and Razor views for merchant-editable blocks: **Hero Banner**, **Announcement Bar**, **Featured Collection**, **Product Grid**, **Reviews Carousel**, **Newsletter / CTA**, and **Editorial / Lookbook**.
- [ ] **Complete Essential Storefront Pages:** Add missing starter pages & navigation links: **Customer Account**, **Login / Register / Reset Password**, **Search Results (`/search`)**, **Gift Card Balance**, and **Legal Policy Pages** (Terms, Privacy, Refunds, Shipping).
- [ ] **Clean Up Frontend Stack:** Remove hardcoded Razor homepage/header/footer copy and external CDN dependency sprawl so agencies get a cohesive, production-ready baseline.
- [ ] **Browser QA:** Test fresh `Setup Wizard` auto-install and starter editing end-to-end.

### Phase 15: Checkout Conversion Polish & Local Pickup (BOPIS)
**Goal:** Match Shopify Checkout's conversion features and add brick-and-click Local Pickup / Local Delivery.
**Reference:** [v19-enterprise-roadmap.md §3.4](v19-enterprise-roadmap.md#34-local-pickup-bopis--local-delivery)
- [ ] **Global Address Autocomplete:** Add at least one global `IAddressLookupProvider` (e.g., Google Places or Loqate) alongside existing UK-only `getAddress.io`.
- [ ] **Shareable Discount Links & Unified Input:** Add `/discount/{code}` (and `?discount=`) auto-apply middleware/route and unify the Discount Code / Gift Card UX cleanly (hiding Gift Card when unused).
- [ ] **Persistent Guest Order Status / Lookup Page:** Keep existing `/checkout/confirmation/{invoiceId}` working while adding a persistent signed order status / tracking URL plus a rate-limited Guest Order Lookup form (Order # + Email) so confirmation links don't dead-end after 24 hours.
- [ ] **Local Pickup (BOPIS) & Local Delivery:** Extend `Warehouse` with pickup & local-delivery settings/hours/radius/slots; expose `pickup:{warehouseId}` and `local:{warehouseId}` via `IShippingService`; add checkout Ship-vs-Pickup selector, `ShipmentType` (`Parcel` / `LocalPickup` / `LocalDelivery`), `ReadyForPickup` / `PickedUp` statuses, emails, and staff confirmation UI.
- [ ] *(Optional toggle)* Add 1-page vs multi-step checkout layout switcher and optional checkout tipping.
- [ ] **Tests & Migration:** Additive migration + full checkout E2E tests.

### Phase 16: Umbraco Add-On Hooks (`Engage`, `Forms`, Core Segments), UTMs & Social Feeds
**Goal:** Deliver full marketing/personalization/social-commerce capabilities by hooking into Umbraco add-ons rather than rebuilding them.
**Reference:** [docs/future/README.md](README.md), [v19-enterprise-roadmap.md §6.2](v19-enterprise-roadmap.md#62-scoped-m2m-admin-api-keys-waitlist--server-side-capi)
- [ ] **Optional `Umbraco.Community.Merchello.Engage` Companion Package:** Follow the `Merchello.AI` / `Merchello.Automate` zero-core-coupling pattern: custom Engage `ISegmentRule`s (Merchello `CustomerSegment`, basket value, purchase history, collections), notification-driven order/cart goal tracking linked to visitor profiles (respecting GDPR erasure), and a Commerce summary panel on Engage visitor profiles.
- [ ] **Umbraco 19 Core Segments Integration:** Expose Merchello `CustomerSegment`s to Umbraco 19 core segment options for free native block-level personalization without requiring Engage.
- [ ] **Optional `Merchello.Forms` Workflow Hooks:** Provide lightweight Umbraco Forms workflow types (`Subscribe to Merchello Marketing`, `Create Merchello Draft Order / RFQ`).
- [ ] **Core Order Attribution (UTMs & Referrer):** Capture `UtmSource`, `UtmMedium`, `UtmCampaign`, `UtmTerm`, `UtmContent`, `ClickId` (`gclid`/`fbclid`), `ReferringSite`, and `LandingPage` on `Basket` → `Invoice` and surface in Analytics/Order Detail.
- [ ] **Social Feeds & Server-Side CAPI:** Add **Meta (Facebook/Instagram)**, **TikTok**, and **Pinterest** channels to `ProductFeedChannelCatalog`; implement pluggable `IConversionTrackingProvider` with built-in **Meta CAPI** and **GA4 Measurement Protocol** (using shared `EventId` deduplication with `analytics.js` + storefront `view_item` / `add_to_cart` / `search` events).
- [ ] **Tests & Migration:** Additive migration + provider/companion tests.

---

## Wave 4 — Fulfilment, Subscriptions, Conversion Boosters & Shopify Migration

### Phase 17: In-House Shipping Labels & Live Carrier Tracking Sync
**Goal:** Move built-in shipping providers beyond rate-quoting to 1-click/batch label purchase and automatic delivery tracking.
**Reference:** [v19-enterprise-roadmap.md §4.3](v19-enterprise-roadmap.md#43-in-house-carrier-labels-customs--tracking-sync)
- [ ] **Non-Breaking Provider Interfaces:** Add `IShippingLabelProvider` (`PurchaseLabelAsync`, `VoidLabelAsync`, `GetSupportedLabelFormats` PDF/ZPL/PNG) and `IShippingTrackingProvider` (`GetTrackingStatusAsync`, `ParseTrackingWebhookAsync`).
- [ ] **Shipment Persistence & Customs:** Persist `LabelUrl`/`LabelDocumentKey`, `LabelFormat`, `LabelCost`/`Currency`, `ProviderShipmentId`, `LabelVoidedUtc`, and `CustomsDeclarationUrl` on `Shipment`; populate CN22/CN23 customs declarations from `HsCode`, `CountryOfOrigin`, weights, and values.
- [ ] **Provider Implementations:** Implement first on multi-carrier aggregators (**EasyPost**, **Shipmondo**), then direct carriers (**FedEx**, **UPS**, **DHL**); support return shipping labels (wired into Phase 5 Returns/RMA).
- [ ] **Tracking Sync & Backoffice UI:** Add webhook + polling job syncing `InTransit` → `OutForDelivery` → `Delivered` → `Exception` into `IShipmentService` (auto-completing delivered orders and triggering delivery emails) + 1-click & batch "Buy & Print Label" UI in Orders/Fulfillment.
- [ ] **Tests & Migration:** Additive migration + mocked carrier API tests + browser QA.

### Phase 18: Production-Grade Subscriptions (Selling Plans, Physical Renewals & Dunning)
**Goal:** Upgrade Subscriptions from a single-flag model into true Shopify Selling Plans / Recharge-caliber subscriptions.
- [ ] **Selling Plan Model (Non-Breaking):** Introduce additive `SellingPlanGroup` / `SellingPlan` tables so a single product can offer **One-Time Purchase OR Subscribe & Save X%** across multiple billing/delivery intervals (weekly/monthly/quarterly), prepaid multi-cycle plans, min commitment cycles, and genuine **\$0 upfront free trials**—while preserving legacy `ProductRoot.IsSubscriptionProduct` / `SubscriptionBillingInterval*` columns and existing subscriptions seamlessly via fallback.
- [x] **Fix Physical & Digital Renewal Fulfilment:** Updated `SubscriptionService.ProcessRenewalWebhookAsync` so physical-product renewals create `LineItemType.Product` orders with `OrderStatus.ReadyToFulfill`, warehouse resolution, `IInventoryService` stock reservation (`OrderStatus.AwaitingStock` on shortage), and post-commit `IFulfilmentSubmissionService` submission, while digital renewals generate download links + `DigitalProductDeliveredNotification` and `DigitalProductService` enforces revocation on `Cancelled`/`Ended`/`Paused`/`Unpaid`.
- [x] **Dunning, Trial-Ending & Subscription Emails:** Registered all 8 subscription topics in `EmailTopicRegistry`, `EmailNotificationHandler`, `EmailStarterPresetsService`, and compiled MJML templates (`subscription.created`, `renewed`, `payment_failed`, `trial_ending`, `cancelled`, `paused`, `resumed`, `ended`), wired `SubscriptionTrialEnding` in `PaymentWebhookController` + `WebhookNotificationHandler`, added dunning failure counters/reasons and `POST /subscriptions/{id}/sync`, and expanded `Merchello.AI` (`GetSubscriptionTool`, `MerchelloSubscriptionEntityAdapter`) and `Merchello.Automate` (8 triggers, 4 actions).
- [x] **PayPal Auto-Plan, Approval CTA & Gateway Guards:** Added PayPal on-demand Catalog Product + Billing Plan creation, surfaced PayPal's `ApprovalRedirectUrl` across Order Confirmation, Account Portal, and Backoffice, resolved Stripe Redirect default payment methods, backfilled vaulted `SavedPaymentMethodId` post-checkout, added Backoffice Gateway Plan ID fields (`StripePriceId`, `PayPalPlanId`, `BraintreePlanId`), and guarded Braintree checkout when `Braintree:PlanId` is missing.
- [ ] **Advanced Shopper Self-Service & Renewal Shipping Overrides:** Store dedicated editable shipping/billing addresses on `Subscription` (plus shipping cost recalculation on renewal) and expose self-service **skip next delivery**, **reschedule date**, **swap variant/plan** (with proration), **update quantity**, **update shipping address**, and **in-app payment method update**.
- [ ] **Selling Plans Migration & Tests:** Additive migration for `SellingPlanGroup` / `SellingPlan` + storefront Selling Plan picker + browser QA.

### Phase 19: Conversion Boosters (Waitlist, Store Credit, Wishlists & Discount Polish)
**Goal:** Ship high-ROI storefront conversion and promotional tools that merchants rely on weekly.
**Reference:** [v19-enterprise-roadmap.md §5.1, §5.2 & §6.2](v19-enterprise-roadmap.md)
- [ ] **Back-in-Stock Waitlist ("Notify Me"):** Add `BackInStockSubscription` table, rate-limited public subscribe/unsubscribe endpoints, storefront button on out-of-stock products, and batched restock notification job when stock moves `≤ 0 → > 0`.
- [ ] **Native Store Credit Wallet:** Add `StoreCreditAccount` + immutable `StoreCreditTransaction` ledger with FIFO expiring grants, 1-click checkout application for logged-in members, Account Portal balance view, and direct wiring to Phase 5 Returns/RMA.
- [ ] **Wishlists & Recently Viewed:** Add persistent member Wishlists (guest localStorage fallback + merge on login) with `<merchello-wishlist-button>` / Account tab and a lightweight `<merchello-recently-viewed>` widget.
- [ ] **Discount & Sale Polish:** Add native **First-Order-Only** eligibility (enforced by customer ID + normalized email for guests), optional **"Best Discount Wins"** selection mode, **Bulk Coupon CSV Export** (streaming without loading all codes into memory), partial/percentage shipping discounts (fixing multi-warehouse all-or-nothing), Market/Channel scoping, `MaxDiscountAmount` caps, and **Scheduled Price Sales** (`SaleStartUtc`/`SaleEndUtc`).
- [ ] **Tests & Migration:** Additive migration + unit/integration tests + browser QA.

### Phase 20: Airtight Shopify-to-Merchello Migration (`DataSync`)
**Goal:** Eliminate silent data loss so real Shopify merchants can migrate to Merchello with confidence.
- [ ] **Fix GraphQL Truncations & Mapping Bugs:** Add nested cursor pagination in `ShopifyAdminApiSourceAdapter` for variants (`>100`), media (`>30`), collections (`>10`), and line items (`>100`); preserve `ProductRoot.Status` (`Draft`/`Archived`); import multi-fulfillment / multi-tracking orders (not just `fulfillments[0]`); preserve historical order FX rates instead of converting with today's rate; import Markets pricing (`Price / *`) into `PriceListEntry`; fix digital-product-with-variants import error and `InventoryDataSyncProcessor` wiping weight when importing dimensions.
- [ ] **Migrated Customer Account Activation Flow:** Add a bulk **"Send Account Activation Invite"** workflow with signed single-use claim tokens so migrated Shopify customers can set a password and safely link to their imported `Customer` record & order history (without weakening `HasCustomerHistoryAsync` against unverified signups).
- [ ] **Missing Shopify Migration Entities:** Add `DataSync` adapters & processors for **Gift Cards**, **Discounts**, **Shopify URL Redirects** (feeding Phase 12 `UrlRedirect`), and **Markets / Price Lists**.
- [ ] **Tests:** End-to-end fixture tests covering large multi-variant, multi-shipment, multi-currency Shopify exports.

---

## Wave 5 — Enterprise / Shopify Plus Capabilities (Pick Based on Target Market)

### Phase 21: M2M Admin API Keys, Rich Webhooks & Compliance Audit Trail
**Goal:** Make ERP, middleware, Zapier/Make, and compliance integrations first-class.
**Blueprints:** [audit-trail.md](audit-trail.md) & [v19-enterprise-roadmap.md §6.2](v19-enterprise-roadmap.md#62-scoped-m2m-admin-api-keys-waitlist--server-side-capi)
- [ ] **Scoped M2M Admin API Keys (`CommerceApiKey`):** `mk_live_*` salted-hash keys scoped by `StoreId` + RBAC permissions + rate limit + expiry, authenticated via `X-Merchello-Api-Key` / `Bearer mk_*` on `/umbraco/api/v1/*` (no Umbraco Backoffice user session required).
- [ ] **Rich Webhooks & Missing Topics:** Enrich thin payloads (`order.*`, `invoice.*`, `product.*`, `customer.*`) with full entity details; add `payment.failed`, `payment.authorized`, `payment.captured`, `payment.dispute.opened/resolved`, `return.*`, and `review.*`; add auto-disable circuit breaker for dead endpoints.
- [ ] **Domain-Wide Compliance Audit Trail:** Execute [audit-trail.md](audit-trail.md) (`StoreId` migration, `IAuditTrailService`, `AuditChangeDetector`, `AuditTrailHandler` across orders/payments/products/discounts/settings/providers with MCP/GDPR dedup, `AuditTrailApiController`, Backoffice Audit Log viewer & CSV/JSON/PDF export, `AuditTrailCleanupJob`).
- [ ] **Tests & Migration:** Additive migration + security/RBAC/webhook tests.

### Phase 22: Enterprise B2B / Wholesale Suite
**Goal:** Match Shopify Plus B2B for true wholesale and hybrid B2C/B2B merchants.
**Reference:** [v19-enterprise-roadmap.md §6.3](v19-enterprise-roadmap.md#63-enterprise-b2b-suite)
- [ ] **Purchase Order B2B Restriction & Draft Order Terms:** Add an optional setting on `Purchase Order` (`RequireApprovedAccountTerms`) so hybrid B2C+B2B stores can show/allow PO **only** for logged-in `HasAccountTerms` customers while keeping the open default for testing/simple stores; carry `PaymentTermsDays` (`DueDate`) and `CreditLimit` checks into `DraftOrderService.ConvertToInvoiceAsync`.
- [ ] **Companies, Locations & Buyer Approvals:** Add `Company`, `CompanyLocation` (per-location addresses, terms, catalogs, tax certs), and `CompanyContact` (`Buyer` / `Approver` / `CompanyAdmin` with spend thresholds & approval holds) + consolidated Company Statements.
- [ ] **Hard Credit Limits, MOQ & Deposits:** Add `CreditEnforcementMode` (`WarnOnly` / `HoldForApproval` / `HardBlock`) with locking + overdue invoice checkout blocking; add `QuantityRule` (`MinOrderQuantity`, `MaxOrderQuantity`, `QuantityIncrement` / case packs); add `InvoicePaymentSchedule` for deposits & milestone payment schedules.
- [ ] **Live VAT Validation & B2B Storefront Tools:** Add checkout VAT/Tax ID input + cached live **EU VIES / UK HMRC** validation (`IVatValidationService`, storing audit proof & applying 0% reverse charge); add Login-to-See-Prices / Private Catalog gating and a Quick-Order SKU / CSV bulk-order widget.
- [ ] **Tests & Migration:** Additive migration + B2B checkout/credit/VIES tests.

### Phase 23: Advanced Warehouse Ops, Smart Routing, BYOB Bundles & Digital Keys
**Goal:** Deepen physical inventory operations, bundle flexibility, and digital product capabilities.
**Reference:** [v19-enterprise-roadmap.md §3.2 & §3.3](v19-enterprise-roadmap.md)
- [ ] **Extended Stock States & Cycle Counts:** Add `IncomingStock` and unavailable buckets (`SafetyStock`, `Damaged`, `QualityControl`, `Other`) + `InventoryCountSession` / `InventoryCountLine` cycle count reconciliation.
- [ ] **Multi-SKU In-Transit Transfers & Purchase Orders:** Keep existing `WarehouseService.TransferStock` backward-compatible while adding multi-SKU **In-Transit Stock Transfers** (partial receiving, tracking) and **Purchase Orders** (`Draft → Ordered → PartiallyReceived → Received`, incrementing `IncomingStock`, updating COGS, triggering FIFO backorder promotion, plus 1-click low-stock reorder suggestions).
- [ ] **Smart Order Routing:** Add configurable cart-wide `IOrderGroupingStrategy` modes: `"Minimize Split Shipments"` and `"Closest Location"` (warehouse lat/lng geo-proximity) alongside static priority.
- [ ] **Flexible Bundles & Digital Variants / License Keys:** Wire or redesign `ProductBundleComponent.IsOptional` / `PriceAdjustment` to support Build-Your-Own / shopper-variant-selection bundles; lift the hard block preventing **Digital Products** from having variants (`ProductService.cs`) and add **License Key / Serial Number pools**.
- [ ] **Tests & Migration:** Additive migration + inventory/routing/bundle/digital tests.

### Phase 24: EU Statutory Compliance, DDP Duties, Fraud Rules & Multi-Node Scale
**Goal:** Meet strict EU regulatory mandates, cross-border DDP, active fraud defense, and high-concurrency multi-node scale.
**Blueprints:** [rate-limiting-v2.md](rate-limiting-v2.md) & [v19-enterprise-roadmap.md §6.1 & §6.4](v19-enterprise-roadmap.md)
- [ ] **EU Omnibus, VAT OSS/IOSS & E-Invoicing:** Add automatic 30-day rolling lowest-price history (`ProductPriceHistory`) for EU Omnibus compliance; add VAT OSS/IOSS reporting & €150 consignment handling; add extensible e-invoicing export hooks (Peppol BIS 3.0 UBL / Factur-X).
- [ ] **Cross-Border Duties (DDP Landed Cost):** Add `CountryOfOrigin` on `ProductRoot`/`Product`, `Incoterms` (`DAP`/`DDP`) per Market, and pluggable `ILandedCostProvider` (Avalara Cross-Border / Zonos / table fallback) flowing into checkout totals, invoices, and customs labels.
- [ ] **Active Fraud Rules Engine:** Add `FraudRule`, `FraudBlocklistEntry`, `FraudAssessment`, and Backoffice **Fraud Review Queue** (Approve/Reject with capture/void/blocklist + dispute evidence tracking).
- [ ] **Flash-Sale & Multi-Node Scale:** Replace EF 5-retry `RowVersion` stock reservation in `InventoryService` with atomic conditional SQL (`UPDATE ... WHERE (Stock - ReservedStock) >= @qty`); allow sub-hour checkout hold TTLs (e.g., 10–15 min); implement [rate-limiting-v2.md](rate-limiting-v2.md) + optional Redis backends for `IRateLimiter`, `ICacheService`, Checkout Session, SignalR, and critical financial locks (`RefundAuthorizationService`).
- [ ] **Tests & Migration:** Additive migration + concurrency stress tests + compliance tests.

---

## Explicitly Out of Scope (Do Not Build in Merchello Core)

These are intentional omissions—integrate via webhooks, M2M APIs, or Umbraco add-ons instead:

- **Native Retail POS App & Card-Present Hardware** (integrate Square / Stripe Terminal / Lightspeed via M2M API & webhooks).
- **Email Broadcast / Newsletter Campaign SaaS** (deliverability, IP warm-up, A/B blasts belong to Klaviyo / Mailchimp / Brevo; own transactional/lifecycle emails + clean GDPR consent + segment CSV/ESP sync).
- **Proprietary App Store / Theme Store** (Umbraco already has NuGet & Umbraco Marketplace; invest in extension points, Block Grid starter kits, and M2M APIs).
- **Brokered Master Carrier Rate Accounts** (use EasyPost / Shipmondo / ShipEngine APIs for labels & rates).
- **Standalone Loyalty Points & Affiliate SaaS Engines** (Store Credit + Gift Cards + Referral Discount Codes cover ~80% of real use cases at ~10% of complexity).
- **Real-Time Visitor Globe Map ("Live View") & Drag-and-Drop SQL Report Builder** (standard financial/tax/SKU/inventory/attribution reports + CSV/BI export + `Umbraco Engage` cover real needs).
