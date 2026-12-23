---
description: Upgrade Merchello from v1.x, 2.x, or 3.x to 2.x (Umbraco 17 LTS), 3.x (Umbraco 18), or 4.x (Umbraco 19 / .NET 11), including automated Upgrade Assistant, pre-flight CLI scanner, breaking changes, and security hardening.
---

# Upgrading Merchello (v1.x / 2.x / 3.x to 2.x / 3.x / 4.x)

Merchello uses **sequential major versions** — one dedicated release line per Umbraco CMS major version — with all **11** NuGet packages (`Umbraco.Community.Merchello`, `.Core`, `.Core.Sqlite`, `.Core.SqlServer`, `.AI`, `.Automate`, `.Search`, `.uSync`, `.Deploy`, `.Testing`, `.StarterSite`) published in lockstep:

| Merchello Line | Branch | Umbraco CMS | `Umbraco.AI.Core` *(optional)* | `Umbraco.Automate.Core` *(optional)* | Target |
| --- | --- | --- | --- | --- | --- |
| **`2.x`** | `v17/main` *(tracked by `main`)* | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `[17.6.0, 18.0.0)` | `net10.0` |
| **`3.x`** | `v18/main` | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `[18.6.0, 19.0.0)` | `net10.0` |
| **`4.x`** | `v19/main` | `[19.0.0, 20.0.0)` (Umbraco 19) | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` | `net11.0` |

!!! info "Why separate `2.x` (Umbraco 17), `3.x` (Umbraco 18), and `4.x` (Umbraco 19) packages?"
    Each Umbraco major release introduced binary- or platform-level breaking changes: Umbraco 18 renamed `IEfCoreScope<T>` → `IEFCoreScope<T>`, replaced Swashbuckle with `Microsoft.AspNetCore.OpenApi`, expanded `IPublishedElement`, and renamed `ContentFinderByUrlNew` → `ContentFinderByUrl`; Umbraco 19 targets `.NET 11` (`net11.0`), switches Backoffice auth to `httpOnly` cookies, splits single/multi property editor UIs, and updates `BlockEditorConverter.ConvertToElement`. Dedicated major lines let NuGet resolve the exact compatible build automatically while maintaining **100% EF Core migration parity** across `2.x`, `3.x`, and `4.x`.

## Automated v1 → v2 Upgrade Tools

### 1. Pre-Flight CLI Scanner *(Run Before `dotnet build`)*

Run [scripts/upgrade-v1-to-v2.ps1](https://github.com/YodasMyDad/Merchello/blob/main/scripts/upgrade-v1-to-v2.ps1) before building to catch compile-time and source-file issues:

```powershell
# Audit repository (add -Json for CI output)
.\scripts\upgrade-v1-to-v2.ps1 -Path C:\Projects\MyStore

