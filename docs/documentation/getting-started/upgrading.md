---
description: Upgrade Merchello from v1.x to v2.x (Umbraco 17 LTS) or v3.x (Umbraco 18), including quick triage table, step-by-step checklist, breaking changes, and security hardening notes.
---

# Upgrading Merchello (v1.x to v2 / v3)

Starting after `v1.0.1`, Merchello uses **sequential major versions**, with one dedicated major release line per Umbraco CMS major version:

| Merchello Version | Branch | Umbraco CMS | `Umbraco.AI.Core` (optional) | Target Framework |
| --- | --- | --- | --- | --- |
| **`2.x.x`** | `v17/main` *(tracked by `main`)* | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `net10.0` |
| **`3.x.x`** | `v18/main` | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `net10.0` |
| **`4.x.x`** *(future)* | `v19/main` | Umbraco 19 | Matching `19.x` | Upcoming |

## Automated v1 → v2 Upgrade Assistant & Pre-Flight Scanner

Merchello ships two built-in upgrade tools so moving from `v1.x` to `v2.x` does not require manually hunting through every breaking change below:

### 1. Pre-Flight CLI Scanner *(Run Before `dotnet build`)*

Run [scripts/upgrade-v1-to-v2.ps1](https://github.com/YodasMyDad/Merchello/blob/main/scripts/upgrade-v1-to-v2.ps1) against your project folder **before** building to catch compile-time and source-file breaking changes that cannot be inspected at runtime:

```powershell
# Audit your repository (add -Json for CI/automation output)
.\scripts\upgrade-v1-to-v2.ps1 -Path C:\Projects\MyStore

# Optional: apply safe local source fixes (bumps Merchello 1.x PackageReferences
# and adds missing --color-*-rgb CSS custom properties in Views/Checkout/_Layout.cshtml)
.\scripts\upgrade-v1-to-v2.ps1 -Path C:\Projects\MyStore -ApplyFixes -TargetVersion 2.4.0
```

It inspects:
- **`.csproj` / `Directory.Packages.props`:** verifies Umbraco CMS `>= 17.4.0` (or flags Umbraco 18 → use Merchello `3.x`), flags Merchello `1.x` references, and checks whether your code uses any of the 9 removed transitive NuGet packages without direct `<PackageReference>` entries.
- **C# public APIs:** flags `GetDownloadLinkExpiryDays()` (`int?`), `WorldPayValue.Amount` (`long`), `QuotedShippingCost`, `IPresenceTrackingService`, `SectionAccessContent`, duplicate `AddMerchello()` calls, custom `IOrderGroupingStrategy` notification publishing, and custom implementers/mocks of updated interfaces.
- **Custom Razor views & scripts:** flags deleted `~/Views/Checkout/` partials (`_AddressForm.cshtml`, `_ExpressCheckout.cshtml`), Alpine.js directives, removed checkout JS modules/globals, missing `--color-*-rgb` variables, and `~/Views/Emails/` request-context usage.
- **`appsettings*.json`:** detects lingering v1 merchant keys, short `DownloadTokenSecret` values, and non-Development `InstallSeedData`.

### 2. Interactive Backoffice Upgrade Assistant *(Runs Automatically on First v2 Boot)*

When you boot your upgraded app for the first time:
1. Before running migrations, `RunMerchMigration` inspects Merchello's applied EF Core migrations (`GetAppliedMigrationsAsync()`).
2. When a `v1.x` schema is detected (`Initial` / `AddAutoDiscountConfigToProductFeed` with no v2 migrations yet), Merchello records the upgrade state in Umbraco's key-value store and **automatically pauses `UnpaidInvoiceExpirationJob`** so legacy unpaid checkout invoices are protected until you choose how to handle them.
3. The first time an Administrator opens the **Merchello** section, the **4-step Upgrade Assistant** opens automatically (and can be deferred to a dashboard banner or re-opened anytime from **Merchello → Overview** or **Merchello → Health Checks** via `v1-upgrade-readiness`):

| Step | What It Checks | Built-In 1-Click Actions / Guidance |
| --- | --- | --- |
| **1. Permissions & Mode** | Non-Admin Umbraco User Groups missing `Merchello.Section`; preserved Store Mode (`Advanced` vs `Simple`) | Select user groups, choose a granular permission preset (`Full Access`, `Store Manager`, `Catalog Editor`, `Order Fulfilment`, `Read-Only`), and click **Grant Access** (Admin-only). |
| **2. Settings, Secrets & Invoices** | v1 merchant keys in `appsettings.json`; plaintext provider/webhook/FTP/UCP secrets; legacy unpaid checkout invoices | **Import to Backoffice Settings** (+ copyable list of removable keys), **Encrypt All Secrets Now** (`dp::v1::`), and **Protect Legacy Invoices & Resume Job** (or **Allow Auto-Expiration & Resume**). |
| **3. Security & Providers** | `DownloadTokenSecret` (when digital products exist); WorldPay `webhookSecret`; Stripe/Mollie test-mode key consistency; Braintree multi-currency mapping; Supplier Direct SFTP `HostFingerprint`; outbound webhook SSRF/redirects/`FormUrlEncoded`; Data Protection key persistence | **Generate Secure 64-Char Secret** (+ `dotnet user-secrets` / env var snippets), inline **Save WorldPay Secret**, live SSH.NET **Fetch Fingerprint** probe + **Pin Fingerprint** per SFTP supplier, and direct edit links for flagged webhooks/providers. |
| **4. Views, Extensions & Finish** | `~/Views/Checkout/*` overrides; custom `IPaymentProvider` / JS adapters; `~/Views/Emails/*`; custom `IOrderGroupingStrategy` | Shows green pass automatically if using built-in views, or exact `file:line` findings with copyable v2 `<merchello-checkout>` / `window.MerchelloPaymentAdapters` snippets, then marks the upgrade complete. |

## Quick Triage: What Affects Your Upgrade?

Not every breaking change applies to every site. Find your setup below to jump straight to what requires action:

| Your Setup | What Affects You | Action Needed |
| --- | --- | --- |
| **Standard store** (default checkout views, no custom C# providers) | 5 automatic EF Core migrations; existing stores stay in Advanced Mode | Back up DB, update NuGet packages, boot app ([Step-by-Step Checklist](#step-by-step-upgrade-checklist-v10x-v200)). |
| **Non-Admin editors, store managers, or Management API users** | Dedicated `SectionAccessMerchello` policy (previously `SectionAccessContent`) | Grant **Merchello** section under **Settings > User Groups** ([§1](#1-backoffice-signalr-authorization-policy)). |
| **Custom `~/Views/Checkout/*` views or custom payment adapters** | Checkout rewritten from Alpine.js to self-hosted Light-DOM Lit | Update overridden views/RGB CSS vars and register adapters on `window.MerchelloPaymentAdapters` ([§2](#2-checkout-frontend-rewrite-alpinejs-removed-light-dom-lit)). |
| **Digital products, SFTP suppliers, WorldPay/Braintree, or multi-node hosting** | Fail-closed security defaults & Data Protection encryption | Set `DownloadTokenSecret` (≥32 chars), SFTP `HostFingerprint`, WorldPay `webhookSecret`, and persistent Data Protection keys ([§3](#3-fail-closed-security-operational-hardening)). |
| **Upgrading Umbraco 17 (`v2.x`) → Umbraco 18 (`v3.x`)** | Umbraco 18 binary-breaking APIs (`IEFCoreScope<T>`, native OpenAPI, `ContentFinderByUrl`) | Update NuGet packages to `3.x` and update custom C#/backoffice references ([Umbraco 17 → 18](#upgrading-from-umbraco-17-v2x-to-umbraco-18-v3x)). |

!!! info "Why separate `2.x` (Umbraco 17) and `3.x` (Umbraco 18) packages?"
    Both Umbraco 17 and Umbraco 18 target `net10.0`, so NuGet cannot ship separate compiled assemblies for both inside one package. Umbraco 18 introduced binary-breaking changes (`IEfCoreScope<T>` → `IEFCoreScope<T>`, removal of Swashbuckle in favor of `Microsoft.AspNetCore.OpenApi`, expanded `IPublishedElement`, and `ContentFinderByUrlNew` → `ContentFinderByUrl`). Dedicated major release lines let NuGet resolve the exact compatible build cleanly for every site.

All 6 packages in a release line ship together in lockstep:

- `Umbraco.Community.Merchello`
- `Umbraco.Community.Merchello.Core`
- `Umbraco.Community.Merchello.Core.Sqlite`
- `Umbraco.Community.Merchello.Core.SqlServer`
- `Umbraco.Community.Merchello.AI` *(optional companion package for Umbraco.AI)*
- `Umbraco.Community.Merchello.StarterSite` *(.NET project template)*

### Highlights in `v2.4.0` & `v3.4.0` *(Zero Breaking Changes)*

Upgrading from `2.x` → `2.4.0` (Umbraco 17 LTS) or `3.x` → `3.4.0` (Umbraco 18) is **100% backwards-compatible**:

- **Built-In MCP Server & Guarded AI Setup:** Streamable HTTP JSON-RPC 2.0 MCP server at `/merchello/mcp` (off by default) with OAuth 2.1 + PKCE (`S256`) + RFC 7591 Dynamic Client Registration, Scoped API Keys, 63 tools (43 read + 20 `stage_*`), 7 `merchello://store/*` resources, 8 guided prompts, 10-layer Backoffice proposal review guardrails, zero-secret provider handoff, expanded `Umbraco.Community.Merchello.AI` (18 tools across 7 scopes), and `llms.txt` / Agent Skill onboarding.
- **Backoffice UI/UX Overhaul:** Umbraco v17/v18 parity polish across dashboards, workspaces, tables, modals, and store operations, plus mode-aware copy and smooth Setup Wizard navigation.
- **Interactive v1 → v2 Upgrade Assistant & Fresh-Install Accuracy:** Pre-flight CLI scanner (`scripts/upgrade-v1-to-v2.ps1`) and 4-step Backoffice Upgrade Assistant with clean fresh-install detection so brand-new v2/v3 stores never see false-positive v1 upgrade prompts.
- **EF Core & Dual-Provider Hardening:** Hardened `EFCoreScope` lifetimes, SQLite lock resilience, concurrency token rotation, Roslyn architecture analyzers (`MERCH028`/`MERCH029`), and automatic dual-provider migration `HardenSchemaConstraintsAndIndexes`.
- **Starter Site Template Polish:** Clean `appsettings.Development.json` emitted automatically by `dotnet new merchello-starter` with Serilog console logging and Umbraco Debug mode enabled.

### Highlights in `v2.3.0` & `v3.3.0` *(Zero Breaking Changes)*

Upgrading from `2.x` → `2.3.0` (Umbraco 17 LTS) or `3.x` → `3.3.0` (Umbraco 18) is **100% backwards-compatible**:

- **Interactive v1 → v2 Upgrade Assistant & Pre-Flight CLI Scanner:** Automatic v1 schema detection in `RunMerchMigration`, automatic pause of `UnpaidInvoiceExpirationJob` until confirmed, a 4-step Backoffice Upgrade Assistant with 1-click fixes (`UpgradeApiController`, `v1-upgrade-readiness` health check), and `scripts/upgrade-v1-to-v2.ps1` for pre-build source scanning.
- **Granular Role-Based Permissions (RBAC) & Store-Currency Refund Caps:** Native Umbraco User Group permissions (`18` `Merchello.*` capability verbs) and `MerchelloRefundCap` granular refund caps (per-refund or cumulative per-invoice). On first boot, `EnsureMerchelloPermissionsHandler` automatically backfills all 18 verbs onto every existing User Group that already has `Merchello.Section` access (`Merchello.GranularPermissionsSeeded.v1`), so zero existing editors or API users lose access. Optional staged rollout via `Merchello:Authorization:EnforcementMode` (`Enforce` | `AuditOnly` | `LegacySectionOnly`). See [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md).
- **GDPR Compliance & Customer Lifecycle:** Manual customer creation (`POST /customers`), zero-history hard-delete (`DELETE /customers/{id}`), atomic Customer Merge (`/customers/merge`), GDPR Art. 15/20 DSAR JSON export (`/dsar-export` + `IDsarExportContributor`), and GDPR Art. 17 Right-to-Erasure PII anonymization across 24 tables (`POST /customers/{id}/erase`) preserving financial totals, FX rates, and tax jurisdiction codes. See [GDPR, Privacy & Merging](../customers/gdpr-and-privacy.md).
- **Manual Payment Capture, Void & Webhook Reconciliation:** Full/partial capture (`POST /payments/{id}/capture`), authorization void (`POST /payments/{id}/void`), async failure/refund/dispute webhook reconciliation, and automatic `OnHold` placement for unshipped orders on opened chargebacks (`PaymentDisputeOrderHoldHandler`).
- **B2B Customer Tax Exemptions:** `Customer.TaxExemptionNumber` passed through `TaxOrchestrationRequest` to tax providers with zero-tax basket/invoice support.
- **Immutable Inventory Movement Ledger:** Automatic `InventoryMovement` audit trail across manual stock sets, adjustments, warehouse transfers, reservations, allocations, and 3PL syncs.
- **Clustered Job Guards & Anonymous Basket Cleanup:** `HostedServiceRuntimeGate` restricts database background jobs to Umbraco scheduling nodes (`Single` / `SchedulingPublisher`), and `BasketCleanupJob` automatically purges stale anonymous baskets after `30` days (`Merchello:Checkout:AnonymousBasketRetentionDays`).
- **OpenAI Commerce Product Feeds & Webhook Hardening:** Multi-format OpenAI product feeds (`jsonl`, `json`, `csv`, `tsv`, `.gz`), 18 built-in feed value resolvers, and hardened inbound/outbound webhook delivery.
- **Automatic EF Core Migrations:** `RunMerchMigration` automatically applies `AddTaxExemptionPaymentCaptureAndInventoryLedger` and `AddCustomerPrivacyAndIndexes` on both SQLite and SQL Server.

### Highlights in `v2.0.0` & `v3.0.0`

- **Self-hosted Light-DOM Lit checkout** (zero CDN dependencies, Razor `data-checkout-slot` extension points, 10 compiled IIFE payment adapters).
- **10 built-in payment providers:** added **Mollie**, **Quickpay**, **Revolut**, and **Shop Pay** alongside Stripe, PayPal, Braintree, WorldPay, Amazon Pay, and Manual.
- **6 built-in shipping providers:** added **DHL Express**, **EasyPost**, and **Shipmondo** alongside Flat Rate, FedEx, and UPS.
- **4 built-in tax providers:** added **Stripe Tax** and **TaxJar** alongside Manual and Avalara AvaTax.
- **Native Umbraco.AI companion package (`Umbraco.Community.Merchello.AI`):** entity adapters, 11 permission-gated read-only Copilot tools across 5 scopes, and `MerchelloKnowledgeSet`.
- **Store Modes (`Simple` vs `Advanced`) & Setup Wizard** (existing v1.x stores stay in Advanced Mode automatically).
- **UCP `v2026-08-25`:** catalog search/lookup, carts, persistent sessions & idempotency, buyer consent, AP2 mandates, and RFC 9421 signing.
- **Umbraco 18 (`v3.0.0`):** native `Microsoft.AspNetCore.OpenApi`, `IEFCoreScope<T>`, culture- and segment-variant Element Type properties (`MerchelloPublishedElement` / `MerchelloVariantPublishedProperty`), and `@umbraco-cms/backoffice` v18.

---

## Step-by-Step Upgrade Checklist (`v1.0.x` → `v2.0.0`)

1. **Back up your Umbraco database** (SQLite file or SQL Server backup) before running migrations.
2. **Verify your Umbraco CMS version** is at least `17.4.0` (`17.8.2+` recommended for the latest SQLite/security fixes and full `Umbraco.AI` support).
3. **Update NuGet packages:**
   ```bash
   dotnet add package Umbraco.Community.Merchello --version 2.4.0
   # Optional: Umbraco.AI integration (install alongside Umbraco.AI >= 17.9.0)
   dotnet add package Umbraco.AI --version 17.*
   dotnet add package Umbraco.Community.Merchello.AI --version 2.4.0
   ```
4. **Check for removed transitive packages:** `Umbraco.Community.Merchello.Core` no longer pulls in `Microsoft.AspNetCore.Authentication.{Facebook,Google,MicrosoftAccount}`, `Microsoft.AspNetCore.Components.Web`, `Microsoft.AspNetCore.Diagnostics.EntityFrameworkCore`, `Microsoft.Extensions.Caching.{Hybrid,StackExchangeRedis}`, `Microsoft.Extensions.Localization`, or `Microsoft.Extensions.Http` transitively. Add direct `<PackageReference>`s if your host site used any of them.
5. **Review required configuration before first boot:**
   - **Digital products:** set `Merchello:DownloadTokenSecret` to a random string of **at least 32 characters** (now fails closed instead of accepting an empty secret).
   - **Supplier Direct SFTP:** configure `HostFingerprint` (SHA-256 or MD5) for every SFTP supplier warehouse unless you explicitly opt in with `AllowUntrustedHostKey = true`.
   - **WorldPay:** configure `webhookSecret` before receiving webhooks (webhooks now fail closed without it).
   - **Braintree multi-currency:** ensure every non-default currency you charge has a mapped Braintree Merchant Account ID.
   - **Unpaid checkout invoices:** `UnpaidInvoiceExpirationJob` is enabled by default (`Merchello:Checkout:UnpaidInvoiceExpirationHours = 24`). When `RunMerchMigration` detects a v1 → v2 upgrade, Merchello **automatically pauses `UnpaidInvoiceExpirationJob`** until you choose in Step 2 of the **Backoffice Upgrade Assistant** whether to exempt legacy pre-upgrade unpaid invoices or allow automatic expiration. You can also set `UnpaidInvoiceExpirationHours` to `0` to disable automatic expiration globally.
   - **Multi-instance / container hosting:** persist and share ASP.NET Core Data Protection keys across instances. Provider secrets, outbound webhook credentials (`Secret`, `AuthHeaderValue`, custom `Headers`), Supplier Direct FTP passwords, UCP signing private keys, and checkout confirmation cookies now use ASP.NET Core Data Protection.
6. **Boot the application** so `RunMerchMigration` automatically applies all 5 new EF Core migrations (SQLite & SQL Server):
   - `AuditSchemaHardening`: narrows `merchelloProviderConfigurations.ProviderKey` to `nvarchar(100)`, deduplicates `(ProviderType, LOWER(ProviderKey))`, adds unique index `IX_merchelloProviderConfigurations_ProviderType_ProviderKey`, and removes SQL `DEFAULT GETUTCDATE()` from `merchelloDownloadLinks.DateCreated`.
   - `AddStoreModeAndSetupSettings`: adds `StoreMode`, `DefaultWarehouseId`, `SetupCompleted`, `SetupCompletedUtc`, and `GettingStartedDismissed` to `merchelloStores`.
   - `AddAbandonedCheckoutStoreCurrencyTotal`: adds nullable store-currency total tracking to abandoned checkouts.
   - `AddUcpProtocolSessionsAndIdempotency`: adds persistent UCP protocol session and idempotency tables.
   - `UnifyStoreSettingsDefaults`: aligns `merchelloStores` column defaults (`DisplayPricesIncTax = false`, `ShowStockLevels = false`, `StoreName = ""`, `StoreAddress = ""`) with C#/DTO/UI defaults without altering existing rows.
7. **Complete the Backoffice Upgrade Assistant:** Open the **Merchello** section as an Administrator. The 4-step Upgrade Assistant launches automatically to grant **Merchello** section access + granular permission presets to non-Administrator groups, import `appsettings.json` store settings, encrypt legacy secrets, handle pre-upgrade unpaid invoices, verify WorldPay/SFTP/webhook hardening, and review any custom checkout/email view overrides.
8. **Review custom C# providers and generated OpenAPI clients** against the breaking changes below (or run `.\scripts\upgrade-v1-to-v2.ps1` before building).

---

## Breaking Changes (`v1.0.1` → `v2.0.0`)

### 1. Backoffice & SignalR Authorization Policy

All Merchello backoffice controllers (`MerchelloApiControllerBase`) and `MerchelloPresenceHub` now enforce `MerchelloAuthorizationPolicies.SectionAccessMerchello` (requiring `Constants.Sections.Merchello` / `"Merchello.Section"`) instead of `AuthorizationPolicies.SectionAccessContent`.

- **Action required:** In Umbraco backoffice (**Settings → User Groups**), grant **Merchello** section access to any non-Administrator user group (Editors, Store Managers, custom groups, or API users) that interacts with `/umbraco/api/v1/*` or backoffice editing presence. Without it, requests return **`403 Forbidden`**.
- The built-in `Administrators` (`admin`) group is granted `Merchello.Section` automatically once on upgrade via `EnsureAdminSectionAccessHandler`.

### 2. Checkout Frontend Rewrite (Alpine.js Removed → Light-DOM Lit)

The built-in single-page checkout was rewritten from Alpine.js + CDN import maps to a **self-hosted Light-DOM Lit + TypeScript + DOMPurify** bundle with zero external CDN dependencies.

- **If you did not override checkout views or write custom payment adapters:** no action is needed; checkout upgrades automatically.
- **If you overrode `~/Views/Checkout/*` views:**
  - `_Layout.cshtml` no longer loads Alpine.js, `index.js`, `payment.js`, or `single-page-analytics.js`. It loads `/App_Plugins/Merchello/js/checkout/checkout-app.js?v=@assetVersion` and `/App_Plugins/Merchello/css/checkout.css?v=@assetVersion`.
  - `SinglePage.cshtml` renders `#checkout-initial-data` JSON and `<merchello-checkout data-script-id="checkout-initial-data"></merchello-checkout>` (supports custom Razor slots via `data-checkout-slot="before-contact | after-delivery | after-shipping | after-payment | summary-footer"`).
  - `Return.cshtml` renders `<merchello-payment-return></merchello-payment-return>` and `ResetPassword.cshtml` renders `<merchello-password-reset>`.
  - **Deleted partials:** `_AddressForm.cshtml` and `_ExpressCheckout.cshtml` have been removed.
  - **Changed partial:** `_OrderSummary.cshtml` now renders **confirmation-only** (`ViewData["Confirmation"] as OrderConfirmationDto`) and no longer renders interactive basket state.
  - **CSS custom properties:** Tailwind theme tokens now use space-separated RGB triplets (`--color-primary-rgb`, `--color-accent-rgb`, `--color-error-rgb`) in addition to hex `--color-*` values. If you override `_Layout.cshtml`, make sure the `*-rgb` variables are defined in `:root`.
  - **View override resolution:** Checkout controllers now resolve logical view names (`"Checkout/SinglePage"`, `"Checkout/Confirmation"`, etc.), so any file under `~/Views/Checkout/` takes precedence over Merchello's embedded RCL views automatically. Remove any unused/stale files from `~/Views/Checkout/`.
  - `OrderTermsHtmlExtensions.RenderOrderTermsText` now outputs `data-terms-key="{key}"` instead of Alpine `@click.prevent.stop`.
- **If you built a custom checkout payment adapter:**
  - 22 legacy JS files under `/App_Plugins/Merchello/js/checkout/` were removed (`index.js`, `payment.js`, `single-page-analytics.js`, `adapters/adapter-interface.js`, `stores/*`, `components/*`, `services/*`, `utils/*`).
  - The **10** built-in adapter URLs (`/App_Plugins/Merchello/js/checkout/adapters/{stripe,braintree,paypal,worldpay,shoppay}-*.js`, including `shoppay-payment-adapter.js`) remain at stable paths as compiled IIFE bundles, along with `analytics.js`, `confirmation.js`, and `post-purchase.js`.
  - Register custom adapters on `window.MerchelloPaymentAdapters` / `window.MerchelloExpressAdapters` (or via `window.MerchelloCheckout.registerAdapter` / `registerExpressAdapter`) instead of importing `adapter-interface.js` or reading `Alpine.store('checkout')`.
- **Client JS globals:**
  - `window.MerchelloSinglePageAnalytics` was removed (subscribe via `window.MerchelloCheckout.on(...)`).
  - `window.MerchelloPayment` removed legacy flow orchestration methods (`getPaymentMethods`, `groupMethodsByProvider`, `initiatePayment`, `clearAllPaymentContainers`, `handleRedirectFlow`, `handleAdapterFlow`, `handleDirectFormFlow`), and `safeRedirect(url, options)` now expects an options object `{ fallback?, allowExternal? }` as its 2nd argument rather than a fallback string.

See [Checkout Frontend Asset Pipeline](../advanced/checkout-asset-pipeline.md) and [Customizing Checkout Views](../checkout/checkout-razor.md) for current details.

### 3. Fail-Closed Security & Operational Hardening

- **Digital download signing:** `Merchello:DownloadTokenSecret` must be configured with **>= 32 characters** when generating download links (`DownloadLinkFactory` throws `InvalidOperationException` otherwise).
- **Supplier Direct SFTP host verification:** Empty `HostFingerprint` now rejects connections unless `AllowUntrustedHostKey = true`.
- **Confirmation cookie (`Merchello.ConfirmationToken`):** Now an ASP.NET Core Data Protection-signed, time-bound token rather than a raw invoice GUID.
- **Post-purchase upsells:** `POST /api/merchello/checkout/post-purchase/{invoiceId}/add` requires authenticated member ownership of the invoice (`403 Forbidden` otherwise).
- **WorldPay & Braintree:** WorldPay webhooks fail closed when `webhookSecret` is unset, 3DS `authenticationFailed` fails the payment, and missing `CurrencyCode` throws; Braintree rejects unmapped non-default currencies (`unsupported_currency`) instead of falling back to the default merchant account.
- **Provider & webhook secrets encryption & masking:** Provider credentials, outbound webhook credentials (`Secret`, `AuthHeaderValue`, custom `Headers`), Supplier Direct FTP passwords, and UCP signing keys are encrypted at rest with ASP.NET Core Data Protection (`dp::v1::`) on save (legacy plaintext is read transparently). Backoffice GET APIs mask sensitive fields as `"********"` (and webhook `secret` is returned once on creation).
- **Payment provider Test Mode key guard:** `PaymentProviderManager` rejects saving mismatched Stripe (`sk_live_`/`pk_live_`/`rk_live_` vs `*_test_`) or Mollie (`live_*` vs `test_*`) keys against the provider's `IsTestMode` toggle.
- **Outbound HTTP SSRF & redirect protection:** Outbound HTTP clients (`Webhooks`, `UcpWebhooks`, `UcpAgentProfile`, `ProductSyncService`) set `AllowAutoRedirect = false` and block loopback, `.local`/`.internal`, and private/reserved IPv4/IPv6 ranges at connect time. Update any webhook URL or CSV product image URL that relies on `301`/`302` redirects or private LAN addresses.
- **Email template override order & isolation:** `Merchello:Email:TemplateViewLocations` now checks host views (`/Views/Emails/{0}.cshtml`) ahead of built-in RCL templates (`/App_Plugins/Merchello/Views/Emails/{0}.cshtml`). Templates must reside within `TemplateViewLocations` (`.cshtml`, no `..`) and render in an isolated `DefaultHttpContext` (not the active HTTP request's `Context.Request`, cookies, or `TempData`).
- **UCP (`v2026-08-25`) hardening:** Enforces agent ownership on sessions/carts/orders, 10-minute `Request-Id` replay protection, transactional signing + `Idempotency-Key` on `/api/v1/carts*`, strict origin/path matching on `Ucp:AllowedAgents`, remote-IP rate limiting (`ucp-ip:{ip}`, 120 req/min instead of caller-supplied `UCP-Agent`), and restricts `/.well-known/ucp-test-agent/{agentId}` to `Development`.
- **Single-owner Backoffice Store Settings & diagnostics:** Merchant-facing settings belong in **Merchello > Settings** (`MerchelloStore`) with unified defaults (`DisplayPricesIncTax = false`, `ShowStockLevels = false`, `LowStockThreshold = 5`, `OrderTerms.ShowCheckbox/CheckboxRequired = false`, `Ucp.Capabilities.Cart = false`, empty `StoreName`/`StoreAddress`). `StoreConfigurationHealthCheck` (`store-configuration-readiness`) and `LogStoreConfigurationDiagnosticsHandler` warn if redundant merchant keys remain in `appsettings.json` once Backoffice settings exist. Configuring array/list options in `appsettings.json` now cleanly replaces C# defaults instead of appending.
- **New rate limits (`429 Too Many Requests`):** Added on checkout sign-in, password reset/token validation, discount application (returns `429` instead of `400`), cart recovery, and storefront upsell event batches (max 50 events/batch).

### 4. Store Mode (`Simple` vs `Advanced`)

Merchello introduces **Simple Mode** (streamlined single-warehouse experience + first-run Setup Wizard for brand-new stores) alongside **Advanced Mode** (multi-warehouse, suppliers, and 3PL fulfilment).

- **Existing v1.x stores are preserved in Advanced Mode automatically:** On first boot after upgrading, `MerchelloStoreSettingsService` detects stores that already have products, multiple warehouses, or suppliers and keeps them in `StoreMode.Advanced` with `SetupCompleted = true` so **Warehouses**, **Suppliers**, and **Fulfilment Providers** stay visible.
- You can switch between Simple and Advanced modes anytime from **Merchello → Settings**. See [Store Settings](../store-configuration/store-settings.md).

### 5. OpenAPI Operation IDs & HTTP API Refinements

- **OpenAPI operation IDs:** `CustomOperationHandler` now delegates to Umbraco's `UmbracoOperationId()` to prevent collisions. Regenerate any TypeScript/C# API clients generated from `/umbraco/swagger/merchello/swagger.json` or `merchello-storefront/swagger.json`.
- **Stricter validation & status codes:**
  - `ReportingApiController` returns `400 BadRequest` for invalid date ranges or ranges > 730 days (previously silently clamped).
  - Paginated backoffice endpoints clamp `pageSize` to max `200` (`page >= 1`).
  - Not-found responses on `OrdersApiController.CancelInvoice` and `UpsellsApiController` return `404 NotFound` instead of `400 BadRequest`.
  - `PaymentWebhookController` and `FulfilmentWebhookController` return `500 Internal Server Error` (triggering provider retry) when recording/updating fails, and strip inbound `X-Merchello-Skip-Validation`.
  - `PaymentsApiController.GetPaymentStatus` returns `BalanceStatus = "Cancelled"` or `"Refunded"` for cancelled/refunded invoices.
  - `WebhookDispatcher` computes `FormUrlEncoded` HMAC signatures over the serialized form body (not raw JSON) and caps stored response bodies at 10,000 bytes.

### 6. C# Public API, Interfaces & Behavioral Changes

If you wrote custom C# extensions, providers, decorators, or unit tests against Merchello internals, check these changes:

- **Changed member/record types:**
  - `ProductRootDigitalExtensions.GetDownloadLinkExpiryDays(this ProductRoot)` now returns `int?` (was `int`).
  - `WorldPayValue.Amount` changed from `int` to `long`.
  - `QuotedShippingCost` positional record added optional parameters (`SelectionKey`, `BasketFingerprint`, `RatesIncludeTax`); update 2-element positional deconstructions.
  - `IPresenceTrackingService` updated (`RegisterConnection`, boolean returns on `Join`/`Leave`, `StalePresenceEntry` from `RemoveStale`).
  - Controller C# signatures updated to async/typed `ActionResult` on `ReportingApiController`, `SettingsApiController.GetSettings`, `DiscountsApiController.GenerateCode`, and `WellKnownController.GetOAuthMetadata`.
- **Modified interfaces (custom implementers/mocks):**
  - `IShippingCostResolver.GetTotalShippingCost(...)` and `IShippingOptionEligibilityService.GetEligibleOptions(...)` added `string? postalCode = null`.
  - `ICheckoutDtoMapper.MapOrderGroupsToDto(...)` added `Dictionary<Guid, DateTime>? selectedDeliveryDates = null` and `MapAddressToDto(Address?)`.
  - New methods added to `IStatementService`, `IAbandonedCheckoutService`, `ISegmentCriteriaEvaluator`, `IDigitalProductService`, `IDiscountEngine`, `IDiscountRuleNameResolver`, `IDiscountService`, `IFulfilmentSubmissionService`, `IInventoryService`, `IProductSyncService`, `IProductFilterService`, `IMerchelloStoreSettingsService`, `ICurrencyService`, `IPostPurchaseUpsellService`, `IUpsellAnalyticsService`, `IUpsellEngine`, and `ICheckoutPaymentsOrchestrationService`. *(Note: additions on `IPaymentProvider`, `ICheckoutMemberService`, `ICurrencyConversionService`, and `IInvoiceService` provide default interface implementations.)*
- **Concrete constructor changes:** `DefaultOrderGroupingStrategy`, `CheckoutService`, `CheckoutPaymentsOrchestrationService`, `CheckoutDtoMapper`, `ShipmentService`, `DigitalProductPaymentHandler`, `MerchelloCheckoutController`, `PostPurchaseUpsellController`, and `PaymentLinksApiController`.
- **Order grouping notifications:** `OrderGroupingModifyingNotification` and `OrderGroupingNotification` are now published centrally by `ShippingService` and `CheckoutService` rather than `DefaultOrderGroupingStrategy`. If your custom `IOrderGroupingStrategy` published them manually, remove the duplicate publication.
- **`AddMerchello()` idempotency:** Calling `builder.AddMerchello()` a second time is now a no-op; pass all external `pluginAssemblies` on the first call.
- **Behavioral updates:**
  - `CheckoutSession.ShippingSameAsBilling` now defaults to `true`.
  - Confirmation views always display the locked invoice currency (`ExchangeRate = 1m`).
  - Shipping quotes expire after 30 minutes or if the selection key / basket fingerprint changes.
  - `Warehouse.CanServeRegion` enforces strict specificity (`State > Country > Wildcard`, excludes beat includes at equal specificity).
  - `ShipBobFulfilmentProvider` sends only allowlisted order tags (`WarehouseId`, `WarehouseName`, `GiftMessage`, `CustomerNotes`, `PurchaseOrderNumber`, `Priority`) and uses store-currency unit prices.
- **Dependency major bumps:** `HtmlSanitizer` `11.x`, `Stripe.net` `52.x`, `FluentFTP` `55.x`, `SSH.NET` `2026.x`, `Microsoft.EntityFrameworkCore.*` `10.0.15`.

---

## Upgrading from Umbraco 17 (`v2.x`) to Umbraco 18 (`v3.x`)

When upgrading your Umbraco site from Umbraco 17 to Umbraco 18:

1. Upgrade your `Umbraco.Cms*` packages to `18.0.0+` (and `uSync` / `Umbraco.AI` packages to their `18.x` versions if installed).
2. Upgrade Merchello packages from `2.x` to **`3.x`**:
   ```bash
   dotnet add package Umbraco.Community.Merchello --version 3.4.0
   # If using Umbraco.AI:
   dotnet add package Umbraco.AI --version 18.*
   dotnet add package Umbraco.Community.Merchello.AI --version 3.4.0
   ```
3. **Database compatibility:** The Merchello EF Core schema is identical between `2.0.0` and `3.0.0`. No destructive Merchello data migration is required when moving from `2.0.0` to `3.0.0`.
4. **Update custom C# or backoffice code for Umbraco 18 API changes:**
   - **EF Core scope interface renamed:** Replace `IEfCoreScope<MerchelloDbContext>` with `IEFCoreScope<MerchelloDbContext>` (capital `FC`).
   - **OpenAPI migrated off Swashbuckle:** Umbraco 18 uses native `Microsoft.AspNetCore.OpenApi` instead of Swashbuckle. Merchello `3.x` registers its documents via `builder.AddBackOfficeOpenApiDocument(...)` + `WithBackOfficeAuthentication()`, and removes `CustomOperationHandler` and `MerchelloOperationSecurityFilter`. Any host code configuring `SwaggerGenOptions` should migrate to `OpenApiOptions` (see [OpenAPI / Swagger Documentation](../api/openapi-swagger.md)).
   - **`IPublishedElement` changes:** Umbraco 18 removed `Umbraco.Cms.Core.Models.PublishedContent.PublishedElement` and added 11 members to `IPublishedElement`. Merchello `3.x` replaces `PublishedElement` usage with `MerchelloPublishedElement` (and `MerchelloVariantPublishedProperty` for culture/segment variant Element Type properties). If your site implemented `IPublishedElement` directly, implement the new Umbraco 18 members.
   - **Content finder rename:** `ContentFinderByUrlNew` was renamed to `ContentFinderByUrl` in Umbraco 18. Update any custom `ContentFinders().InsertAfter<ContentFinderByUrlNew, ...>()` registrations to `ContentFinderByUrl`.
   - **Backoffice TypeScript extensions:** Upgrade `@umbraco-cms/backoffice` to `^18.3.2`. Custom tree data sources returning `UmbTargetPagedModel` must include `totalBefore` and `totalAfter`.

---

## Next Steps

- [Installation](./installation.md): fresh installs and Starter Site template
- [Configuration Reference](./configuration-reference.md): all `appsettings.json` keys and defaults
- [Store Settings](../store-configuration/store-settings.md): Simple vs Advanced Mode and DB-backed settings
- [Umbraco.AI Integration](../ai/umbraco-ai.md): setting up `Umbraco.Community.Merchello.AI`