# Optional: apply safe local source fixes (bumps Merchello 1.x refs and adds --color-*-rgb vars)
.\scripts\upgrade-v1-to-v2.ps1 -Path C:\Projects\MyStore -ApplyFixes -TargetVersion <2.x-version>
```

Checks `.csproj`/`Directory.Packages.props` (Umbraco `>= 17.4.0`, Merchello `1.x` refs, 9 removed transitive packages), C# APIs (`GetDownloadLinkExpiryDays()`, `WorldPayValue.Amount`, `QuotedShippingCost`, `IPresenceTrackingService`, `SectionAccessContent`, duplicate `AddMerchello()`, custom `IOrderGroupingStrategy` notifications, updated interfaces), Razor/JS checkout/email overrides, and `appsettings*.json` hygiene.

### 2. Interactive Backoffice Upgrade Assistant *(Runs Automatically on First 2.x Boot)*

On first boot, `RunMerchMigration` detects `v1.x` schemas (`Initial` / `AddAutoDiscountConfigToProductFeed` with no v2 migrations applied), records upgrade state, and **auto-pauses `UnpaidInvoiceExpirationJob`** to protect legacy unpaid checkout invoices. Opening **Merchello** as an Administrator launches the 4-step **Upgrade Assistant** (re-openable anytime from **Overview** or **Health Checks** via `v1-upgrade-readiness`):

| Step | Checks | 1-Click Actions / Guidance |
| --- | --- | --- |
| **1. Permissions & Mode** | Non-Admin groups missing `Merchello.Section`; preserved Store Mode (`Advanced` vs `Simple`) | Grant `Merchello.Section` + granular permission preset (`Full Access`, `Store Manager`, `Catalog Editor`, `Order Fulfilment`, `Read-Only`). |
| **2. Settings, Secrets & Invoices** | v1 merchant `appsettings.json` keys; plaintext provider/webhook/FTP/UCP secrets; legacy unpaid invoices | **Import to Backoffice Settings**, **Encrypt All Secrets Now** (`dp::v1::`), **Protect Legacy Invoices & Resume Job** (or **Allow Auto-Expiration & Resume**). |
| **3. Security & Providers** | `DownloadTokenSecret` (digital products); WorldPay `webhookSecret`; Stripe/Mollie test-mode keys; Braintree currencies; Supplier Direct SFTP `HostFingerprint`; webhook SSRF/redirects/`FormUrlEncoded`; Data Protection persistence | **Generate 64-Char Secret**, inline **Save WorldPay Secret**, live SSH.NET **Fetch & Pin Fingerprint**, direct edit links. |
| **4. Views, Extensions & Finish** | `~/Views/Checkout/*`, custom `IPaymentProvider`/JS adapters, `~/Views/Emails/*`, custom `IOrderGroupingStrategy` | Exact `file:line` findings + copyable `<merchello-checkout>` / `window.MerchelloPaymentAdapters` snippets. |

## Quick Triage: What Affects Your Upgrade?

| Your Setup | What Affects You | Action Needed |
| --- | --- | --- |
| **Standard store** (default views, no custom C# providers) | Automatic EF Core migrations (42 total dual-provider parity migrations; 40 added post-v1.x); existing stores stay in Advanced Mode | Back up DB, update NuGet packages, boot app ([Step-by-Step Checklist](#step-by-step-upgrade-checklist-v10x-v200)). |
| **Non-Admin editors, managers, or API users** | Dedicated `SectionAccessMerchello` policy (was `SectionAccessContent`) | Grant **Merchello** section under **Users → User Groups** ([§1](#1-backoffice-signalr-authorization-policy)). |
| **Custom `~/Views/Checkout/*` or payment adapters** | Checkout rewritten from Alpine.js to self-hosted Light-DOM Lit | Update overridden views/RGB CSS vars and `window.MerchelloPaymentAdapters` ([§2](#2-checkout-frontend-rewrite-alpinejs-removed-light-dom-lit)). |
| **Digital products, SFTP, WorldPay/Braintree, multi-node** | Fail-closed security defaults & Data Protection encryption | Set `DownloadTokenSecret` (≥32 chars), SFTP `HostFingerprint`, WorldPay `webhookSecret`, persistent Data Protection keys ([§3](#3-fail-closed-security-operational-hardening)). |
| **Upgrading within `2.x`, `3.x`, or `4.x`** | **Zero breaking changes** across minor releases within each line | Back up DB, update packages, boot app; `RunMerchMigration` & `EnsureMerchelloPermissionsHandler` run idempotently. |
| **Upgrading Umbraco 17 (`2.x`) → Umbraco 18 (`3.x`)** | Umbraco 18 binary-breaking APIs (`IEFCoreScope<T>`, native OpenAPI, `ContentFinderByUrl`) | Update NuGet packages to `3.x` and custom C#/TS code ([Umbraco 17 → 18](#upgrading-from-umbraco-17-v2x-to-umbraco-18-v3x)). |
| **Upgrading to Umbraco 19 (`4.x` / `.NET 11`)** | Direct upgrades from `v1.x`, `2.x`, or `3.x` (one-way DB upgrade), `.NET 11` runtime, cookie-based backoffice auth, split property editors, `uSync/v19/` | Follow [Upgrading to Umbraco 19 (`v4.x`)](#upgrading-to-umbraco-19-v4x) below. |

---

## Step-by-Step Upgrade Checklist (`v1.0.x` → `v2.0.0`)

1. **Back up your Umbraco database** (SQLite or SQL Server).
2. **Verify Umbraco CMS `>= 17.4.0`** (`17.9+` recommended for `Umbraco.AI`).
3. **Update NuGet packages** to the latest `2.x` line (or `3.*` for Umbraco 18 — always pin `--version` so Umbraco 17/18 sites do not pull `4.x` / `net11.0`):
   ```bash
   # Umbraco 17 LTS (.NET 10) — replace 2.* with 3.* for Umbraco 18
   dotnet add package Umbraco.Community.Merchello --version 2.*
   # Optional companions (install matching 2.* or 3.* release):
   dotnet add package Umbraco.Community.Merchello.AI --version 2.*
   dotnet add package Umbraco.Community.Merchello.Automate --version 2.*
   dotnet add package Umbraco.Community.Merchello.Search --version 2.*
   dotnet add package Umbraco.Community.Merchello.uSync --version 2.*
   dotnet add package Umbraco.Community.Merchello.Deploy --version 2.*
   dotnet add package Umbraco.Community.Merchello.Testing --version 2.*  # Test project only
   ```
4. **Check 9 removed transitive packages:** `Umbraco.Community.Merchello.Core` no longer pulls `Microsoft.AspNetCore.Authentication.{Facebook,Google,MicrosoftAccount}`, `Microsoft.AspNetCore.Components.Web`, `Microsoft.AspNetCore.Diagnostics.EntityFrameworkCore`, `Microsoft.Extensions.Caching.{Hybrid,StackExchangeRedis}`, `Microsoft.Extensions.Localization`, or `Microsoft.Extensions.Http` transitively. Add direct `<PackageReference>`s if your host site uses them.
5. **Verify required security config before first boot:**
   - **Digital products:** `Merchello:DownloadTokenSecret` ≥ 32 chars (fails closed).
   - **Supplier Direct SFTP:** pin `HostFingerprint` (SHA-256/MD5) unless opting into `AllowUntrustedHostKey = true`.
   - **WorldPay / Braintree:** set WorldPay `webhookSecret`; map Braintree Merchant Account IDs per non-default currency.
   - **Unpaid checkout invoices:** `UnpaidInvoiceExpirationJob` (`UnpaidInvoiceExpirationHours = 24`; `0` disables) auto-pauses on v1→v2 detection until confirmed in Step 2 of the Upgrade Assistant.
   - **Containers / multi-node:** persist and share ASP.NET Core Data Protection keys (protects provider secrets, webhook credentials, FTP passwords, UCP signing keys, confirmation cookies).
6. **Boot the application:** `RunMerchMigration` automatically applies all pending EF Core migrations across **42** dual-provider parity migrations (SQLite & SQL Server) covering schema hardening, Store Mode, UCP sessions/idempotency, unified defaults, DataSync, multi-channel feeds, tax exemptions/capture/inventory ledger, customer privacy/GDPR, MCP server, Multi-Store, Markets/Price Lists/Localization, Subscriptions/Selling Plans, Bundles/Search, Gift Cards, Draft Orders, Custom Statuses, Document Templates, Reviews, Returns/RMA, Catalog Ops/Backorders, Smart Collections, Order Ops/Checkout Notes, Product SEO Redirects/History, Click & Collect Local Pickup, Order Attribution, Waitlist, M2M API Keys, Webhook Circuit Breakers, and Compliance Audit Trail. `EnsureMerchelloPermissionsHandler` automatically backfills all **20** granular `Merchello.*` verbs onto existing `Merchello.Section` groups (`Merchello.GranularPermissionsSeeded.v1` + `Merchello.GranularPermissionsSeeded.v2`, adding `Merchello.Reviews.Read` and `Merchello.Reviews.Write`).
7. **Complete the 4-step Backoffice Upgrade Assistant** as an Administrator.
8. **Review custom C# code & regenerated OpenAPI clients** against §1–§6 below (or run `.\scripts\upgrade-v1-to-v2.ps1`).

---

## Breaking Changes (`v1.0.1` → `v2.0.0`)

### 1. Backoffice & SignalR Authorization Policy

All backoffice controllers (`MerchelloApiControllerBase`) and `MerchelloPresenceHub` now enforce `MerchelloAuthorizationPolicies.SectionAccessMerchello` (`"Merchello.Section"`) instead of `AuthorizationPolicies.SectionAccessContent`.

- **Action required:** Under **Users → User Groups**, grant **Merchello** section access to any non-Administrator group accessing `/umbraco/api/v1/*` or editing presence (returns **`403 Forbidden`** otherwise). Built-in `Administrators` (`admin`) receives `Merchello.Section` automatically via `EnsureAdminSectionAccessHandler`.

### 2. Checkout Frontend Rewrite (Alpine.js Removed → Light-DOM Lit)

Single-page checkout was rewritten from Alpine.js + CDN import maps to self-hosted **Light-DOM Lit + TypeScript + DOMPurify** (zero CDN). Default views upgrade automatically. If you overrode `~/Views/Checkout/*` or wrote custom adapters:

- `_Layout.cshtml` loads `/App_Plugins/Merchello/js/checkout/checkout-app.js?v=@assetVersion` and `/App_Plugins/Merchello/css/checkout.css?v=@assetVersion` (Alpine.js, `index.js`, `payment.js`, `single-page-analytics.js` removed).
- `SinglePage.cshtml` embeds `#checkout-initial-data` JSON + `<merchello-checkout data-script-id="checkout-initial-data">` (slots: `data-checkout-slot="before-contact | after-delivery | after-shipping | after-payment | summary-footer"`). `Return.cshtml` uses `<merchello-payment-return>`, `ResetPassword.cshtml` uses `<merchello-password-reset>`.
- **Deleted partials:** `_AddressForm.cshtml`, `_ExpressCheckout.cshtml`. **Changed:** `_OrderSummary.cshtml` renders confirmation-only (`ViewData["Confirmation"] as OrderConfirmationDto`).
- **CSS variables:** Tailwind tokens require space-separated RGB triplets (`--color-primary-rgb`, `--color-accent-rgb`, `--color-error-rgb`) in `:root`.
- **View resolution:** Controllers resolve logical names (`"Checkout/SinglePage"`, etc.), so `~/Views/Checkout/` files auto-override embedded RCL views — delete stale overrides. `OrderTermsHtmlExtensions.RenderOrderTermsText` emits `data-terms-key="{key}"`.
- **Adapters & JS globals:** 22 legacy JS files (`index.js`, `payment.js`, `single-page-analytics.js`, `adapters/adapter-interface.js`, `stores/*`, `components/*`, `services/*`, `utils/*`) were removed; the **11** compiled IIFE adapter URLs (`adapters/{stripe,braintree,paypal,worldpay,shoppay,opayo}-*.js`) plus `analytics.js`, `confirmation.js`, and `post-purchase.js` stay at stable paths. Register custom adapters via `window.MerchelloPaymentAdapters` / `window.MerchelloExpressAdapters` (or `window.MerchelloCheckout.registerAdapter` / `registerExpressAdapter`). `window.MerchelloSinglePageAnalytics` was removed (`window.MerchelloCheckout.on(...)`); `window.MerchelloPayment` removed legacy orchestration helpers and `safeRedirect(url, options)` now takes `{ fallback?, allowExternal? }`. See [Checkout Asset Pipeline](../advanced/checkout-asset-pipeline.md).

### 3. Fail-Closed Security & Operational Hardening

- **Digital downloads:** `Merchello:DownloadTokenSecret` must be **≥ 32 characters** (`DownloadLinkFactory` throws `InvalidOperationException` otherwise).
- **Supplier Direct SFTP:** Empty `HostFingerprint` rejects connections unless `AllowUntrustedHostKey = true`.
- **Confirmation cookie & post-purchase:** `Merchello.ConfirmationToken` is Data Protection-signed and time-bound; `POST /api/merchello/checkout/post-purchase/{invoiceId}/add` requires authenticated member invoice ownership (`403` otherwise).
- **WorldPay & Braintree:** WorldPay webhooks fail closed without `webhookSecret`, failed or unavailable 3DS fails the payment, a missing currency fails the payment; Braintree rejects unmapped non-default currencies (`unsupported_currency`).
- **Secrets encryption & test-mode guard:** Provider credentials, webhook `Secret`/`AuthHeaderValue`/`Headers`, Supplier Direct FTP passwords, and UCP signing keys encrypt at rest via Data Protection (`dp::v1::`, legacy plaintext read transparently); GET APIs mask secrets as `"********"` (webhook `secret` shown once). `PaymentProviderManager` blocks saving mismatched live/test key prefixes against `IsTestMode` for **5 providers**: Stripe (`sk_live_`/`rk_live_`/`pk_live_` vs `*_test_`), Mollie (`live_` vs `test_`), Nets Easy (`live-*-key-` vs `test-*-key-`), Revolut (`sk_sandbox_` vs live `sk_`), and Amazon Pay (`LIVE-` vs `SANDBOX-`).
- **Outbound SSRF & redirects:** `Webhooks`, `UcpWebhooks`, `UcpAgentProfile`, and `ProductSyncService` set `AllowAutoRedirect = false` and block loopback, `.local`/`.internal`, and private/reserved IPs at connect time.
- **Email template precedence & isolation:** `/Views/Emails/{0}.cshtml` precedes `/App_Plugins/Merchello/Views/Emails/{0}.cshtml`; templates must stay inside `TemplateViewLocations` (`.cshtml`, no `..`) and render in an isolated `DefaultHttpContext`.
- **UCP (`v2026-08-25`):** Enforces agent ownership, 10m `Request-Id` replay protection, transactional signing + `Idempotency-Key` on `/api/v1/carts*`, strict origin/path matching on `Ucp:AllowedAgents`, remote-IP `"ucp"` rate limiting (`120/min`), and `Development`-only `/.well-known/ucp-test-agent/{agentId}`.
- **Single-owner Store Settings & rate limits:** Merchant settings live in `MerchelloStore` with unified defaults (`DisplayPricesIncTax = false`, `ShowStockLevels = false`, `LowStockThreshold = 5`, `OrderTerms.ShowCheckbox/CheckboxRequired = false`, `Ucp.Capabilities.Cart = false`, empty `StoreName`/`StoreAddress`); configured `appsettings.json` arrays replace defaults cleanly; `429` limits apply to sign-in, password reset, discount codes (was `400`), cart recovery, and upsell event batches (max 50).

### 4. Store Mode (`Simple` vs `Advanced`)

Fresh installs default to **Simple Mode** (+ 5-step Setup Wizard). Existing v1.x stores with products, warehouses, or suppliers stay in **`StoreMode.Advanced`** (`SetupCompleted = true`) automatically so **Warehouses**, **Suppliers**, and **Fulfilment Providers** stay visible. Switch anytime under **Merchello → Store Settings** ([Store Settings](../store-configuration/store-settings.md)).

### 5. OpenAPI Operation IDs & HTTP API Refinements

- `CustomOperationHandler` delegates to `UmbracoOperationId()` — regenerate OpenAPI clients.
- `ReportingApiController` returns `400` on invalid date ranges or ranges > 730 days; backoffice pagination clamps `pageSize` ≤ `200` (`page >= 1`); `OrdersApiController.CancelInvoice` and `UpsellsApiController` return `404` (was `400`); `PaymentWebhookController` / `FulfilmentWebhookController` return `500` on recording failure and strip `X-Merchello-Skip-Validation`; `PaymentsApiController.GetPaymentStatus` returns `BalanceStatus = "Cancelled" | "Refunded"`; `WebhookDispatcher` signs `FormUrlEncoded` over serialized form body and caps stored responses at 10,000 bytes.

### 6. C# Public API, Interfaces & Behavioral Changes

- **Changed member/record types:** `ProductRootDigitalExtensions.GetDownloadLinkExpiryDays()` → `int?` (was `int`); `WorldPayValue.Amount` → `long` (was `int`); `QuotedShippingCost` added optional parameters (`SelectionKey`, `BasketFingerprint`, `RatesIncludeTax`); `IPresenceTrackingService` updated (`RegisterConnection`, bool `Join`/`Leave`, `StalePresenceEntry` on `RemoveStale`); async/typed `ActionResult` signatures on `ReportingApiController`, `SettingsApiController.GetSettings`, `DiscountsApiController.GenerateCode`, `WellKnownController.GetOAuthMetadata`.
- **Modified interfaces (custom implementers/mocks):** `IShippingCostResolver.GetTotalShippingCost` & `IShippingOptionEligibilityService.GetEligibleOptions` added `string? postalCode = null`; `ICheckoutDtoMapper.MapOrderGroupsToDto` added `Dictionary<Guid, DateTime>? selectedDeliveryDates = null` + `MapAddressToDto(Address?)`; methods added to `IStatementService`, `IAbandonedCheckoutService`, `ISegmentCriteriaEvaluator`, `IDigitalProductService`, `IDiscountEngine`, `IDiscountRuleNameResolver`, `IDiscountService`, `IFulfilmentSubmissionService`, `IInventoryService`, `IProductSyncService`, `IProductFilterService`, `IMerchelloStoreSettingsService`, `ICurrencyService`, `IPostPurchaseUpsellService`, `IUpsellAnalyticsService`, `IUpsellEngine`, `ICheckoutPaymentsOrchestrationService` *(additions on `IPaymentProvider`, `ICheckoutMemberService`, `ICurrencyConversionService`, `IInvoiceService` provide default interface methods)*.
- **Concrete constructors changed:** `DefaultOrderGroupingStrategy`, `CheckoutService`, `CheckoutPaymentsOrchestrationService`, `CheckoutDtoMapper`, `ShipmentService`, `DigitalProductPaymentHandler`, `MerchelloCheckoutController`, `PostPurchaseUpsellController`, `PaymentLinksApiController`.
- **Notifications & registration:** `OrderGroupingModifyingNotification` / `OrderGroupingNotification` now publish centrally in `ShippingService` / `CheckoutService` (remove duplicate calls in custom `IOrderGroupingStrategy`); duplicate `AddMerchello()` calls are no-ops (pass all `pluginAssemblies` on the first call).
- **Behavioral updates:** `CheckoutSession.ShippingSameAsBilling` defaults `true`; confirmation views lock `ExchangeRate = 1m`; shipping quotes expire after 30m or selection/fingerprint change; `Warehouse.CanServeRegion` enforces `State > Country > Wildcard` with excludes beating includes; `ShipBobFulfilmentProvider` sends allowlisted order tags only (`WarehouseId`, `WarehouseName`, `GiftMessage`, `CustomerNotes`, `PurchaseOrderNumber`, `Priority`) in store currency.
- **Major dependency bumps:** `HtmlSanitizer` `11.x`, `Stripe.net` `53.2.x`, `FluentFTP` `55.x`, `SSH.NET` `2026.x`, `Microsoft.EntityFrameworkCore.*` `10.0.16`.

---

## Upgrading from Umbraco 17 (`v2.x`) to Umbraco 18 (`v3.x`)

1. Upgrade `Umbraco.Cms*` (and optional `uSync` / `Umbraco.AI` / `Umbraco.Automate`) to `18.x`.
2. Upgrade all Merchello packages from `2.x` to matching **`3.x`** releases (`dotnet add package Umbraco.Community.Merchello --version 3.*`, plus `--version 3.*` on any installed `.AI`, `.Automate`, `.Search`, `.uSync`, `.Deploy`, or `.Testing` companion packages).
3. **Database compatibility:** The EF Core schema and all 42 dual-provider migration IDs are identical between `2.x` and `3.x` — zero destructive data migration required.
4. **Umbraco 18 API changes for custom C#/TS code:**
   - Replace `IEfCoreScope<MerchelloDbContext>` with **`IEFCoreScope<MerchelloDbContext>`**.
   - Migrate any host `SwaggerGenOptions` to native `Microsoft.AspNetCore.OpenApi` (`OpenApiOptions`); `3.x` removes `CustomOperationHandler` and `MerchelloOperationSecurityFilter` ([OpenAPI Docs](../api/openapi-swagger.md)).
   - Replace removed `PublishedElement` with `MerchelloPublishedElement` / `MerchelloVariantPublishedProperty` (and implement Umbraco 18's 11 new `IPublishedElement` members if implementing directly).
   - Rename `ContentFinderByUrlNew` → **`ContentFinderByUrl`**.
   - Upgrade `@umbraco-cms/backoffice` to `^18.3.2` and include `totalBefore` / `totalAfter` on custom `UmbTargetPagedModel` tree data sources.

---

## Upgrading to Umbraco 19 (`v4.x`)

Merchello **`4.x`** targets **Umbraco 19 (`[19.0.0, 20.0.0)`)** and **`.NET 11` (`net11.0`)** with **100% EF Core migration parity** with `2.x` and `3.x`. You can upgrade directly from **`v1.x` → `4.x`**, **`2.x` → `4.x`**, or **`3.x` → `4.x`** (Umbraco 19 upgrades directly from Umbraco `16.4+`; coming from `v1.x` still launches the 4-step Backoffice Upgrade Assistant automatically on first boot).

!!! danger "Back up your database first — this upgrade is one-way"
    Umbraco 17 and 18 cannot open a database once Umbraco 19's migrations start. Always take a full database backup before upgrading.

### Upgrade Checklist

1. **Install `.NET 11` (`11.0.1+`)** SDK and hosting runtime, and retarget your web and class library projects to `<TargetFramework>net11.0</TargetFramework>`.
2. **Pre-upgrade cleanup (from Umbraco 17):** Empty the Umbraco **Media Recycle Bin** before starting the Umbraco 19 upgrade.
3. **Database timeout & SQL Server minimum:**
   - Set an explicit `Command Timeout=60` in your SQL Server connection string or configure `Umbraco:CMS:Global:DatabaseCommandTimeout` (Umbraco 19 no longer copies connect-timeout keywords to command timeout, falling back to 30 seconds).
   - Matching Umbraco 19 and EF Core 11 defaults (compatibility level `160`), **SQL Server 2022** is the recommended minimum SQL Server version for `4.x`.
4. **Keep `AllowEditInvariantFromNonDefault` through the first Umbraco 19 boot:** If your `appsettings.json` sets `Umbraco:CMS:Content:AllowEditInvariantFromNonDefault`, leave it in place for the **first** boot on Umbraco 19 so Umbraco's migration grants the new **Allow editing shared content** permission to the right user groups — then remove the obsolete key afterwards (along with removed `SanitizeTinyMce` / `MacroErrors` keys if present).
5. **Re-check hand-edited Base64 secrets:** `.NET 11` rejects non-canonical Base64 padding; verify manually edited keys such as `Umbraco:CMS:Imaging:HMACSecretKey`.
6. **Upgrade NuGet packages to `4.x` and Umbraco `19.x`:**
   ```bash
   dotnet add package Umbraco.Cms --version 19.*
   dotnet add package Umbraco.Community.Merchello --version 4.*
   # Optional companions (install matching 19.* and 4.* versions):
   dotnet add package Umbraco.AI --version 19.*
   dotnet add package Umbraco.Community.Merchello.AI --version 4.*
   dotnet add package Umbraco.Automate --version 19.*
   dotnet add package Umbraco.Community.Merchello.Automate --version 4.*
   dotnet add package Umbraco.Community.Merchello.Search --version 4.*
   dotnet add package uSync --version 19.*
   dotnet add package Umbraco.Community.Merchello.uSync --version 4.*
   dotnet add package Umbraco.Community.Merchello.Deploy --version 4.*
   dotnet add package Umbraco.Community.Merchello.Testing --version 4.*  # Test project only
   ```
7. **Boot, rebuild search indexes, and re-export uSync:**
   - Boot the upgraded site and verify Umbraco 19 + Merchello EF Core migrations complete cleanly.
   - Open **Settings → Search** and rebuild search indexes.
   - **uSync / Deploy artifacts:** Do **not** import pre-upgrade `uSync/v17/` or `uSync/v18/` Data Type files on Umbraco 19 (they revert Umbraco 19's split single/multi Data Types). uSync 19 does not auto-import `uSync/v18/`; run a fresh **Export** into **`uSync/v19/`** from the top-level **Synchronisation** section after upgrading. `Merchello.uSync`'s default folder moves to **`uSync/v19/Merchello`**.

### Breaking Changes for Host Sites & Extension Authors

- **Cookie-based Backoffice authentication (Umbraco 19):**
  - **C# authorization policies:** Add `Constants.Security.BackOfficeAuthenticationType` alongside `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme` on custom backoffice policies so both browser cookie sessions and OpenAPI/Management API bearer tokens work. Keep `[ApiController]` on controllers.
  - **Frontend / TypeScript extensions:** Stop calling `authContext.getLatestToken()` / `token()` (deprecated in Umbraco 19) and remove SignalR `accessTokenFactory`. Send requests with `credentials: "include"` and check `authContext.isAuthorized` instead.
  - **CSRF / SameSite invariant:** Umbraco 19's cookie auth does not use an antiforgery token; never weaken `Umbraco:CMS:Security:AuthCookieSameSite` and never mutate state in a backoffice `GET` action.
- **`BlockEditorConverter.ConvertToElement`:** Updated to the 5-argument overload (`owningPropertyCulture: null`) in Umbraco 19.
- **Property editor UI splits & config shapes:** Single-select editors moved to dedicated UI aliases (`Umb.PropertyEditorUi.Dropdown.Single`, `Umb.PropertyEditorUi.MediaPicker.Single`), and numeric/picker bounds moved to `validationRange` / `validationLimit`.
- **Umbraco.AI 19 & Umbraco Automate 19:**
  - On **Umbraco.AI 19**, opt `Merchello Commerce` (`MerchelloKnowledgeSet`) into each Agent or Prompt that should include Merchello store guidance.
  - On **Umbraco Automate 19**, a picker's `min` count is no longer enforced as "required" by the editor alone — keep server-side validation for required action parameters.
- **`.NET 11` Runtime Async:** Like Umbraco 19 itself, Merchello `4.x` assemblies are compiled with `.NET 11` runtime async enabled (`runtime-async=on`). Host projects do **not** need to opt in. Stack traces passing through Merchello async methods omit synthetic `MoveNext` frames; keep your `.NET 11` runtime updated with servicing releases.
- **Known `4.x` platform-parity limitations:** Reusable Umbraco 19 **Library** blocks embedded inside product rich text degrade silently on the storefront in initial `4.x` releases, and Umbraco 19 Core Segments on Element Types are planned for a follow-up `4.x` release.

## Next Steps

- [Installation](./installation.md) | [Configuration Reference](./configuration-reference.md)
- [Store Settings](../store-configuration/store-settings.md) | [Umbraco.AI Integration](../ai/umbraco-ai.md)
