# Umbraco v19 / Merchello `4.x` One-Off Release Playbook

> **Purpose:** End-to-end, agent-executable runbook to create the `v19/main` branch, migrate Merchello to **Umbraco CMS 19** on **.NET 11**, verify every install and upgrade path (`v1 → v4`, `v2 → v4`, `v3 → v4`) manually in the browser, audit Backoffice Admin UI/UX, update all documentation & Marketplace listings, and ship **`Umbraco.Community.Merchello` `4.0.0`** (all 10 lockstep NuGet packages) while **continuing active parallel support for `v17/main` (`2.x` LTS) and `v18/main` (`3.x`)**.
>
> **Scope Gate for `4.0.0`:** Ship `4.0.0` first as a **clean Umbraco 19 + .NET 11 platform parity release** with **100% EF Core migration parity** with `2.x`/`3.x` so `v1/v2/v3 → v4` upgrades are rock-solid and non-destructive. Keep post-parity roadmap features ([v19-enterprise-roadmap.md](v19-enterprise-roadmap.md), [returns-rma.md](returns-rma.md), [audit-trail.md](audit-trail.md), [rate-limiting-v2.md](rate-limiting-v2.md)) and optional Umbraco 19 integrations (Umbraco Search, Core Segments, reusable **Library** blocks in product rich text) for **`4.1+`** once `4.0.0` is live. Like Umbraco 19 itself, `4.0.0` is compiled with `.NET 11` **runtime async** enabled (BC-14).
>
> **Audit status (Dec 11, 2026):** Every claim below was re-checked against primary sources (Umbraco CMS tag `release-19.0.0`, the `@umbraco-cms/backoffice@19.0.0` npm package, NuGet package metadata, the .NET 11 / EF Core 11 breaking-change lists) and against a **sandboxed trial port of `v18/main`** to Umbraco 19.0.0 / .NET 11.0.1 that was restored, built, tested and booted. [Section 1.1](#11-what-the-trial-port-proved-expected-results) lists the results you should reproduce. Items marked *(read, not run)* come from reading the 19.0.0 source and still need the browser QA in Phase 5/6.

---

## 1. Confirmed Platform & Package Baseline (Verified Dec 11, 2026)

Umbraco CMS **19.0.0** shipped GA on **December 10, 2026** (Standard-Term Support / STS: full support until **September 10, 2027**, security phase until **December 10, 2027**). All required NuGet and npm ecosystem dependencies have stable `19.0.0` / `11.0.1` releases:

| Dependency | Confirmed GA Version | `v19/main` Version / Range | Notes |
| --- | --- | --- | --- |
| **.NET SDK / runtime / TFM** | SDK `11.0.101+`, runtime `11.0.1+` | `net11.0` | All 13 non-analyzer projects; keep `Merchello.ArchitectureAnalyzers` on `netstandard2.0`. `11.0.1` (Dec 8, 2026) is a security servicing release; never test or ship against `11.0.0` |
| **Node.js / npm** | Node `24.13+` (`24.22.1` local), npm `11+` | CI `node-version: 24` | `engines` of `@umbraco-cms/backoffice@19.0.0` |
| **`Umbraco.Cms.*`** (`Core`, `Persistence.EFCore`, `Web.Website`, `Web.Common`, `Api.Common`, `Api.Management`) | `19.0.0` | `[19.0.0, 20.0.0)` | Direct upgrade supported from Umbraco `16.4+` (covers Merchello `v1`, `v2`, and `v3`). **The upgrade is one-way:** once the v19 migrations start, Umbraco 17/18 can no longer open the database |
| **`Umbraco.Templates`** | `19.0.0` | `19.0.0` | Used for fresh NuGet install browser QA (`dotnet new umbraco`). Kestrel launch profile is now named `Kestrel` and listed first; default `ModelsMode` is `Nothing`; `Program.cs` is unchanged from 18 |
| **`Microsoft.EntityFrameworkCore.{Sqlite,SqlServer,Design}`** | `11.0.1` | `11.0.1` | Matches `Umbraco.Cms.Persistence.EFCore 19.0.0`. `Design 11.0.1` requires Roslyn `5.9.0` (BC-8). Brings `Microsoft.Data.SqlClient 7.1.2` and `SQLitePCLRaw 3.0.5` transitively |
| **`Microsoft.CodeAnalysis.CSharp` / `.Analyzers`** | `5.9.0` | `5.9.0` | Central pins are `5.0.0` / `3.11.0` on `v18/main`; restore fails until both are bumped (BC-8) |
| **`Microsoft.OpenApi`** | `3.11.x` (transitive) | *(no pin)* | `Microsoft.AspNetCore.OpenApi 11.0.1` requires `[3.11.0, 4.0.0)`. Umbraco 19 pins its output to OpenAPI 3.1 (documents report `"openapi": "3.1.2"`) |
| **`Umbraco.AI.Core`** | `19.0.0` | `[19.0.0, 20.0.0)` | Targets `net11.0`, `Microsoft.Extensions.AI [11.1.0, 11.999.999)`; brings `SixLabors.ImageSharp 4.x` transitively |
| **`Umbraco.Automate.Core` & `.Testing`** | `19.0.0` | `[19.0.0, 20.0.0)` | Targets `net11.0`, requires `Umbraco.Cms.* 19.0.0` |
| **`uSync` & `uSync.BackOffice`** | `19.0.0` | `[19.0.0, 20.0.0)` | Default folder `uSync/v19/`; own top-level **uSync** section with its own access policy; **never auto-imports a legacy `uSync/v18/` folder** |
| **`Umbraco.Deploy.Core`** *(reference only)* | `19.0.0` | *(no direct pkg ref)* | `Merchello.Deploy` uses only `Umbraco.Cms.Core` UDI APIs |
| **`@umbraco-cms/backoffice`** (npm) | `19.0.0` | `^19.0.0` | No bundled dependencies: `@umbraco-ui/uui ^2.2.1`, Tiptap `^3.35.1`, `lit ^3.3.1` and **`@microsoft/signalr ^11.0.0`** (major bump from 10) are peer minimums. npm's `latest` dist-tag still points at `17.x`, so always install with the explicit `^19.0.0` range |
| **Upgrade QA baselines** | Umbraco `17.9.0`, `18.4.0`; Merchello `1.0.1`, `2.6.0`, `3.6.0` | n/a | Latest patches at time of writing; use whatever is latest on the day |

### 1.1 What the Trial Port Proved (Expected Results)

A copy of `v18/main` was retargeted to `net11.0` / Umbraco `19.0.0` / EF Core `11.0.1` outside the repo. Use these as the expected outcomes when you run the real port; a different result means something has moved.

| Area | Result | Consequence for this runbook |
| --- | --- | --- |
| **Restore** | Applying only the TFM + version-range changes fails with `NU1109`/`NU1010`; with the pin changes in Phase 2 step 3 it is `0 errors, 0 warnings` and the vulnerability scan is clean | Phase 2 step 3 is exact; follow it literally |
| **C# compile** | Exactly **3 errors**: `RichTextRenderer.cs` (190,55) and (218,56) `CS7036` (BC-4), and `DualProviderMigrationParityTests.cs` (198,33) `CS1061` (BC-19). Every other project, including `Merchello.AI`, `.Automate`, `.uSync`, `.Deploy`, `.Testing`, `.ActionExamples` and `Merchello.Site` (with the new `StarterSiteSetupContributor`), compiles unchanged | The C# port is small; most of the risk is behavioural |
| **Warnings** | Exactly **1**: `CS0618` for `DropDownListFlexible` (BC-7). No `NU1510`, no `CS9137` | |
| **xUnit suite** | 4,305 tests: **4 fail**, all from `[InlineData]` double literals bound to `decimal` parameters (BC-20); 2 skipped (live Avalara) | Fix BC-20 on `v17/main` before cutting |
| **EF Core 11 parity** | `has-pending-model-changes` reports none for SQLite and SQL Server; a SQLite database created by unmodified `v18` opens on the `net11.0` build with 23 applied / 0 pending migrations | EF 10-generated migrations run on EF 11. The reverse is not true (BC-19) |
| **Client** | With only the `^19.0.0` bump: `tsc` **0 errors**, vitest 490/490, all builds succeed, checkout/widget bundles byte-identical | **Every client-side break is invisible to `tsc`, tests and the build.** BC-3, BC-6, BC-12, BC-18 and BC-21 are found by grep and browser QA only |
| **Live auth** | With only a valid backoffice cookie, unmodified Merchello APIs and hubs return `401` while Umbraco's own API returns `200`; after BC-1 they return `200` (and `401` without the cookie). The presence hub's `JoinEntity` works unchanged | BC-1 is the one real auth blocker; BC-2 is not a break |
| **Boot** | Unattended SQLite install, Merchello migrations, backoffice, storefront, checkout and both OpenAPI documents all work | |
| **Runtime async** | Builds on SDK `11.0.101` with no `EnablePreviewFeatures`; takes effect (`Merchello.Core.dll` 18.5 MB → 13.9 MB); xUnit results identical on and off; `SuppressFlow` isolation identical on and off in a dedicated probe on runtime `11.0.1` | Opt in (BC-14). A changed `<Features>` value needs a clean rebuild to take effect |

**Not exercised by the trial (still open):** any browser behaviour on 19; a real `17 → 19` or `18 → 19` upgrade of a database containing Merchello data; SQL Server at runtime; the OpenIddict bearer path after BC-1; `Release` configuration and the starter-template pack; a long-running soak of the runtime-async build (background jobs, payment-provider SDK round-trips).

### Tri-Branch Maintenance Model (Keep `v17` & `v18` Supported!)

| Release Line | Git Branch | Umbraco CMS | Target Framework | Maintenance Role |
| --- | --- | --- | --- | --- |
| **`2.x`** | `v17/main` *(tracked by `main`)* | `[17.4.0, 18.0.0)` (LTS) | `net10.0` | **Primary branch** for shared bug fixes, shared features, public docs (`main` deploys GitHub Pages), shared scripts, and **all shared EF Core migrations** |
| **`3.x`** | `v18/main` | `[18.0.0, 19.0.0)` (STS) | `net10.0` | Receives forward merges from `v17/main` |
| **`4.x`** | `v19/main` | `[19.0.0, 20.0.0)` (STS) | `net11.0` | **Cut from `v18/main`**; receives forward merges from `v18/main` (and houses `4.x`-only enhancements) |

> [!IMPORTANT]
> **Tri-Branch EF Core Migration Parity Rule:** Whenever a shared schema change is needed across `2.x`/`3.x`/`4.x`, ALWAYS generate the paired SQLite + SQL Server migrations **once** on `v17/main` via `.\scripts\add-migration.ps1` and merge/cherry-pick the **exact same migration files and timestamp IDs** forward `v17/main → v18/main → v19/main`. Never regenerate shared migrations separately on `v18/main` or `v19/main`, or `v2 → v4` and `v3 → v4` upgrades will collide on `__EFMigrationsHistory`.
>
> **Never scaffold a migration on `v19/main` at all.** EF Core 11 tooling rewrites the model snapshot wholesale (about 11,000 changed lines in the trial) and adds a `LastMigrationId` override that does not exist in EF Core 10, so an EF 11-generated snapshot cannot be merged back or shared. `4.x`-only schema (roadmap features) must still be generated on `v17/main` with EF Core 10 tooling and merged forward, even when only `4.x` uses the tables.

**Where an edit lands** (this removes the conflicts the first draft of this playbook created):

- **Shared files: edit once on `v17/main`, merge forward.** Public docs, Marketplace files, `AGENTS.md`, `skills/`, `scripts/*.ps1`, test fixes that are valid on both runtimes (BC-20), localization dictionaries, the `MacroErrors` cleanup, the `ci.yml` branch list.
- **Per-branch files: edit on `v19/main` and expect to re-resolve them on every forward merge.** `src/Directory.Packages.props`, `src/Directory.Build.props`, every `.csproj` TFM, both `package.json` + `package-lock.json`, `ci.yml`/`release.yml` tool versions and default ref, `global.json` (if added), `Merchello.Site.csproj`, `.template.config/template.json`, `MerchelloUSyncOptions.cs` (+ the two uSync service doc comments), `MerchelloPackageManifestReader.cs`, `src/Merchello.Site/uSync/v{17,18,19}/`, `docs/internal/architecture.md` (uSync path + CPM range lines), and the files `v18/main` already diverges on (`HomeController.cs`, `TestEfCoreScopeProxy.cs`, `tree-data-source.ts`, `MerchelloBuilderExtensions.Host.cs`/`.Notifications.cs`, the published-element files, `RichTextRenderer.cs`).

---

## 2. Umbraco 19 & .NET 11 Breaking-Change Impact Audit (Trial-Port Verified)

Every item has been traced against `v18/main` and, where a build can show it, reproduced in the trial port. Resolve every **`MUST FIX`** item before building `4.0.0`. Line numbers are for `v18/main` at `c9b07aba`.

| # | Breaking Change (Source) | Severity | Exact Merchello Files Affected | Required Action |
| --- | --- | --- | --- | --- |
| **BC-1** | **Cookie-based backoffice auth: server policies** (Umbraco PR `#23484`) | **MUST FIX (Blocker, reproduced live)** | `src/Merchello/Authorization/MerchelloAuthorizationPolicies.cs` (L86, L209)<br>`src/Merchello/Controllers/McpProposalsApiController.cs` (L18, stale "OpenIddict only" comment) | Policies currently add only `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme`. Add `Umbraco.Cms.Core.Constants.Security.BackOfficeAuthenticationType` (`"UmbracoBackOffice"`) alongside it, matching Umbraco's `BackOfficeAuthPolicyBuilderExtensions.AddAuthenticationSchemes`. Without it every Merchello backoffice API and both SignalR hubs return `401` (`WWW-Authenticate: Bearer`) to a logged-in user. Keep the OpenIddict scheme: API users, Swagger "Authorize" and Postman still use bearer tokens. Controllers must keep `[ApiController]` so unauthenticated calls get `401`/`403` instead of a login redirect (`MerchelloApiControllerBase` already has it). |
| **BC-2** | **Cookie-based backoffice auth: SignalR user claims** (Umbraco PR `#23484`) | **VERIFY (not a break; optional hardening)** | `src/Merchello/Presence/MerchelloPresenceHub.cs` (L46–56, L307–313) | The cookie principal carries **both** `ClaimTypes.NameIdentifier` (integer id) and `sub` (user key GUID), and `GetUserKey()` reads `sub` first. In the trial an unchanged hub accepted a cookie-only connection and broadcast the correct user key. Optional: resolve `IUser` via `authorizationHelper.TryGetUmbracoUser(Context.User, out var authUser)` first so the hub no longer depends on claim shape. `MerchelloDataSyncHub.cs` already does this; exercise it in Phase 6.1. |
| **BC-3** | **Cookie-based backoffice auth: client token plumbing** (Umbraco PR `#23484`, `#24189`) | **MUST FIX (deprecation cleanup; not a functional blocker)** | `src/Merchello/Client/src/entrypoints/entrypoint.ts` (L338–369)<br>`src/Merchello/Client/src/api/merchello-api.ts` (L6–60)<br>`src/Merchello/Client/src/shared/presence/presence.context.ts` (L161–178)<br>`src/Merchello/Client/src/product-import-export/contexts/product-import-export-workspace.context.ts` (L194–208)<br>`src/Merchello/Client/src/localization/conditions/multi-language.condition.ts` (L39–41)<br>`src/Merchello.ActionExamples/Client/src/panels/*.element.ts` (all 7 panels)<br>`src/Merchello.ActionExamples/Client/src/utils/store-headers.ts` | In 19.0.0 `getOpenApiConfiguration()` returns `{ base, credentials: 'include', token: async () => undefined }`. Calling `token()` logs an `UmbDeprecation` warning **on every call** (no de-dupe; removal in Umbraco 21); reading `base`/`credentials` does not warn. `getLatestToken()` and the other token members are gone (Merchello uses none). An unmodified client still authenticates once BC-1 is in, because no `Authorization` header is sent and the cookie rides along. Fix it for `4.0.0` anyway: the warning fires on every Merchello request and hub connect, and the Phase 6 gate is zero deprecation warnings. Stop passing `token`, drop `Authorization: Bearer` and SignalR `accessTokenFactory`, and change `isApiAuthReady()` **in the same commit** (it returns `false` as soon as `token` stops being a function). Guard `multi-language.condition.ts` with `isApiAuthReady()`. No other token/auth usage exists in either client (all 15 backoffice `fetch` calls go through `merchello-api.ts`). |
| **BC-4** | **Removed 4-arg `BlockEditorConverter.ConvertToElement`; new RTE block markup** (Umbraco PR `#24015`/`#24177`/`#24285`, `#23195`/`#23870`) | **MUST FIX (compile break + render break)** | `src/Merchello/Services/RichTextRenderer.cs` (L187–195, L217–223, block regex at L314–316) | (1) Two `CS7036` errors: pass `owningPropertyCulture: null` as the 5th argument, delete both `#pragma warning disable CS0618` blocks and the stale comment at L187. (2) Umbraco 19 writes `<umb-rte-block data-key="…" data-content-key="…">`. Merchello's regex only tolerates an optional `class` before `data-content-key` and expects it last, so **any block re-saved in 19 stops rendering** *(read, not run)*. Loosen it to accept arbitrary attributes in any order (mirror Umbraco's `RichTextParsingRegexes.BlockRegex`) and unit-test both attribute orders. (3) The renderer resolves local block content only, so a reusable **Library** block renders nothing. For `4.0.0` confirm that it degrades silently (no exception) and document it as a known limitation; support is `4.1+`. |
| **BC-5** | **New `IPublishedElement.OwningContentId`** (Umbraco PR `#22448`/`#23753`) | **NO ACTION (optional assertion)** | `src/Merchello/Models/MerchelloPublishedElement.cs`<br>`src/Merchello/Services/MinimalPublishedElement.cs`<br>`src/Merchello/Models/MerchelloPublishedProduct.cs`<br>`src/Merchello/Models/MerchelloCheckoutPage.cs` | `int? OwningContentId => null;` is a **default interface member**, so nothing fails to compile and `null` is the right value for Merchello's types. `Parent`/`Children`/`ChildrenForAllCultures` left `IPublishedContent` in Umbraco 18, not 19; Merchello's copies are plain public members, so leave them (removing them breaks host views). `IPublishedContent.UrlSegment` is obsolete with removal in Umbraco 20: note it for `5.x`. |
| **BC-6** | **`UmbContentWorkspaceContext` new members** (Umbraco PR `#24022`, `#24222`) | **VERIFY (runtime only)** | `src/Merchello/Client/src/products/contexts/products-workspace.context.ts` (L64) | `MerchelloProductsWorkspaceContext` only `implements UmbRoutableWorkspaceContext` and duck-types the content context via `IS_CONTENT_WORKSPACE_CONTEXT = true`, so `tsc` cannot flag anything. Umbraco 19 adds `initHook`, `incomingDataHook`, `nameWriteGuard`, `isWritableVariant()`, `getIsWritableVariant()`, a required `variantOptionsManager` on the base, and `variantOptions` may now emit `undefined`. Core consumers that resolve a content workspace generically (block editors, RTE, dynamic-root resolver) only touch `structure.*`, `getIsNew()` and `getUnique()`, which exist. Umbraco.AI 19's consumers were not checked: run Scenario D with DevTools open and implement, to the 19.0.0 contract, whichever member produces a `TypeError`. |
| **BC-7** | **Property editor splits: server schema aliases** (Umbraco PR `#23853`/`#24568`/`#23470`) | **MUST FIX** | `src/Merchello/Factories/MerchelloPublishedElementFactory.cs` (L124–133, alias at L128)<br>`src/Merchello.Site/umbraco/models/*.generated.cs` (13 files)<br>`src/Merchello.Site/uSync/v19/` | `Constants.PropertyEditors.Aliases.DropDownListFlexible` is obsolete (the one `CS0618`; removal in Umbraco 21): use `MultipleDropDown` (same alias string, `Umbraco.DropDown.Flexible`). Umbraco's upgrade migrations move non-multiple data types to `Umbraco.DropDown.Single`, `Umbraco.MediaPicker.Single` and `Umbraco.UrlPicker.Single` (stored value shapes are unchanged), so an Element Type on a `ProductRoot` arrives with the new alias: `NormalizeSourceValues()` must treat `SingleDropDown` like the flexible dropdown. Unit-test all three single editors. Regenerate the ModelsBuilder files (stamped `17.0.2`) and regenerate `uSync/v19/` cleanly (Phase 3.6); do **not** copy `uSync/v18/DataTypes/*`. |
| **BC-8** | **Central package pins that block restore on `net11.0`** (.NET 11 / EF Core 11) | **MUST FIX (restore blocker)** | `src/Directory.Packages.props` (both `UmbracoCmsPackageVersion` lines, L8–9; pins; stale comments at L15, L25, L30, L36, L41)<br>`src/Merchello.Core/Merchello.Core.csproj` (L28)<br>`src/Merchello.Site/Merchello.Site.csproj` | `CentralPackageTransitivePinningEnabled` is on, so stale pins are hard errors. **Remove:** `Microsoft.OpenApi 2.11.0`; the `10.0.16` pins for `Microsoft.Extensions.Identity.Core`, `System.Security.Cryptography.Pkcs`, `System.Security.Cryptography.Xml` (all `NU1109` if left); the dead `SQLitePCLRaw.lib.e_sqlite3 2.1.14` pin; optionally `MessagePack 3.1.12` (Umbraco 19 already requires it). **Bump:** `Microsoft.CodeAnalysis.CSharp 5.0.0 → 5.9.0` and `Microsoft.CodeAnalysis.Analyzers 3.11.0 → 5.9.0` (EF Core Design `11.0.1` needs them); `Microsoft.Bcl.Cryptography 10.0.16 → 11.0.1`. **Do not remove the `Microsoft.Bcl.Cryptography` pin:** without it `10.0.2` arrives through `Microsoft.IdentityModel.Tokens` and raises `NU1903` (GHSA-jhxf-6qff-p2jg, high), and removing the pin while the versionless reference in `Merchello.Core.csproj` remains is `NU1010`. **Keep:** `OpenTelemetry.Api 1.21.0` (otherwise `1.1.0` arrives via WorkflowCore with `NU1902`) and `PDFsharp 6.2.4`. Neither `NU1510` nor `CS9137` occurs (Merchello has no explicit shared-framework package references and never calls `AddOpenApi` itself). |
| **BC-9** | **`.NET 11` exact `double`/`float` → `decimal` conversion** (.NET 11, no compat switch) | **MUST FIX** | `src/Merchello.Core/Customers/Services/SegmentCriteriaEvaluator.cs` (**L209**, L394–395)<br>`src/Merchello.Core/Tax/Handlers/TaxTransactionLifecycleHandler.cs` (L1422)<br>12 × `Convert.ToDecimal(x.UnwrapJsonElement())` call sites | Confirmed by probe: `(decimal)1.65` is `1.65` on .NET 10 and `1.6499999999999999111821580300` on .NET 11; `(decimal)(0.1+0.2)` becomes `0.3000000000000000444089209850`. It also covers `Convert.ToDecimal(double)`, `float`, and `Convert.ChangeType`. **Real risk:** L209, `(decimal)invoiceStats.Sum(x => x.Amount)`, a `double` sum that feeds `TotalSpend` and is then compared by segment criteria: sum as `decimal`, or convert through one helper. **Low risk:** the two cited sites and the `UnwrapJsonElement()` sites (JSON numbers already unwrap via `GetDecimal()`; only an in-memory boxed `double` reaches them). Route every remaining floating-point input through one helper that parses `dbl.ToString("G15", InvariantCulture)` (`"G7"` for `float`), which is Microsoft's documented mitigation, and add a `1.65d` regression test. The 5 `(decimal)Math.Pow(10, n)` sites are safe. |
| **BC-10** | **Config keys & `launchSettings.json`** (Umbraco PR `#24022`/`#22427`) | **CLEANUP (with one upgrade trap)** | `src/Merchello.Site/appsettings.json` (L23)<br>`src/Merchello.Site/Properties/launchSettings.json`<br>`scripts/prepare-starter-template.ps1` (L198–200)<br>`.github/workflows/release.yml` (L273–275) | `AllowEditInvariantFromNonDefault` is **not removed** in 19.0.0: it is obsolete (removal in Umbraco 22) and is still read **once**, by the upgrade migration `AddHasAccessToInvariantForVariantToUserGroup`. With `true`, every existing user group is granted the new "edit shared content" permission; without it, only admin, all-language and default-language groups are. **On an upgrade, keep the key through the first Umbraco 19 boot, then remove it.** Removing it from `Merchello.Site` / the fresh starter template is fine. Unknown keys are ignored, never fatal. `MacroErrors` is read by neither 18 nor 19: remove it from the emitted `appsettings.Development.json` in both files, on `v17/main`, and merge forward. Move the Kestrel profile (`Umbraco.Web.UI`) ahead of `IIS Express`; keep the profile name so the template rename to `Merchello.Site.Web` still works (Umbraco's own template now calls it `Kestrel`). |
| **BC-11** | **uSync 19: `uSync/v19` folder, own section, no legacy import** (uSync PR `#1156`/`#1164`/`#1161`) | **MUST FIX** | `src/Merchello.uSync/Models/MerchelloUSyncOptions.cs` (L14)<br>`src/Merchello.uSync/Services/Interfaces/IMerchelloUSyncService.cs`<br>`src/Merchello.uSync/Services/MerchelloUSyncService.cs`<br>`src/Merchello.Tests/uSync/MerchelloUSyncLifecycleHandlerTests.cs`<br>`src/Merchello.Tests/Audit/AuditSecurityAndGiftCardRegressionTests.cs`<br>`src/Merchello.Site/uSync/v19/`<br>`src/Merchello.Site/Shared/Services/StarterSiteSetupContributor.cs` (L28–29, L50, L76, L116, L129, L184)<br>`src/Merchello.Core/Settings/Services/StoreSetupService.cs` (L117, L368, L379, L431, L522)<br>`src/Merchello/Client/src/section/components/overview-dashboard.element.ts` (L396)<br>`src/Merchello/Client/src/localization/dictionaries/*/shell.json` (L124 in `en`, ×28) | Change the default `FolderPath` from `"uSync/v18/Merchello"` to `"uSync/v19/Merchello"`; update tests and doc comments. uSync 19 **ignores `uSync/v18/`**: on first boot of an empty site it exports the blank database into a new `uSync/v19/`, and its Migrate-tab copy backs up then **replaces** an existing `v19` folder. Regenerate `src/Merchello.Site/uSync/v19/` (Phase 3.6) and delete `uSync/v18/`. The Setup Wizard's starter-storefront auto-install (commit `253f84cf`) compiles unchanged against uSync 19 but needs `Content/home.config` and the two hardcoded content keys (contributor L28–29, L184) to survive the regeneration, or it reports "not available". uSync now lives in its own top-level section, so every hardcoded **"Settings > uSync"** string is wrong on 19: reword them version-neutrally ("the uSync dashboard") once on `v17/main` and merge forward, so 28 dictionaries do not diverge per branch. |
| **BC-12** | **Conditions `permitted` default & `supportsVariantChange` removed** (Umbraco PR `#24189`/`#24222`) | **VERIFY (browser QA only)** | `src/Merchello/Client/src/**/conditions/*.condition.ts` (4 files)<br>`src/Merchello/Client/src/property-editors/**/*.element.ts` (6 files)<br>`src/Merchello/Client/src/automate/components/*-property-editor.element.ts` (5 files) | **Conditions need no change:** all 4 assign a boolean synchronously in the constructor. (`permitted` now starts `undefined`, an extension is permitted only when every condition is `=== true`, and the first `permitted = false` now fires `onChange`.) **Editors:** `supportsVariantChange` is used nowhere in either client, but `umb-property` no longer re-creates the editor element on a variant switch, so editors must react to `value`/`config` changing in place. The 5 pickers with `_selection` (collection, filter-group, filter-value, product, product-type) already have a `value` setter with a request-id race guard; the Google Shopping category picker holds transient suggestion state; the 5 Automate dropdowns bind `this.value` directly. Verify by switching culture variants repeatedly (Phase 6.2 item 7). |
| **BC-13** | **User Group new members** (Umbraco PR `#23906`/`#24022`/`#24314`) | **VERIFY (low risk)** | `src/Merchello/Composers/EnsureAdminSectionAccessHandler.cs`<br>`src/Merchello/Composers/EnsureMerchelloPermissionsHandler.cs`<br>`src/Merchello/Composers/MerchelloUserGroupPrivilegeGuardHandler.cs`<br>`src/Merchello/Upgrade/WebUpgradeEnvironmentInspector.cs` | Handlers and all `Mock<IUserGroup>`/`Mock<IReadOnlyUserGroup>`/`Mock<IUser>` tests compile unchanged (`HasAccessToInvariantForVariant` is a default interface member). On a fresh install the admin group keeps the new permission and blueprint start nodes after Merchello's `UpdateAsync`. `UpdateAsync` now rejects a non-existent blueprint start node. Still to verify on **upgraded** groups in Scenarios E/F. |
| **BC-14** | **`.NET 11` runtime async** (Umbraco PR `#23955`/`#24109`) | **MUST DO: opt in, then verify** | `src/Directory.Build.props`<br>`src/Merchello.Core/Shared/Services/HostedServiceRuntimeGate.cs` (L21–29)<br>`src/Merchello.Tests/Shared/HostedServiceRuntimeGateTests.cs`<br>8 other `ExecutionContext.SuppressFlow()` sites: the 5 picker value converters, `WebhookService.cs` (L642), `DiscountService.cs` (L1221), `AtomicRateLimiter.cs` (L27) | Umbraco 19 is compiled with runtime async, so every Umbraco 19 site already runs that code; Merchello `4.x` opts in too (Phase 2 step 2). Verified in the trial: the switch needs no `EnablePreviewFeatures`, it takes effect (`Merchello.Core.dll` 18.5 MB → 13.9 MB; state-machine types 3,961 → 32), and the full xUnit suite gives identical results with it on. It is still a preview feature with three open runtime issues, so deal with each one explicitly. **(1) `dotnet/runtime#122052`** (`ExecutionContext.SuppressFlow()` may not be honoured). Merchello has 9 `SuppressFlow` sites guarding its `AsyncLocal` EF Core scope and store context. Eight wrap `Task.Run` or `new Timer`, where the BCL captures the context itself, so they do not depend on how Merchello is compiled. The ninth, `RunIsolatedAsync`, calls an async delegate directly and is used by every background job. A probe on runtime `11.0.1` showed **identical isolation with runtime async on and off** for all three patterns (after `Task.Yield`, `Task.Delay`, a nested `async` call, a `ValueTask` and file I/O), and `RunIsolatedAsync_DoesNotFlowAsyncLocalAcrossAsyncBoundary` passes. Extend that test to those await kinds so a runtime regression fails CI. Optional hardening: start the delegate with `Task.Run` inside the suppressed region, which also isolates the synchronous prefix (today it still sees the caller's context, on .NET 10 as well). **(2) `#137356`** (Tier-0 JIT can lose a live local across an `await` and resume with `null`; reported on Windows x64, order-sensitive, milestone 12.0.0). It cannot be audited by pattern: treat an unexplainable `NullReferenceException` straight after an `await` as a suspect, re-test on the latest .NET 11 servicing runtime, and use the fallback in Section 5. **(3) `#133619`** (a callee's context is visible inside the caller's exception filter): grep for `catch (...) when (...)` filters that read `IStoreContext`, an ambient scope or `HttpContext`. Also: stack traces lose their `MoveNext` frames, so check nothing parses or snapshot-tests them. **Build trap:** changing `<Features>` does not trigger an incremental recompile; always clean-rebuild after touching it, or you test the old state-machine binaries. |
| **BC-15** | **Umbraco Search replaces core Examine** (Umbraco PR `#23321`/`#23911`) | **NO BREAKING IMPACT** (`4.1+` opportunity) | *(Merchello has zero Examine references; `LuceneSearchProvider` is pure C#)* | Examine now lives only in `Umbraco.Cms.Search.Provider.Examine`. Confirm build/runtime works with the built-in `Settings > Search` dashboard. Umbraco's upgrade guide asks sites to rebuild search indexes after upgrading; repeat that in the Merchello upgrade docs. Defer `UmbracoSearchProvider` and Backoffice Global Search integration to `4.1+`. |
| **BC-16** | **Umbraco.AI 19, Umbraco.Automate 19, Umbraco Deploy 19** | **VERIFY (behaviour, not compile)** | `src/Merchello.AI/`, `src/Merchello.Automate/`, `src/Merchello.Deploy/` | All three compile with zero changes and the `Umbraco.Automate.Testing 19.0.0` tests pass. Behaviour changes to check: **Umbraco.AI 19 makes knowledge sets opt-in per agent and prompt.** On a fresh install `MerchelloKnowledgeSet` is no longer exposed automatically (upgrades get a one-time grant): verify in Scenario D and document the opt-in step. **Umbraco.Automate 19:** the removed config keys (`Automate:Enabled`/`Governance`/`StatementTimeout`) are not used by Merchello; a picker's minimum item count **no longer makes it required**, so an empty picker can be saved and only fail when the automation runs. Confirm each Merchello action that uses one of the 5 pickers rejects an empty value with a clear error. `Merchello.Deploy` has no `Umbraco.Deploy.*` reference. |
| **BC-17** | **Pre-flight CLI upgrade scanner & package manifest fallback** | **MUST UPDATE** | `scripts/upgrade-v1-to-v2.ps1` (L149–163)<br>`src/Merchello/Composers/MerchelloPackageManifestReader.cs` (L68) | Script: make `$major -eq 18` report `UMBRACO_18_USE_V3` and `$major -ge 19` report `UMBRACO_19_USE_V4` ("Use Merchello 4.x for Umbraco 19"). **Do this once on `v17/main` in Phase 0** and merge forward; do not edit it again on `v19/main`. Manifest reader: change the fallback version (currently `"2.0.0"`) to `"4.0.0"` on `v19/main` only. |
| **BC-18** | **Property editor UI splits: client aliases and config** (Umbraco PR `#23853`/`#24568`/`#23470`) | **MUST FIX (runtime only; invisible to `tsc`, tests and build)** *(read, not run)* | `src/Merchello/Client/src/products/components/product-detail.element.ts` (dropdown ×4, integer/decimal ×2, media picker L2416)<br>`…/products/components/variant-feed-settings.element.ts` (dropdown ×1)<br>`…/products/components/variant-basic-info.element.ts` (integer/decimal ×3)<br>`…/products/modals/create-product-modal.element.ts` (dropdown ×2, integer/decimal ×1)<br>`…/products/modals/option-editor-modal.element.ts` (dropdown ×2)<br>`…/settings/components/store-configuration-tabs.element.ts` (dropdown ×4, integer/decimal ×14, media picker L1666, L1988)<br>`…/property-editors/dropdown-layout/manifest.ts` + `dropdown-layout.property-context.ts`<br>`…/property-editors/` manifests for collection, filter-group, filter-value, product (×2) and product-type pickers<br>`src/Merchello.Automate/Configuration/MerchelloAutomateConstants.cs` (L28, used by 12+ action settings) | The old aliases still exist but changed meaning, so nothing errors. (1) `Umb.PropertyEditorUi.Dropdown` is now **always multi-select**; every single-select use must move to `Umb.PropertyEditorUi.Dropdown.Single` (confirm at each site whether the new UI emits a string or a one-item array), and the dropdown-layout extension must also target the new alias / `umb-property-editor-ui-single-dropdown` tag. (2) `Umb.PropertyEditorUi.MediaPicker` ignores `multiple`: use `Umb.PropertyEditorUi.MediaPicker.Single` or `validationLimit { max: 1 }` (the two Store Settings uses already pass `validationLimit`; `product-detail.element.ts` L2416 passes only `multiple: false`). (3) Integer and Decimal UIs read `validationRange { min, max }`; plain `min`/`max` config is **silently ignored**, so every numeric field loses its bounds until converted. Fix by grep for the three aliases, then verify each field in Phase 6. |
| **BC-19** | **EF Core 11 API and behaviour changes** (EF Core 11) | **MUST FIX (1 compile) + VERIFY** | `src/Merchello.Tests/Data/DualProviderMigrationParityTests.cs` (L198)<br>`src/Merchello.Core.SqlServer/SqlServerMigrationProviderSetup.cs` (L17) + the SQL Server factory and migration provider<br>`src/Merchello.Core/Accounting/Factories/InvoiceFactory.cs` (L174–175), `InvoiceService.cs`, `InvoiceEditService.cs`, draft orders | (1) `IIndex.Properties` elements are now `IPropertyBase` (`CS1061`): use `index.Properties[0] is IProperty { IsNullable: true }`. (2) Both providers call `MigrateAsync()` with `PendingModelChangesWarning` **not** suppressed, so any EF 11 model drift throws at startup. There is none today; make it a permanent gate (Phase 4). (3) Per the EF Core 11 breaking-change list, assigning **one owned instance to two navigations now throws**: audit every Billing/Shipping address assignment on `Invoice` and `DraftOrder` for shared instances and add a "ship to billing address" integration test. (4) The SQL Server provider's default compatibility level is now `160` (SQL Server 2022); Merchello calls `UseSqlServer` without `UseCompatibilityLevel`. Either set it explicitly to match the oldest SQL Server Merchello supports, or document SQL Server 2022 as the `4.x` minimum, and run Scenario H on that oldest version. (5) Split queries now throw `DbQueryConcurrencyException` on concurrent modification (Merchello uses `SplitQuery` globally): covered by the Scenario H concurrency check. |
| **BC-20** | **xUnit `[InlineData]` double literals bound to `decimal` parameters** (.NET 11) | **MUST FIX (4 failing tests)** | `src/Merchello.Tests/Accounting/InvoiceDiscountCalculationTests.cs` (2)<br>`src/Merchello.Tests/Checkout/Extensions/TaxInclusiveDiscountDisplayTests.cs` (1)<br>`src/Merchello.Tests/Payments/MultiCurrencyEnterpriseAuditTests.cs` (1)<br>about 81 `[InlineData]` rows with fractional literals across the suite (also `CheckoutDeepAuditRegressionTests.cs`) | On .NET 11 the expected value arrives as `2.3999999999999999111821580300m` while production correctly returns `2.40m`. The other rows still pass but now run with slightly wrong inputs, which weakens them silently. Convert every fractional `[InlineData]` value bound to a `decimal` parameter to a string parsed with `InvariantCulture`, or to `MemberData`/`TheoryData` with `m` literals. This is valid on .NET 10 too: **do it on `v17/main` in Phase 0** and merge forward. |
| **BC-21** | **Cookie sessions and Merchello's raw `fetch`** (Umbraco PR `#23484`) | **VERIFY (security + UX)** *(read, not run)* | `src/Merchello/Client/src/api/merchello-api.ts`<br>all backoffice controllers under `src/Merchello/Controllers/` | (1) **CSRF posture:** Umbraco 19 adds no antiforgery token. The auth cookie (`UMB_UCONTEXT`, `HttpOnly`, `SameSite=Strict` by default, `Secure` when `Global:UseHttps`) is the only CSRF defence for Merchello's cookie-authenticated endpoints, refunds included. Grep backoffice controllers for state-changing `[HttpGet]` actions and convert any to `POST`/`PUT`/`DELETE` (a host that sets `AuthCookieSameSite=Lax` exposes GETs). Never recommend `AuthCookieSameSite=None` outside development. (2) **Session keep-alive:** the server renews the cookie on every authenticated request, but the client only slides its timeout clock when Umbraco's own interceptor reports activity. Merchello's raw `fetch` reports neither activity nor `401`s, so a merchant working only in Merchello screens may get Umbraco's timeout dialog while active. Test with a short `Umbraco:CMS:Global:TimeOut` (Phase 6.1). If it reproduces, consume the auth signaller context from `@umbraco-cms/backoffice/resources` and call `signalActivity()` on successful responses and `requestTimeout()` on `401` (confirm the export names against the installed 19.0.0 typings). (3) **External deep links:** `?mcpAuthorize=` links arrive from another site, where a `Strict` cookie is not sent on the first request: covered in Phase 6.2. |
| **BC-22** | **`.NET 11` runtime behaviour sweep** (.NET 11) | **VERIFY** | `src/Merchello.Core/`: `DigitalProductService.cs` (L677), `SftpClientWrapper.cs` (L114), `GiftCardFactory.cs` (L68), `AmazonPayPaymentProvider.cs` (L1067), `BraintreePaymentProvider.cs` (L1402, L1873), `KustomPaymentProvider.cs` (L1293), `GoogleAutoDiscountService.cs` (L416), `UcpCatalogService.cs` (L1063), `JwkThumbprintHelper.cs` (L159), `UpgradeAssistantService.cs` (L2180)<br>every `BackgroundService` | (1) **Canonical Base64:** `Convert.FromBase64String("QR==")` (non-zero unused trailing bits) throws on .NET 11 and was accepted on .NET 10; whitespace is still fine. Standard encoders emit canonical output, so the risk is hand-typed merchant secrets: confirm the listed decode sites that take merchant input fail with a clear message, not a 500. Host sites must also check Umbraco's own `Umbraco:CMS:Imaging:HMACSecretKey` (Merchello has no such key). (2) A failed `BackgroundService` now makes `IHost.RunAsync`/`StopAsync` throw: confirm every Merchello hosted job has a top-level catch in `ExecuteAsync`. (3) `Math.Round(double, digits)` is now correctly rounded (`655.925 → 655.92`, was `655.93`); the `decimal` overloads are unchanged. Grep for `Math.Round` on `double`. (4) `Uri`/`UriBuilder.Host` validation is stricter; the full suite passes, so no known hit. |
| **BC-23** | **Toolchain pinning** | **RECOMMENDED** | `global.json` (new, per branch)<br>`.github/workflows/ci.yml`, `release.yml`<br>docs and scripts using `dotnet new install <id>::<version>` | (1) No branch has a `global.json`, so any machine or runner with SDK 11 installed already compiles `v17/main` and `v18/main` with the .NET 11 compiler, which folds constant `(decimal)1.65`-style casts the new way even for `net10.0`. No such literal exists in `src/` today; a per-branch `global.json` (`10.0.x` on v17/v18, `11.0.1xx` on v19, `rollForward: latestFeature`) keeps it that way. (2) While editing the workflows, move `actions/setup-dotnet` and `actions/setup-node` to their current Node 24-based majors. (3) SDK 11 prints a deprecation notice for `::` in `dotnet new install`; `@` works on SDK `10.0.4xx` and `11` (`dotnet new install Umbraco.Templates@19.0.0`). |

---

## 3. Execution Runbook: Step-by-Step Phases

Execute Phases 0 through 8 in order. Do **not** skip verification gates between phases.

### Phase 0: Pre-Flight Fixes, Environment & Branch Sync

1. **Verify local toolchain:**
   ```powershell
   dotnet --list-sdks   # Must include 11.0.1xx (e.g., 11.0.101) AND 10.0.x for v17/v18 maintenance
   dotnet --list-runtimes | Select-String "Microsoft.AspNetCore.App 11"   # Must be 11.0.1 or later
   node -v              # Must be >= v24.13.0
   npm -v               # Must be >= 11
   git status           # Must be clean
   ```
2. **Land the shared pre-requisites on `v17/main` first** (each is valid on .NET 10 and merges forward cleanly):
   - **BC-20:** convert the fractional `[InlineData]` rows bound to `decimal` parameters; run the suite.
   - **BC-17:** update `scripts/upgrade-v1-to-v2.ps1` (`UMBRACO_18_USE_V3` / `UMBRACO_19_USE_V4`).
   - **BC-10:** remove `"MacroErrors": "Throw"` from the emitted `appsettings.Development.json` in `scripts/prepare-starter-template.ps1` (L198–200) and `.github/workflows/release.yml` (L273–275).
   - **BC-11:** reword the hardcoded "Settings > uSync" strings version-neutrally (C#, `overview-dashboard.element.ts`, all 28 `shell.json` dictionaries; keep the localization parity test green).
   - **CI:** add `v19/main` to `on.push.branches` and `on.pull_request.branches` in `.github/workflows/ci.yml`.
   - **BC-23 (if adopted):** add `global.json` pinned to `10.0.x`.
3. **Sync `v17/main` and `v18/main`** so `v19/main` starts with 100% of latest fixes (including commit `5151f9d3` QA fixes, the `253f84cf` starter-storefront auto-install, 28-language parity, and all 23 EF Core migrations):
   ```powershell
   git fetch origin --prune --tags
   git checkout v17/main; git pull origin v17/main
   git checkout v18/main; git pull origin v18/main
   git merge v17/main   # Resolve the per-branch files listed under "Where an edit lands"
   dotnet test src/Merchello.Tests/Merchello.Tests.csproj
   git push origin v18/main
   ```

---

### Phase 1: Cut `v19/main` Branch & Configure Tri-Branch CI/CD

1. **Create `v19/main` directly from `v18/main`** (never from `v17/main`: `v18/main` already carries Umbraco 18's `IEFCoreScope<T>`, `AddBackOfficeOpenApiDocument`, `ContentFinderByUrl`, `MerchelloPublishedElement`, `MerchelloVariantPublishedProperty`, `IDocumentUrlService`, and tree `totalBefore`/`totalAfter` changes):
   ```powershell
   git checkout v18/main
   git checkout -b v19/main
   ```
2. **Update `.github/workflows/ci.yml` on `v19/main`:**
   - `node-version: 24` (was `22`) and `dotnet-version: 11.0.x` (was `10.0.x`).
   - Also build `src/Merchello.ActionExamples/Client` in `client-tests` (optional, but it catches ActionExamples TypeScript regressions in CI).
3. **Update `.github/workflows/release.yml` on `v19/main`:**
   - `inputs.version.description`: `"Version to release (example: 2.0.0, 3.0.0, 4.0.0, or 4.0.0-rc.1)"`
   - `inputs.ref.description`: `"Git ref to release from (example: v17/main, v18/main, or v19/main)"`
   - `inputs.ref.default`: `"v19/main"`
   - Both `validate-and-test` and `publish-nuget` jobs: `node-version: 24`, `dotnet-version: 11.0.x`.
   - Keep the exact 10-package publish order (`Core` → `Core.Sqlite` → `Core.SqlServer` → `Testing` → `Merchello` → `AI` → `Automate` → `uSync` → `Deploy` → `StarterSite`) via NuGet Trusted Publishing (`user: leen3o`).
   - Nothing in the workflow ties the version major to the ref (the version regex accepts any semver), so the operator must pair `4.x` with `v19/main` by hand (Phase 8).
4. **If BC-23 is adopted:** change `global.json` on `v19/main` to `11.0.100` with `rollForward: latestFeature`.

---

### Phase 2: Upgrade Target Frameworks, Central Packages, Project Files & npm

1. **Retarget all 13 non-analyzer `.csproj` files from `net10.0` to `net11.0`:**
   - `src/Merchello/Merchello.csproj`
   - `src/Merchello.Core/Merchello.Core.csproj`
   - `src/Merchello.Core.Sqlite/Merchello.Core.Sqlite.csproj`
   - `src/Merchello.Core.SqlServer/Merchello.Core.SqlServer.csproj`
   - `src/Merchello.AI/Merchello.AI.csproj`
   - `src/Merchello.Automate/Merchello.Automate.csproj`
   - `src/Merchello.uSync/Merchello.uSync.csproj`
   - `src/Merchello.Deploy/Merchello.Deploy.csproj`
   - `src/Merchello.Testing/Merchello.Testing.csproj`
   - `src/Merchello.ActionExamples/Merchello.ActionExamples.csproj`
   - `src/Merchello.Site/Merchello.Site.csproj`
   - `src/Merchello.StarterSite.Template/Merchello.StarterSite.Template.csproj`
   - `src/Merchello.Tests/Merchello.Tests.csproj`
   - **DO NOT touch** `src/Merchello.ArchitectureAnalyzers/Merchello.ArchitectureAnalyzers.csproj` (MUST remain `netstandard2.0`). Its Roslyn dependency moves to `5.9.0` via the central pin; SDK `11.0.101` ships Roslyn `5.12`, so the analyzers still load.
2. **Update `src/Directory.Build.props`:**
   - Change default dev version: `<Version Condition="'$(Version)' == ''">4.0.0-dev</Version>`
   - Opt in to `.NET 11` runtime async, as Umbraco 19 does (BC-14; excluded from the Roslyn analyzer project, which targets `netstandard2.0`):
     ```xml
     <PropertyGroup Condition="'$(MSBuildProjectName)' != 'Merchello.ArchitectureAnalyzers'">
       <Features>$(Features);runtime-async=on</Features>
     </PropertyGroup>
     ```
   - **Clean-rebuild after adding it** (`dotnet build src/Merchello.sln --no-incremental`, or delete `bin/` and `obj/`). MSBuild does not recompile when only `<Features>` changes, so an incremental build keeps the old state-machine binaries and every later test silently runs without runtime async.
   - The in-repo `Merchello.Site` picks the switch up from `src/Directory.Build.props`; the generated starter-site template is standalone and does not, which is fine (host projects do not need to opt in).
3. **Update `src/Directory.Packages.props`** (BC-8; this exact set restores with 0 errors and 0 warnings):
   - Update **all five** version lines. There are **two** `UmbracoCmsPackageVersion` lines: L8 (`[18.1.0, 19.0.0)`, for `Merchello.Automate`, `Merchello.uSync` and `Merchello.Tests`) wins for those projects and fails restore if missed.
     ```xml
     <UmbracoCmsPackageVersion Condition="'$(UmbracoCmsPackageVersion)' == '' AND ('$(MSBuildProjectName)' == 'Merchello.Automate' OR '$(MSBuildProjectName)' == 'Merchello.uSync' OR '$(MSBuildProjectName)' == 'Merchello.Tests')">[19.0.0, 20.0.0)</UmbracoCmsPackageVersion>
     <UmbracoCmsPackageVersion Condition="'$(UmbracoCmsPackageVersion)' == ''">[19.0.0, 20.0.0)</UmbracoCmsPackageVersion>
     <UmbracoAiPackageVersion Condition="'$(UmbracoAiPackageVersion)' == ''">[19.0.0, 20.0.0)</UmbracoAiPackageVersion>
     <UmbracoAutomatePackageVersion Condition="'$(UmbracoAutomatePackageVersion)' == ''">[19.0.0, 20.0.0)</UmbracoAutomatePackageVersion>
     <USyncPackageVersion Condition="'$(USyncPackageVersion)' == ''">[19.0.0, 20.0.0)</USyncPackageVersion>
     ```
     (The first line can simply be deleted once both ranges are identical.)
   - EF Core and Roslyn:
     ```xml
     <PackageVersion Include="Microsoft.EntityFrameworkCore.Design" Version="11.0.1" />
     <PackageVersion Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.1" />
     <PackageVersion Include="Microsoft.EntityFrameworkCore.SqlServer" Version="11.0.1" />
     <PackageVersion Include="Microsoft.CodeAnalysis.CSharp" Version="5.9.0" />
     <PackageVersion Include="Microsoft.CodeAnalysis.Analyzers" Version="5.9.0" />
     ```
   - **Transitive security pins:**
     - **Remove** `Microsoft.OpenApi 2.11.0`, the `10.0.16` pins for `Microsoft.Extensions.Identity.Core`, `System.Security.Cryptography.Pkcs` and `System.Security.Cryptography.Xml`, and the dead `SQLitePCLRaw.lib.e_sqlite3 2.1.14` pin. `MessagePack 3.1.12` is now redundant and may go too.
     - **Keep and bump** `Microsoft.Bcl.Cryptography` to `11.0.1`, and keep the direct references in `Merchello.Core.csproj` and `Merchello.Site.csproj`.
     - **Keep** `OpenTelemetry.Api 1.21.0` and `PDFsharp 6.2.4` (MIT licence: never bump to `6.5.0+` AGPL).
     - Update the stale `.NET 10`/`v18` comments at L15, L25, L30, L36 and L41.
   - Verify:
     ```powershell
     dotnet restore src/Merchello.sln                                             # expect 0 errors, 0 warnings
     dotnet list src/Merchello.sln package --vulnerable --include-transitive       # expect none
     ```
4. **Update `src/Merchello.Site/Merchello.Site.csproj` & Starter Site metadata** (the site opts out of central package management, so its versions are inline):
   - `Umbraco.Cms` → `19.0.0` (or the latest `19.0.x` patch released before packing); `uSync` → `19.0.0`; `Microsoft.Bcl.Cryptography` → `11.0.1`.
   - Remove the 30 stale `<_ContentIncludedByDefault Remove="uSync\v17\Content\…" />` entries (L30–59).
   - `src/Merchello.Site/.template.config/template.json` description (`"An Umbraco v19 site..."`).
   - `src/Merchello.StarterSite.Template/Merchello.StarterSite.Template.csproj` description (`"...scaffolds an Umbraco v19 site..."`).
5. **Update frontend npm packages (`@umbraco-cms/backoffice` → `^19.0.0`):**
   - `src/Merchello/Client/package.json` and `src/Merchello.ActionExamples/Client/package.json`.
   - Run `npm install` in both folders. Expect exactly three lockfile changes: `@umbraco-cms/backoffice 18.x → 19.0.0`, `@microsoft/signalr 10.0.0 → 11.0.0`, and an incidental `set-cookie-parser` patch.
   - `npx tsc --noEmit` reports **0 errors and that is not a pass signal**: none of the client breaks are type errors. Drive the client work from these greps instead:
     ```powershell
     # BC-3
     git grep -n -E "getOpenApiConfiguration|accessTokenFactory|Authorization|UMB_AUTH_CONTEXT" -- src/Merchello/Client/src src/Merchello.ActionExamples/Client/src
     # BC-18
     git grep -n -E "Umb\.PropertyEditorUi\.(Dropdown|MediaPicker|Integer|Decimal)" -- src/Merchello/Client/src src/Merchello.Automate
     ```
   - **`npm audit` cannot be clean and must not be "fixed" with `--force`.** Both clients carry the same advisories as `v18/main` (26 in the Merchello client), all from dev tooling (`vitest`, `vite`, `esbuild`) and Umbraco's own peer chain; `npm audit fix --force` would **downgrade `@umbraco-cms/backoffice` to 17.x**. The gate is "no advisory that `v18/main` does not also have". Bumping `vite`/`vitest` is optional and belongs on `v17/main`.

---

### Phase 3: Apply All Umbraco 19 & .NET 11 Code Migrations

Work through each sub-step and update unit/integration tests alongside every code edit.

#### 3.1 Server-Side Backoffice Cookie Auth & SignalR Hubs (BC-1, BC-2)
1. **`src/Merchello/Authorization/MerchelloAuthorizationPolicies.cs`:**
   - Add a helper matching Umbraco 19's `BackOfficeAuthPolicyBuilderExtensions.AddAuthenticationSchemes`:
     ```csharp
     private static void AddBackOfficeAuthenticationSchemes(AuthorizationPolicyBuilder policy)
         => policy.AddAuthenticationSchemes(
             OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme,
             Umbraco.Cms.Core.Constants.Security.BackOfficeAuthenticationType);
     ```
   - Call it in BOTH `SectionAccessMerchello` (L86) and `AddCompositePolicy` (L209).
   - **Add new tests** (no existing test references authentication schemes): assert that EVERY Merchello backoffice policy carries **both** schemes. `BackofficeControllerAuthorizationCoverageTests` is the natural home.
   - Fix the stale "OpenIddict only" comment in `McpProposalsApiController.cs` (L18).
2. **`src/Merchello/Presence/MerchelloPresenceHub.cs` (optional hardening):**
   - `JoinEntity` works unchanged under cookie auth. If you harden it, resolve `IUser` via `authorizationHelper.TryGetUmbracoUser(Context.User, out IUser? authUser)` first and fall back to `GetUserKey()` + `userService.GetAsync(userKey)`.
   - Either way, add a unit test that `JoinEntity` succeeds for a principal carrying an integer `ClaimTypes.NameIdentifier` plus a `sub` GUID claim (the real Umbraco 19 cookie principal).
3. **Audit for state-changing `[HttpGet]` backoffice actions (BC-21):**
   ```powershell
   git grep -n -B1 -A6 "\[HttpGet" -- src/Merchello/Controllers | Select-String -Pattern "Delete|Remove|Update|Create|Send|Run|Execute|Refund|Capture|Void|Toggle"
   ```
   Convert any genuine mutation to a non-GET verb.
4. **Verify `src/Merchello/DataSync/MerchelloDataSyncHub.cs`:** `[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]` now accepts the cookie; per-run RBAC/store checks are exercised in Phase 6.1.

#### 3.2 Backoffice Client Auth Cleanup (BC-3, BC-21)
1. **`src/Merchello/Client/src/entrypoints/entrypoint.ts`:** keep the single `UMB_AUTH_CONTEXT` consumer (one `setApiConfig` call avoids any ordering problem) and stop passing `token`:
   ```typescript
   const { base, credentials } = authContext.getOpenApiConfiguration(); // reading these does not warn; never call token()

   setApiConfig({
     baseUrl: base ?? "",
     credentials: credentials ?? "include",
     storeId: () => getActiveStoreId(),
     isAuthorized: () => authContext.getIsAuthorized(),
   });
   ```
   `isAuthorized` (observable) and `getIsAuthorized()` both still exist in 19; keep the existing subscription that triggers `preloadAuthenticatedCaches()`. Update `entrypoint.test.ts`.
2. **`src/Merchello/Client/src/api/merchello-api.ts`** (same commit as step 1):
   - Default `credentials` to `'include'`.
   - Make readiness depend on the authorization callback, not on `token`:
     ```typescript
     export function isApiAuthReady(): boolean {
       return typeof apiConfig.isAuthorized === 'function' && apiConfig.isAuthorized();
     }
     ```
   - Keep the optional `token` callback for tests and external callers; in backoffice mode it is `undefined` and no `Authorization` header is sent.
   - Update `merchello-api.test.ts` to cover cookie-only mode (`token: undefined`, `credentials: 'include'`, no `Authorization` header, `isApiAuthReady()` false before authorization and true after).
3. **SignalR client contexts (`presence.context.ts` & `product-import-export-workspace.context.ts`):**
   - Remove the token lookup and `accessTokenFactory`; Umbraco's own hub client now passes no token and relies on SignalR's default `withCredentials: true`.
   - Hub URLs are relative today and may stay relative. Neither file has tests: add at least one for the connection options.
4. **Guard `multi-language.condition.ts`:** wrap `getConfiguredLanguages()` in `if (isApiAuthReady()) { ... }` (matching `permission.condition.ts`, `store-mode.condition.ts`, and `multi-store.condition.ts`) to eliminate pre-login `401` noise.
5. **Migrate all 7 `Merchello.ActionExamples` sidebar panels:** `src/Merchello.ActionExamples/Client/src/utils/store-headers.ts` and `panels/{customer,invoice,order,product,product-root,supplier,warehouse}-panel.element.ts`: read `base` from `getOpenApiConfiguration()` (or `UMB_SERVER_CONTEXT.getServerUrl()` from `@umbraco-cms/backoffice/server`), use `credentials: "include"`, and drop the `token` parameter and `Authorization: Bearer` header in `buildMerchelloApiHeaders()`.
6. **Session keep-alive (BC-21):** do not implement speculatively. Run the Phase 6.1 timeout test first; implement the activity signalling only if the timeout dialog appears during active Merchello use.

#### 3.3 `RichTextRenderer` & `MerchelloPublishedElementFactory` (BC-4, BC-5, BC-7)
1. **`src/Merchello/Services/RichTextRenderer.cs`:**
   - L189–195 and L217–223: remove `#pragma warning disable CS0618` / `restore`, pass `owningPropertyCulture: null`, and delete the stale comment at L187.
   - Loosen the `<umb-rte-block>` / `<umb-rte-block-inline>` regex (L314–316) to accept arbitrary attributes in any order around `data-content-key`, and add unit tests for: `data-content-key` only; `data-key` before `data-content-key` (the Umbraco 19 shape); `class` + both attributes.
   - Add a test that a block whose content is not found locally (a Library block) renders nothing and does not throw.
2. **`IPublishedElement.OwningContentId`:** no change required (BC-5). Optionally assert `OwningContentId` is `null` in `src/Merchello.Tests/Models/MerchelloPublishedElementTests.cs`.
3. **`src/Merchello/Factories/MerchelloPublishedElementFactory.cs`:**
   - Replace `DropDownListFlexible` with `MultipleDropDown`.
   - Make `NormalizeSourceValues()` handle `SingleDropDown` (`Umbraco.DropDown.Single`) the same way, and unit-test that persisted values for `SingleDropDown`, `SingleMediaPicker` (`Umbraco.MediaPicker.Single`) and `SingleUrlPicker` (`Umbraco.UrlPicker.Single`) round-trip through `propertyEditor.GetValueEditor().FromEditor(...)`.

#### 3.4 Property Editor UIs, Workspace Context & Conditions (BC-18, BC-6, BC-12)
1. **Property editor UI aliases and config (BC-18):** for every hit of the BC-18 grep in Phase 2 step 5:
   - Single-select dropdowns → `Umb.PropertyEditorUi.Dropdown.Single` (check at each site whether the value now arrives as a string or a one-item array and adjust the read).
   - `dropdown-layout/manifest.ts` + `dropdown-layout.property-context.ts`: also target the new alias and the `umb-property-editor-ui-single-dropdown` tag.
   - `product-detail.element.ts` L2416: `Umb.PropertyEditorUi.MediaPicker.Single` or `validationLimit: { max: 1 }`.
   - Every Integer/Decimal `min`/`max` config → `validationRange: { min, max }` (22 uses in the product and settings screens, plus the picker manifests).
   - `MerchelloAutomateConstants.cs` L28: decide per action setting whether it is single or multi-select.
2. **`products-workspace.context.ts` (BC-6):** no speculative change. Fix only what Scenario D shows.
3. **Conditions (BC-12):** no change. **Property editors (BC-12):** no change expected; verify in Phase 6.2 item 7.

#### 3.5 `.NET 11` Precision, EF Core 11, Runtime Async, Runtime Sweep & Manifest Version (BC-9, BC-19, BC-14, BC-22, BC-17)
1. **`double`/`float` → `decimal` (BC-9):**
   - Fix `SegmentCriteriaEvaluator.cs` L209 so `TotalSpend` is summed as `decimal`.
   - Add one small helper for floating-point inputs (`decimal.TryParse(dbl.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result)`; `"G7"` for `float`) and use it at L394–395, `TaxTransactionLifecycleHandler.cs` L1422, and anywhere a boxed `double` can reach `Convert.ToDecimal`.
   - Add a regression test for `(double)1.65` in `SegmentCriteriaEvaluatorTests`, then re-grep `src/` for any remaining `(decimal)` cast or `Convert.ToDecimal` on a `double`/`float`.
2. **EF Core 11 (BC-19):**
   - Fix `DualProviderMigrationParityTests.cs` L198.
   - If that test class does not already assert it, add a test that `Database.HasPendingModelChanges()` is `false` for both providers.
   - Audit owned Billing/Shipping address assignments for shared instances; add the "ship to billing address" integration test.
   - Decide the SQL Server compatibility level (explicit `UseCompatibilityLevel` vs documented SQL Server 2022 minimum) and apply it in all three `UseSqlServer` call sites.
3. **Runtime async (BC-14):**
   - Extend `RunIsolatedAsync_DoesNotFlowAsyncLocalAcrossAsyncBoundary` in `src/Merchello.Tests/Shared/HostedServiceRuntimeGateTests.cs` so the delegate checks the `AsyncLocal` after `Task.Yield()`, `Task.Delay`, a nested `async` method, a `ValueTask` and real file I/O. All must observe `null`. (This is valid on .NET 10 as well, so it can be added on `v17/main` and merged forward.)
   - Add a `v19/main`-only test (for example `RuntimeAsyncBuildTests`) that proves the shipped assemblies really are runtime-async builds: pick one `async` method in each of `Merchello.Core` and `Merchello`, and assert it has **no** `AsyncStateMachineAttribute` and that `MethodImplementationFlags` includes `0x2000`. (On SDK `11.0.101` a runtime-async method reports flags `0x2008`; a classic one reports `0x8` and carries the attribute.) This catches the incremental-build trap and any future change that drops the switch.
   - Grep for exception filters that read ambient state (`dotnet/runtime#133619`):
     ```powershell
     git grep -n -E "when \(.*(StoreContext|HttpContext|AmbientScope|CurrentStore)" -- "src/*.cs"
     ```
   - Decide on the optional `RunIsolatedAsync` hardening (`Task.Run` inside the suppressed region). If adopted, make it on `v17/main`: the file is shared.
4. **Runtime sweep (BC-22):** check the listed Base64 decode sites, every `BackgroundService.ExecuteAsync` for a top-level catch, and `Math.Round` on `double`.
5. **`src/Merchello/Composers/MerchelloPackageManifestReader.cs`:** change the fallback version (L68) to `"4.0.0"` and verify `MerchelloPackageManifestReaderTests.cs`.

#### 3.6 `Merchello.uSync` & `Merchello.Site` Configuration (BC-10, BC-11)
1. **`src/Merchello.uSync`:**
   - `Models/MerchelloUSyncOptions.cs`: default `FolderPath` → `"uSync/v19/Merchello"`.
   - Update XML doc comments in `IMerchelloUSyncService.cs` & `MerchelloUSyncService.cs`, and the tests in `MerchelloUSyncLifecycleHandlerTests.cs` and `AuditSecurityAndGiftCardRegressionTests.cs`.
2. **`src/Merchello.Site/appsettings.json`:**
   - Remove `"AllowEditInvariantFromNonDefault": true` (fresh databases only; see BC-10 for upgrades).
   - Confirm `"ModelsBuilder": { "ModelsMode": "SourceCodeManual" }` stays explicit: Umbraco 19's default is now `Nothing`.
   - Confirm `"SanitizeTinyMce"` (L17) is still a recognised key on 19, or remove it.
3. **`src/Merchello.Site/Properties/launchSettings.json`:** list `"Umbraco.Web.UI"` (Kestrel) first and `"IIS Express"` second; keep the profile name.
4. **Regenerate `src/Merchello.Site/umbraco/models/*.generated.cs`** (13 files stamped ModelsBuilder `17.0.2`) after the data types are migrated, and confirm the starter views still compile.
5. **Regenerate `src/Merchello.Site/uSync/v19/` cleanly (CRITICAL: do NOT copy `uSync/v18/DataTypes/*`).**
   Umbraco 19 splits data types (`Umbraco.MediaPicker.Single`, `Umbraco.UrlPicker.Single`, `Umbraco.DropDown.Single`, `Umbraco.Label.*`, `Umbraco.Slider.Range`, `validationRange`/`validationLimit`) and renames default data types on new installs. Importing old `uSync/v18/DataTypes/*` onto a fresh Umbraco 19 database **reverts** them. uSync 19 will not read `uSync/v18/` by itself, so the content has to travel through a database upgrade:
   1. **Reference export:** on `v19/main`, boot `Merchello.Site` once on an empty SQLite database with no `uSync/v19/` folder. uSync 19 exports the blank install into `uSync/v19/`. Copy that folder aside as the pristine-defaults reference, then delete it.
   2. **Populated v18 database:** on `v18/main`, boot on a fresh SQLite database, import `uSync/v18/`, stop the site and keep the database file.
   3. **Upgrade it:** on `v19/main`, boot against that database so Umbraco's 18 → 19 migrations split and rename the data types.
   4. **Export:** in the top-level **uSync** section, run a clean full Export into `uSync/v19/`.
   5. **Inspect `uSync/v19/`:**
      - Compare `DataTypes/*` with the reference export. Drop any built-in data type (and `MemberTypes/member.config`) whose alias, name or config differs from the pristine default, unless the starter content needs the customised version (as commit `2b25ef79` did for v18).
      - Keep `Content/home.config` and the two content keys hardcoded in `StarterSiteSetupContributor.cs` (L28–29, L184); the wizard's auto-install depends on them.
      - Confirm `MerchelloCollectionPickerSingle.config`, all Starter Site `ContentTypes/*`, `MediaTypes/*`, `RelationTypes/*`, `Templates/*`, `Languages/*`, `Content/*`, and `usync.config` are present.
      - Delete `src/Merchello.Site/uSync/v18/`.
   6. **Prove it:** on a brand-new empty database, import `uSync/v19/` **both** manually from the uSync section **and** through the Setup Wizard's auto-install. Both must finish with **0 errors** and no data type reverted to a legacy editor.

---

### Phase 4: Automated Build, Analyzer, Security & Local Pack Gate

Run EVERY command below on `v19/main` and confirm **0 errors, 0 unexpected warnings, 100% tests passing**:

```powershell
# 1. Build & test main Backoffice + Checkout + Storefront Widgets frontend
Push-Location src/Merchello/Client
npm ci
npm run build   # runs test:run, build:backoffice, build:checkout, build:widgets (in that order)
Pop-Location
if ($LASTEXITCODE -ne 0) { throw "Merchello Client build/test failed" }

# 2. Build ActionExamples frontend
Push-Location src/Merchello.ActionExamples/Client
npm ci
npm run build
Pop-Location
if ($LASTEXITCODE -ne 0) { throw "ActionExamples Client build failed" }

# 3. Verify unhashed checkout & widget bundles exist
Test-Path src/Merchello/wwwroot/App_Plugins/Merchello/js/checkout/checkout-app.js
Test-Path src/Merchello/wwwroot/App_Plugins/Merchello/css/checkout.css
Test-Path src/Merchello/wwwroot/App_Plugins/Merchello/js/storefront/account-portal.js
Test-Path src/Merchello/wwwroot/App_Plugins/Merchello/js/storefront/mini-cart.js
(Get-ChildItem src/Merchello/wwwroot/App_Plugins/Merchello/js/checkout/adapters/*.js).Count  # expect 11

# 4. Backend restore, vulnerability check, Release build & full xUnit suite
dotnet restore src/Merchello.sln
dotnet list src/Merchello.sln package --vulnerable --include-transitive
dotnet build src/Merchello.sln -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw ".NET Release build failed" }
dotnet test src/Merchello.Tests/Merchello.Tests.csproj -c Release --no-build   # about 22 minutes
if ($LASTEXITCODE -ne 0) { throw ".NET tests failed" }

# 5. EF Core 11 model-drift gate (BC-19): must report no pending changes for BOTH providers.
#    Use dotnet-ef 11.0.1 from a local tool manifest and the same --project / --startup-project /
#    --context arguments that scripts/add-migration.ps1 passes. Do NOT add a migration here.
dotnet ef migrations has-pending-model-changes <SQLite arguments from add-migration.ps1>
dotnet ef migrations has-pending-model-changes <SQL Server arguments from add-migration.ps1>

# 6. Pack all 10 packages into the local NuGet feed for Phase 5 real-world install/upgrade QA
$localVer = "4.0.0-local.1"
$localFeed = Join-Path (Get-Location) "NugetSource"
New-Item -ItemType Directory -Force -Path $localFeed | Out-Null
# Remove only this version: NugetSource/ also holds the 1.x/2.x/3.x local packs used as upgrade baselines.
Remove-Item "$localFeed\*.$localVer.nupkg","$localFeed\*.$localVer.snupkg" -Force -ErrorAction SilentlyContinue

foreach ($proj in @(
  "src/Merchello/Merchello.csproj",
  "src/Merchello.AI/Merchello.AI.csproj",
  "src/Merchello.Automate/Merchello.Automate.csproj",
  "src/Merchello.uSync/Merchello.uSync.csproj",
  "src/Merchello.Deploy/Merchello.Deploy.csproj",
  "src/Merchello.Testing/Merchello.Testing.csproj"
)) {
  dotnet build $proj -c Release /p:Version=$localVer /p:GeneratePackageOnBuild=true
  if ($LASTEXITCODE -ne 0) { throw "Pack failed for $proj" }
}

.\scripts\prepare-starter-template.ps1 -Version $localVer
Copy-Item "src/Merchello.StarterSite.Template/bin/Release/Umbraco.Community.Merchello.StarterSite.$localVer.nupkg" $localFeed -Force

# Verify all 10 .nupkg files exist in NugetSource/ (the six builds also emit Core, Core.Sqlite and Core.SqlServer)
Get-ChildItem $localFeed -Filter "*.$localVer.nupkg" | Select-Object Name
```

> [!WARNING]
> **Stale local package trap:** NuGet caches each package version in `%USERPROFILE%\.nuget\packages`. If you fix something and re-pack under the same `4.0.0-local.1` version, every QA site silently keeps restoring the **old** bits. Bump the suffix on every re-pack (`4.0.0-local.2`, …) and use the new version in the scenarios.

**Checklist Gate before Phase 5:**
- [ ] Zero compile warnings (`CS0618`, `NU19xx`, Roslyn `MERCH*` analyzers).
- [ ] Zero vulnerable packages reported by `dotnet list package --vulnerable --include-transitive`.
- [ ] `npm audit` shows no advisory that `v18/main` does not also have (never `--force`).
- [ ] All Vitest client tests (including 28-language localization parity + `entrypoint.test.ts` + `merchello-api.test.ts` + `storefront-widgets.test.ts`) pass.
- [ ] All xUnit backend tests pass (including the new auth-scheme tests, the RTE block-markup tests, `BackofficeControllerAuthorizationCoverageTests`, `MerchelloPublishedElementTests`, `MerchelloPackageManifestReaderTests`, `UpgradeAssistantServiceTests`, `MerchelloAutomateIntegrationTests`, `MerchelloAIToolAuthorizerTests`, `MerchelloUSyncLifecycleHandlerTests`, `DualProviderMigrationParityTests`).
- [ ] `has-pending-model-changes` is clean for SQLite **and** SQL Server.
- [ ] Runtime async is really on in the Release build: `RuntimeAsyncBuildTests` passes and `Merchello.Core.dll` is roughly a quarter smaller than the `v18/main` build (BC-14).
- [ ] Both greps from Phase 2 step 5 return only intended hits (no `token`, no `accessTokenFactory`, no legacy dropdown / `min` / `max` config).
- [ ] All **10** local `.nupkg` files exist in `NugetSource/`.

---

### Phase 5: Manual Browser QA Matrix: All Fresh Installs & All Upgrade Paths

> [!CAUTION]
> **Umbraco 19 Localhost Cookie Collision Trap (PR `#23484`):** The backoffice auth cookie (`UMB_UCONTEXT` by default) is not port-scoped, so two test sites on `https://localhost:<portA>` and `https://localhost:<portB>` in the same browser profile overwrite each other's session.
>
> **Mandatory Isolation Rule:**
> 1. Run every QA scenario in a clean directory outside the repo (e.g. `C:\Temp\merchello-v19-qa\<scenario>`).
> 2. Set a unique `"Umbraco": { "CMS": { "Security": { "AuthCookieName": "UMB_QA_<SCENARIO>" } } }` in each test site's `appsettings.Development.json` (or test one site at a time in a fresh private window).
> 3. The cookie is `Secure` whenever `Umbraco:CMS:Global:UseHttps` is `true` (the Umbraco default): browse over `https`, or keep `UseHttps: false` as the starter template's development settings do.
> 4. Stop each running `dotnet run` process before moving to the next scenario so SQLite files and ports stay clean.

**One-time QA feed setup** (NuGet walks up the directory tree, so one config serves every scenario):
```powershell
$qaBase = "C:\Temp\merchello-v19-qa"
New-Item -ItemType Directory -Force -Path $qaBase | Out-Null
Push-Location $qaBase
dotnet new nugetconfig
dotnet nuget add source "c:\Projects\Merchello\NugetSource" --name MerchelloLocal --configfile nuget.config
Pop-Location
```

Use a real browser (with DevTools Console + Network open on every page) or the built-in browser agent to walk through **all 8 scenarios (A–H)** below. Capture screenshots of any UI glitch or anomaly. On every first boot, also read the log: the trial port logged `no such table: merchelloStores` / `no such column: m.AllowedUserGroupKeysJson` errors from Merchello services when requests arrived while migrations were still running. Boot `v18/main` the same way once to learn whether that is pre-existing noise or a 19 regression.

#### Scenario A: `src/Merchello.Site` Direct Dev Run (SQLite, Fresh DB + uSync v19 + Seed Data)
- **Setup:** Delete `src/Merchello.Site/umbraco/Data/*.sqlite.db*`, set `Merchello:InstallSeedData = true` in `appsettings.Development.json`, run `dotnet run --project src/Merchello.Site`.
- **Manual Browser Verification:**
  - [ ] Complete Umbraco 19 installer (SQLite) → logs into Backoffice cleanly via cookie auth.
  - [ ] **uSync** appears as its own top-level section for Administrators → **Import** `uSync/v19/` → **0 errors**, all Content Types, Data Types (`MerchelloCollectionPickerSingle`), Templates, and Storefront Content nodes created.
  - [ ] Open **Merchello** section → **Setup Wizard** launches → test **Simple Mode** vs **Advanced Mode** selection, set store name/currency/tax/shipping, install Sample Data on Step 5.
  - [ ] **Repeat on a second fresh database without importing uSync first:** let the Setup Wizard (and the Getting Started checklist) **auto-install the starter storefront**; confirm it succeeds and that no on-screen text still says "Settings > uSync".
  - [ ] Open Storefront `/` → verify Hero, Category cards (`IDocumentUrlService`), Product cards, live `<merchello-product-search>`, `<merchello-country-switcher>`, `<merchello-mini-cart>`.
  - [ ] Open a Product detail page (`/products/...`) → add variant + add-on to basket → open `/checkout` → select shipping quote → apply discount code → complete payment with **Purchase Order** (`PO-V19-001`) → verify `/checkout/confirmation/{id}` renders line item images, totals, and confirmation token cookie cleanly.
  - [ ] Return to Backoffice **Orders** → confirm `PO-V19-001` order appears, inspect detail, create shipment, issue partial refund.
  - [ ] DevTools: **0 console errors, 0 `401`/`403`/`500` responses, 0 `token()` deprecation warnings**.

#### Scenario B: Starter Site Template Install (`dotnet new merchello-starter` from the Local Feed)
- **Setup:**
  ```powershell
  $localVer = "4.0.0-local.1"   # whatever Phase 4 packed last
  $qaRoot = "C:\Temp\merchello-v19-qa\B-starter-site"
  New-Item -ItemType Directory -Force -Path $qaRoot | Out-Null
  dotnet new uninstall Umbraco.Community.Merchello.StarterSite 2>$null
  dotnet new install "c:\Projects\Merchello\NugetSource\Umbraco.Community.Merchello.StarterSite.$localVer.nupkg"
  Push-Location $qaRoot
  dotnet new merchello-starter -n QaStarterStore
  dotnet restore QaStarterStore/QaStarterStore.slnx
  dotnet build QaStarterStore/QaStarterStore.slnx
  dotnet run --project QaStarterStore/QaStarterStore.Web
  Pop-Location
  ```
  (Installing a locally packed, unsigned template `.nupkg` by path works on SDK `11.0.101`.)
- **Manual Browser Verification:**
  - [ ] Project restores and compiles with **0 errors**, targets `net11.0`, references `Umbraco.Cms 19.0.0`, `uSync 19.0.0`, and `Umbraco.Community.Merchello` at the local version (zero leftover `<ProjectReference>`).
  - [ ] Umbraco 19 setup → Merchello Setup Wizard auto-installs the starter storefront through uSync + Seed Data → complete end-to-end storefront + checkout + backoffice order check.
  - [ ] Verify `/App_Plugins/Merchello/js/checkout/checkout-app.js`, `css/checkout.css`, and storefront widget bundles return `200 OK`.
  - [ ] Clean up template afterwards: `dotnet new uninstall Umbraco.Community.Merchello.StarterSite`.

#### Scenario C: Fresh Standard Umbraco 19 Site + NuGet Package Install (Bare Site: No Starter Views, No uSync)
- **Setup:**
  ```powershell
  dotnet new install Umbraco.Templates@19.0.0
  $qaRoot = "C:\Temp\merchello-v19-qa\C-fresh-nuget"
  New-Item -ItemType Directory -Force -Path $qaRoot | Out-Null
  Push-Location $qaRoot
  dotnet new umbraco -n QaFreshUmbraco19
  dotnet add QaFreshUmbraco19 package Umbraco.Community.Merchello --version 4.0.0-local.1   # --prerelease cannot be combined with --version
  # Wire .AddMerchello() in QaFreshUmbraco19/Program.cs
  dotnet run --project QaFreshUmbraco19
  Pop-Location
  ```
- **Manual Browser Verification:**
  - [ ] Fresh boot runs `RunMerchMigration` cleanly on SQLite (0 migration errors).
  - [ ] Complete Setup Wizard in **Simple Mode** → the **Logistics** group shows only **Shipping**; create a product manually with variants; verify the Simple Mode default managed warehouse is auto-assigned.
  - [ ] Switch to **Advanced Mode** in **Store Settings** → **Shipping** is replaced reactively by **Warehouses** and **Suppliers** without a hard refresh (fulfilment providers live under **Providers**).
  - [ ] Create and publish 1 minimal Umbraco Home content node → visit `/checkout` → the embedded RCL checkout views render with zero host view overrides. (The virtual **product** route needs a host view, `~/Views/Products/{ViewAlias}.cshtml`, and returns `404` on a bare site: add a minimal `Views/Products/Default.cshtml` before testing it.)
  - [ ] Visit `/umbraco/openapi` (Development only) → both **Merchello Backoffice API** and **Merchello Storefront API** appear in the definition selector, load valid OpenAPI 3.1 JSON (`/umbraco/openapi/merchello.json`, `/umbraco/openapi/merchello-storefront.json`, both reporting `"openapi": "3.1.2"`), and OAuth2 **Authorize** + executing a Backoffice endpoint works. **This is the only check of the OpenIddict bearer path after BC-1.**

#### Scenario D: Companion Packages Install (`AI`, `Automate`, `uSync`, `Deploy`, `ActionExamples`)
- **Setup:** Into Scenario C (or a cloned copy `D-companions`), install:
  - `Umbraco.AI` (`19.0.0`) + `Umbraco.Community.Merchello.AI`
  - `Umbraco.Automate` (`19.0.0`) + `Umbraco.Community.Merchello.Automate`
  - `uSync` (`19.0.0`) + `Umbraco.Community.Merchello.uSync`
  - `Umbraco.Community.Merchello.Deploy`
  - Reference `Merchello.ActionExamples` (on the `Merchello.Site` dev run)
- **Manual Browser Verification:**
  - [ ] App boots cleanly with **0 DI / composer / startup errors**.
  - [ ] **Umbraco.AI 19:** Open a Merchello Product, Order, and Customer workspace → AI entity adapters resolve context and all 25 tools appear under Umbraco.AI tool scopes. **`MerchelloKnowledgeSet` must be opted in per agent/prompt on a fresh install (BC-16):** confirm the opt-in works and note the steps for the docs. Watch the console for any `TypeError` naming `nameWriteGuard`, `isWritableVariant`, `getIsWritableVariant`, `initHook`, `incomingDataHook` or `variantOptionsManager` (BC-6).
  - [ ] **Umbraco Automate 19:** Open the workflow editor → Merchello's 36 triggers and 30 actions appear; add an action using each of the 5 custom pickers (`StorePicker`, `WarehousePicker`, `CustomerSegmentPicker`, `ProductFeedPicker`, `ServerSideActionPicker`). Save one with a value (runs correctly) and one **left empty** (must be rejected, or fail at run time with a clear message, never a null-reference). Check each dropdown-based action setting still behaves as single or multi-select as intended (BC-18).
  - [ ] **Merchello.uSync 19:** Trigger a uSync Export → `uSync/v19/Merchello/{storeKey}.json` & `.config` are written (zero secrets/PII); modify a setting, run uSync Import → config restores. Confirm a non-admin group needs explicit access to the uSync section.
  - [ ] **Merchello.ActionExamples:** Open all **7** custom sidebar action panels (Order, Invoice, ProductRoot, Product, Customer, Warehouse, Supplier) → every panel fetches live JSON via **cookie auth** (`200 OK`, no `Authorization: Bearer`, no console warnings).

#### Scenario E: Direct Upgrade: Merchello `v1.0.1` (Umbraco 17.x) → Merchello `4.0.0` (Umbraco 19.0.0)
- **Step 1: Build an authentic `v1.0.1` baseline (`C:\Temp\merchello-v19-qa\E-upgrade-v1-to-v4`):**
  1. Create an Umbraco `17.x` (`net10.0`) site with `Umbraco.Community.Merchello` `1.0.1` from `nuget.org` (`dotnet new install Umbraco.Templates@17.9.0`, `dotnet new umbraco`, `dotnet add package Umbraco.Community.Merchello --version 1.0.1`).
  2. Boot the `v1.0.1` site and seed realistic v1 production state:
     - Install sample data or create at least 2 products, 1 warehouse, 1 supplier, 1 paid order, **1 unpaid checkout invoice** (to test `UnpaidInvoiceExpirationJob` auto-pause), and 1 digital product.
     - Add a plaintext webhook subscription secret or provider credential (to verify the `dp::v1::` encryption step).
     - Create a non-Admin User Group (e.g. `"Store Staff"`) with **Content** section access only (no `Merchello.Section` yet), restricted to a non-default language (to observe the `AllowEditInvariantFromNonDefault` migration behaviour).
     - Put v1 merchant keys in `appsettings.json` (e.g., `Merchello:Store:Name`, `Merchello:StoreCurrencyCode`) and drop a sample custom `Views/Checkout/_AddressForm.cshtml` override to trigger Step 4 findings.
     - Verify `v1.0.1` storefront & backoffice work, then shut down and **back up the SQLite DB** (`Umbraco.sqlite.db.v1-backup`). The backup is the only way back: Umbraco 17 cannot open the database after the 19 migrations start.
- **Step 2: Run Pre-Flight & Upgrade to Umbraco 19 + Merchello `4.0.0-local.N`:**
  1. Run `.\scripts\upgrade-v1-to-v2.ps1 -Path C:\Temp\merchello-v19-qa\E-upgrade-v1-to-v4` → expect `MERCHELLO_V1_PACKAGE`, `CHECKOUT_DELETED_PARTIAL` (for `_AddressForm.cshtml`) and `APPSETTINGS_MERCHANT_KEYS` (plus `UMBRACO_VERSION_OK`).
  2. Empty the media recycle bin (required by Umbraco's guide when upgrading from 17).
  3. Update `.csproj`: `<TargetFramework>net11.0</TargetFramework>`, `Umbraco.Cms` → `19.0.0`, `Umbraco.Community.Merchello` → the local version.
  4. **Re-run the script** → expect `UMBRACO_19_USE_V4` (this is the only place BC-17 is exercised).
  5. **Leave `AllowEditInvariantFromNonDefault` as the site had it for the first boot** (BC-10). Build and boot (`dotnet run`). Remove the key afterwards and rebuild search indexes from `Settings > Search`.
- **Step 3: Manual Browser Verification:**
  - [ ] Umbraco 17 → 19 core migrations + all 23+ Merchello EF Core migrations complete with **0 errors**.
  - [ ] Log contains `Merchello v1.x -> v2.x upgrade detected (prior migrations: ...)`, `StoreMode.Advanced` is preserved, and `UnpaidInvoiceExpirationJob` is auto-paused.
  - [ ] **Cache-buster check:** DevTools Network shows `/App_Plugins/Merchello/merchello.js` loaded with `?umb__rnd=<local version>` (no stale v1 cached bundle).
  - [ ] Sign in as Admin (Umbraco 19 cookie auth) → open **Merchello** → the **4-Step Upgrade Assistant** launches automatically.
  - [ ] **Step 1 (Permissions & Mode):** `"Store Staff"` is flagged; use the 1-click grant (`Merchello.Section` + `Store Manager` preset); confirm under **Users > User Groups** that `"Store Staff"` has Merchello verbs AND that Umbraco 19's **Allow editing shared content** and **Library / Document Blueprint** settings on the group are exactly what the Umbraco migration left (Merchello's `UpdateAsync` must not reset them).
  - [ ] **Step 2 (Settings, Secrets & Invoices):** Click **Import to Backoffice Settings**, **Encrypt {n} Secret(s) Now** (verify the `dp::v1::` prefix in the DB), and **Protect Legacy Invoices & Resume Job** (verify the legacy unpaid invoice is protected).
  - [ ] **Step 3 (Security & Providers):** Click **Generate Secure 64-Char Secret** for `DownloadTokenSecret` and inspect all provider/webhook/Data Protection checks.
  - [ ] **Step 4 (Views, Extensions & Finish):** `Views/Checkout/_AddressForm.cshtml` is flagged with its exact file path; delete the obsolete override, re-audit, and complete/dismiss the assistant.
  - [ ] Pre-existing v1 products, orders, and customers open cleanly and a new test order completes end-to-end.

#### Scenario F: Direct Upgrade: Merchello `2.x` (Latest `v17/main` on Umbraco 17 LTS) → Merchello `4.0.0` (Umbraco 19.0.0)
- **Step 1: Build a populated `2.x` baseline (`C:\Temp\merchello-v19-qa\F-upgrade-v2-to-v4`):**
  1. Create an Umbraco `17.9.0` (`net10.0`) site with the latest published `2.x` (`Umbraco.Community.Merchello`, `.AI`, `.Automate`, `.uSync`, `.Deploy`), e.g. `2.6.0` (or locally packed `v17/main`).
  2. Configure & populate rich `2.x` features:
     - Multi-Store (2 stores + 1 store-specific payment provider override with encrypted `dp::v1::` secret).
     - Markets & Fixed Price List, Gross Pricing toggle test, 2nd Umbraco language + product translation.
     - 1 Bundle product, 1 Subscription product, 1 Gift Card, 1 Draft Order, 1 Custom Order Status.
     - 1 Element Type attached to a ProductRoot with a **single-select** Dropdown, a single Media Picker, a single URL Picker, and TipTap Rich Text with a block. Save the product so the RTE block markup is stored in the Umbraco 17 shape.
     - Non-Admin User Group with partial Merchello permissions + a Refund Cap (e.g. `£50`).
     - Enable MCP in **Store Settings > AI & MCP** (leave the host kill switch `Merchello:Mcp:AllowEnable` at its default `true`).
  3. Shut down, empty the media recycle bin, and back up the DB (`Umbraco.sqlite.db.v2-backup`).
- **Step 2: Upgrade to Umbraco 19 (`19.0.0`) + Merchello `4.0.0-local.N`:**
  1. Switch TFM to `net11.0`; upgrade `Umbraco.Cms`, `Umbraco.AI`, `Umbraco.Automate`, `uSync` to `19.0.0`, and all `Umbraco.Community.Merchello.*` packages to the local version.
  2. Keep `AllowEditInvariantFromNonDefault` as it was for the first boot (BC-10); remove it afterwards.
  3. Boot the app, then rebuild search indexes.
- **Step 3: Manual Browser Verification:**
  - [ ] **Zero EF Core migration errors or duplicate table/column collisions** (verifies `v17/main → v19/main` migration ID parity).
  - [ ] **Upgrade Assistant does NOT falsely launch** (`IsV1ToV2Upgrade == false`).
  - [ ] All `2.x` entities survive intact: both stores, store-scoped provider credentials decrypt, Markets/Price Lists, Bundle, Subscription, Gift Card, Draft Order, Custom Status, Translations, Refund Cap, and MCP settings.
  - [ ] **Store-context isolation under runtime async (BC-14):** with both stores active, place an order in the second store and confirm its webhook delivery payload and log carry the **second** store; open a storefront page that renders Merchello pickers (product, collection, filter) in each store and confirm each shows only its own store's items; confirm background jobs iterate both stores in the log.
  - [ ] Open the Product with the Element Type → Umbraco 19's migrated Data Types (Single Media Picker, Single Dropdown, Single URL Picker, TipTap RTE with blocks) render in **both** the Backoffice Product Editor AND the Storefront Product Page. Then **re-save the product in 19 and reload the storefront page**: the RTE block must still render (BC-4 regex) and the dropdown value must still resolve (BC-7).
  - [ ] Sign in as the non-Admin RBAC user → sidebar hides unauthorized groups, the refund cap (`£50`) still blocks over-cap refunds, and Umbraco 19's **Allow editing shared content** / **Library** permissions are intact.

#### Scenario G: Direct Upgrade: Merchello `3.x` (Latest `v18/main` on Umbraco 18) → Merchello `4.0.0` (Umbraco 19.0.0)
- **Step 1: Build a populated `3.x` baseline (`C:\Temp\merchello-v19-qa\G-upgrade-v3-to-v4`):**
  1. Create an Umbraco `18.4.0` (`net10.0`) site with the latest `3.x` (`3.6.0` or locally packed `v18/main`, e.g., via the `3.x` Starter Site template + uSync v18 import + seed data + a variant Element Type property exercising `MerchelloVariantPublishedProperty`).
  2. Place 1 test order, verify `/umbraco/openapi` works, shut down, back up the DB (`Umbraco.sqlite.db.v3-backup`).
- **Step 2: Upgrade to Umbraco 19 (`19.0.0`) + Merchello `4.0.0-local.N`:**
  1. Update TFM `net10.0` → `net11.0`, `Umbraco.Cms` → `19.0.0`, `uSync` → `19.0.0`, `Umbraco.Community.Merchello` → the local version.
  2. Keep `AllowEditInvariantFromNonDefault` for the first boot; remove it afterwards.
  3. Boot the app, then rebuild search indexes.
- **Step 3: Manual Browser Verification:**
  - [ ] Umbraco 18 → 19 migrations + Merchello `RunMerchMigration` complete with **0 errors**.
  - [ ] **uSync:** uSync 19 does not import the site's existing `uSync/v18/` folder. Run a full **Export** into `uSync/v19/` from the upgraded database; do **not** use the Migrate-tab copy for Data Types (it carries the pre-split definitions forward). Confirm a subsequent Import reverts nothing.
  - [ ] Product Element Type (invariant + variant properties) renders on the storefront (`MerchelloPublishedElement`) and in the Backoffice.
  - [ ] `/umbraco/openapi` loads the `merchello` and `merchello-storefront` OpenAPI 3.1 documents with zero schema errors.
  - [ ] Complete a new checkout order end-to-end.

#### Scenario H: SQL Server Verification (Fresh Install + One Upgrade Path)
- **Setup:** Point Scenario C (fresh) and Scenario F (`v2 → v4`) or G (`v3 → v4`) at SQL Server (`Microsoft.Data.SqlClient 7.1.2`). Use the **oldest SQL Server version `4.x` will support** for at least one run (BC-19). Set an explicit `Command Timeout=60` in the connection string or `Umbraco:CMS:Global:DatabaseCommandTimeout`: in Umbraco 19 the connect-timeout keywords no longer set the command timeout, which falls back to the provider default of 30 seconds.
- **Manual Browser Verification:**
  - [ ] `Merchello.Core.SqlServer` EF Core 11 migrations (including all paired filtered unique indexes `WHERE [StoreId] IS NULL` / `IS NOT NULL`) apply cleanly.
  - [ ] No query fails with a syntax error on the oldest supported SQL Server (compatibility level, BC-19).
  - [ ] `shareUmbracoConnection: true` works under concurrent backoffice browsing + background jobs: no MARS/savepoint errors and no `DbQueryConcurrencyException` from split queries.
  - [ ] Complete a test order (including "ship to billing address") and verify background jobs tick cleanly in the logs.

---

### Phase 6: Backoffice Admin UI, UX & Umbraco 19 Visual Audit

Perform a thorough manual walkthrough of the **entire Merchello Backoffice Admin** in Chrome/Edge on Umbraco 19 (at both desktop `1440×900` and compact `1024×768` viewports, with DevTools Console & Network open). Follow [docs/internal/backoffice-ui.md](../internal/backoffice-ui.md) as the visual & interaction bar. **This phase is the only safety net for the client-side breaks (BC-3, BC-6, BC-12, BC-18, BC-21): no automated check sees them.**

#### 6.1 DevTools, Cookie Auth & Real-Time SignalR Gate
- [ ] **Zero Console Errors / Warnings:** No uncaught exceptions, no missing localization keys (`#merchello*` raw strings), no `token()` `UmbDeprecation` warnings.
- [ ] **Cookie-Only Network Requests:** Inspect XHR/fetch requests to `/umbraco/api/v1/*` → every request sends the `httpOnly` auth cookie, **zero** requests carry `Authorization: Bearer ...`, and **zero** unexpected `401`/`403`/`404`/`500` responses occur.
- [ ] **SignalR Presence (`MerchelloPresenceHub`):** Open the same Order and Product detail page in two separate browser profiles (2 different backoffice users) → **live presence avatars appear in the header**.
- [ ] **SignalR DataSync (`MerchelloDataSyncHub`):** Run a small CSV Product Import in **Import & Export** → live progress bar updates over SignalR without falling back to error states (this hub was not exercised in the trial port).
- [ ] **Session timeout while active (BC-21):** set `Umbraco:CMS:Global:TimeOut` to 2 minutes, then work **only** in Merchello screens (list orders, open products, save settings) for 5 minutes. Umbraco's timeout dialog must not appear while you are active. If it does, implement the activity signalling from Phase 3.2 step 6 and re-test. Then stay idle past the timeout and confirm the next Merchello request leads to a clean re-login, not a broken screen.
- [ ] **Runtime-async soak (BC-14):** leave one seeded site running for at least 30 minutes with background jobs enabled while you browse the backoffice and place orders. The log must contain no `The Scope being disposed is not the Ambient Scope`, no `MultipleActiveResultSets` error, and no unexplained `NullReferenceException` raised straight after an `await`. Complete one real sandbox payment round-trip per provider SDK you can reach (Stripe, Braintree, PayPal at minimum): those SDKs are not runtime-async builds, and this is the only check of the boundary.
- [ ] **Session Expiry & User Switch:** Sign out and sign in as a different user (with different permissions/stores) → the permissions store and active store switcher reset cleanly (Umbraco 19 PR `#24382`).

#### 6.2 Section-by-Section UI & UX Visual Checklist
Verify layout spacing (`--uui-size-layout-*`), UUI `2.2.x` component alignment, `modalLayoutStyles` pinned footers, `uui-select` carets, `tabular-nums` alignment, warning badge contrast (`#8a6500` + `#fff` text), keyboard focus rings, and empty/loading/error states on EVERY area. On every form, also check the three BC-18 symptoms: **a single-select dropdown that now accepts several values, a media picker that accepts more than one item, and a number field that accepts values outside its intended range.**

1. **Navigation Shell & Header:**
   - [ ] **Grouped RBAC Sidebar:** All 4 groups (`Sales`, `Catalogue & Marketing` in `en` / `Catalog & Marketing` in `en-us`, `Logistics`, `Configuration & Developer`) render cleanly. In Simple Mode `Logistics` shows only **Shipping**; in Advanced Mode it shows **Warehouses** and **Suppliers** instead, switching reactively. Test a restricted user group to confirm zero empty sidebar groups.
   - [ ] **Multi-Store Switcher:** Hidden in single-store mode; pinned at sidebar top in multi-store mode; switching stores intercepts unsaved changes (`merchello:before-store-change`) and refreshes lists/settings.
2. **Overview & Diagnostics:**
   - [ ] **Overview Dashboard:** Monthly KPI cards, `chart.js` revenue/orders chart, Getting Started checklist (including the starter-storefront install item), Setup Wizard re-launch button.
   - [ ] **Health Checks:** Run all Merchello health checks; verify zero false failures on Umbraco 19.
   - [ ] **Analytics / Reporting:** Date range selector, charts, CSV exports (verify `OrdersExport` composite permission enforcement).
3. **Sales:**
   - [ ] **Orders List & Order Detail:** Filters, search toolbar alignment (`.search-box` + `.header-actions`), status chips (check compact warning chip contrast), Edit Order modal, Shipments / Fulfilment modal, Payment Capture / Void / Refund modal (with refund cap display), Timeline & Notes.
   - [ ] **Draft Orders & Quotes:** Create draft order, add line items/customer, generate payment link, convert to invoice.
   - [ ] **Abandoned Checkouts:** List, detail, recovery trigger, stats.
   - [ ] **Customers & Customer Segments:** Customer list/detail, merge & GDPR erase flows, segment criteria builder. Create a "total spend ≥ X.XX" segment with a fractional threshold and confirm a customer exactly on the threshold matches (BC-9).
   - [ ] **Subscriptions:** Subscription management.
4. **Catalogue & Marketing:**
   - [ ] **Products List & Product Detail Workspace:** Core fields (`umb-property` inside `umb-property-dataset`); **every dropdown, number field and the image picker (BC-18)**; TipTap Rich Text Editor (insert an inline block and save, then confirm it renders on the storefront; insert an Umbraco 19 reusable **Library** block and confirm the storefront degrades silently, BC-4); Variants tab & Variant Batch Update modal; Add-On options; Digital Product settings; SEO/Feeds tab (variant feed settings dropdown); Element Type custom properties tab; `Ctrl/Cmd+S` save shortcut & unsaved-changes discard modal.
   - [ ] **Create Product & Option Editor modals:** dropdowns stay single-select; numeric fields keep their bounds (BC-18).
   - [ ] **Product Bundles, Collections, Filters, Product Types:** Create/edit modals (verify pinned footer buttons, neutral Cancel on left, primary Save on right).
   - [ ] **Discounts, Upsells, Gift Cards:** Composable discount rules & coupon codes, upsell rules + analytics, gift card issuance/redemption history.
   - [ ] **Markets, Price Lists & Translations:** Create market + fixed price list; test product translations UI; switch the current backoffice user language to **Arabic (`ar`) or Hebrew (`he`)** and **German (`de`)** → localized strings, locale number/date formatting, and **RTL mirroring** look crisp.
   - [ ] **Product Feeds and Import & Export (DataSync):** Verify export/import/diff preview UIs.
5. **Logistics:**
   - [ ] **Shipping Options (Flat-Rate & Dynamic Carriers), Warehouses, Suppliers:** Create/edit flows and tier editors.
6. **Configuration & Developer:**
   - [ ] **Stores & Store Settings:** `Stores` sits above `Store Settings`; the Store Settings headline/save button clearly names the active store and guards `All Stores`. Walk every tab (keys: `store`, `policies`, `checkout`, `email`, `ucp`, `mcp` "AI & MCP", `order-statuses`, `document-templates`, `search`, `config-sync`). **This screen has the most BC-18 exposure (4 dropdowns, 14 numeric fields, 2 media pickers).**
   - [ ] **Custom Order Statuses & Document Templates (Store Settings tabs):** Create/edit status colours, preview invoice/packing-slip PDF template.
   - [ ] **Providers (Payment, Tax, Fulfilment, Address Lookup, Exchange Rate):** Provider install/configure/test modals, masked secret inputs (`********`); open the **Test Provider Modal** on a payment provider and a tax provider; SVG icons render via DOMPurify sanitization.
   - [ ] **Emails & Webhooks:** Preview an email template inside the sandboxed `<iframe sandbox="" srcdoc>`; inspect the webhook subscription modal (HMAC/Bearer/Basic auth) & delivery logs.
   - [ ] **Config Sync (Store Settings tab):** Export/import/diff preview.
   - [ ] **Built-In MCP Server & Deep-Link Modals (Store Settings > AI & MCP):** Test `?mcpAuthorize=`, `?mcpProposal=`, and `?mcpHandoff=` deep-link modals: Umbraco 19's router must not dismiss the modal prematurely (`replaceState` deferred to `finally`). **Follow one `?mcpAuthorize=` link from a real external MCP client** (a different origin): with the `SameSite=Strict` cookie the first request arrives unauthenticated, so confirm the flow still lands on the consent modal for an already signed-in user instead of looping through login (BC-21).
7. **Umbraco 19 Core Backoffice Surfaces:**
   - [ ] **Content Section: Custom Property Editors + Variant Switching (BC-12):** Create a culture-variant Document Type with Merchello pickers (`Collection Picker`, `Product Picker`, `Filter Group Picker`, `Filter Value Picker`, `Product Type Picker`, `Google Shopping Category Picker`). Set different values on `en-US` vs a 2nd language and switch between variants repeatedly (and in split-view): values must update without stale state, because Umbraco 19 no longer re-creates the editor element. Check each picker's own settings (min/max items) still apply (BC-18).
   - [ ] **Users > User Groups:** Edit a User Group → Merchello permissions section, refund caps, store access, AND Umbraco 19's **Allow editing shared content** + **Library / Document Blueprints** settings all save together.
   - [ ] **Settings > Search & Library Sections:** Umbraco 19's built-in Search dashboard indexes cleanly and Library Elements work.
   - [ ] **Core Segments (smoke test only; integration is `4.1+`):** enable segment variation on the Element Type attached to a `ProductRoot` and confirm the product editor and storefront page still load without errors.

---

### Phase 7: Update All Documentation, Marketplace Metadata, Agent Guides & `llms.txt`

> [!IMPORTANT]
> **Order matters, because the package READMEs and descriptions are baked into the `4.0.0` nupkgs and `main` auto-deploys the public docs:**
> 1. Make every shared edit below on **`v17/main`** and commit. **Do not fast-forward `main` yet** (`.github/workflows/docs.yml` publishes GitHub Pages from `main`, and the docs must not announce `4.x` before it is on NuGet).
> 2. Merge `v17/main → v18/main → v19/main` so the READMEs, csproj descriptions and Marketplace files reach `v19/main` **before** Phase 8 publishes.
> 3. Make the branch-specific edits (marked *per branch*) directly on `v19/main`.
> 4. After the release is live (Phase 8 step 5), fast-forward `main`.

#### 7.1 Public Documentation Site (`docs/documentation/`, `mkdocs.yml`, `scripts/generate-llms-txt.ps1`)
Update EVERY file below so **all three actively supported lines** (**`2.x`** Umbraco 17 LTS / `.NET 10`, **`3.x`** Umbraco 18 / `.NET 10`, **`4.x`** Umbraco 19 / `.NET 11`) are documented accurately:

- [ ] `mkdocs.yml`: update `site_description` to list Umbraco 17 LTS (`v2`), Umbraco 18 (`v3`), and Umbraco 19 (`v4`).
- [ ] `scripts/generate-llms-txt.ps1`: update the fallback `$siteDescription` (L32) **and** the hardcoded "2.x ... 3.x ... `.NET 10`" text at L190.
- [ ] `.github/README.md`: version table (promote the `4.x (planned)` row), uSync folder text (L35), and install snippets (L56–66).
- [ ] `docs/documentation/index.md`: version badges/compatibility callouts for Umbraco 17 LTS (`2.x`), 18 (`3.x`), and 19 (`4.x`); uSync folder wording (L382).
- [ ] `docs/documentation/getting-started/installation.md`:
  - Prerequisites: `.NET 10 SDK` (`2.x`/`3.x`) or **`.NET 11 SDK` / runtime `11.0.1+` (`4.x` / Umbraco 19)**.
  - Expand the compatibility matrix to 3 rows (`2.x`, `3.x`, **`4.x`** with `[19.0.0, 20.0.0)` for CMS, `Umbraco.AI.Core`, `Umbraco.Automate.Core`, and `uSync.BackOffice`).
  - Starter Site & NuGet install commands: explain picking `2.x`, `3.x`, or `4.x`, and switch `dotnet new install <id>::<version>` to `<id>@<version>` (SDK 11 deprecates `::`).
  - Replace "Settings > uSync" (L170) with wording that is right on all three lines.
- [ ] `docs/documentation/getting-started/upgrading.md`:
  - Promote the `4.x` (`v19/main`) table row from *(future)* to live (`[19.0.0, 20.0.0)`, `net11.0`).
  - Add a dedicated **"Upgrading to Umbraco 19 (`v4.x`)"** section covering:
    - Direct upgrades from **`v1.x` → `4.x`**, **`2.x` → `4.x`**, and **`3.x` → `4.x`** (Umbraco 19 upgrades directly from `16.4+`).
    - **Back up the database first: the upgrade is one-way.** Umbraco 17/18 cannot open the database once the 19 migrations start.
    - Required `.NET 11` SDK/hosting runtime (`11.0.1+`) & `net11.0` TFM; empty the media recycle bin (when coming from 17); explicit `Command Timeout` or `Umbraco:CMS:Global:DatabaseCommandTimeout`; rebuild search indexes afterwards.
    - **Keep `AllowEditInvariantFromNonDefault` through the first Umbraco 19 boot** if the site sets it, then remove it (it decides which user groups receive the new "edit shared content" permission).
    - **Canonical Base64:** .NET 11 rejects non-canonical Base64, so re-check hand-edited secrets such as Umbraco's `Imaging:HMACSecretKey`.
    - **uSync / Deploy artifacts:** files exported before the upgrade revert the split Data Types; re-export into `uSync/v19/` after upgrading. uSync 19 does not import `uSync/v18/` automatically, and `Merchello.uSync`'s default folder moves to `uSync/v19/Merchello`.
    - SQL Server minimum / compatibility level decision from BC-19.
    - Breaking changes for host sites and extension authors: **cookie-based backoffice auth** (add `Constants.Security.BackOfficeAuthenticationType` next to the OpenIddict scheme on custom policies; keep `[ApiController]`; stop calling `token()`; use `credentials: 'include'`; no antiforgery token exists, so never weaken `AuthCookieSameSite` and never mutate state in a `GET`), `BlockEditorConverter.ConvertToElement` 5-argument overload, the property editor UI split (`Umb.PropertyEditorUi.Dropdown.Single`, `Umb.PropertyEditorUi.MediaPicker.Single`, `validationRange` / `validationLimit`).
    - **Runtime async:** like Umbraco 19, the Merchello `4.x` assemblies are compiled with `.NET 11` runtime async. Host projects do not need to opt in; stack traces through Merchello code look different (no `MoveNext` frames); keep the .NET 11 runtime patched, because fixes for this preview feature ship in servicing releases.
    - Known limitation: reusable **Library** blocks inside product rich text are not rendered on the storefront in `4.0`.
    - 100% EF Core migration parity across `2.x`/`3.x`/`4.x`.
- [ ] `docs/documentation/getting-started/starter-site-walkthrough.md`: note `uSync/v19/`, that uSync 19 appears in its own top-level **uSync** section, and the Setup Wizard's starter-storefront auto-install.
- [ ] `docs/documentation/getting-started/why-merchello.md`, `ways-to-build.md`, `build-your-store.md`, `project-structure.md`, `migrating-from-umbraco-commerce.md`, `headless-spa-guide.md`, `configuration-reference.md` (uSync folder at L169): update Umbraco version mentions (`17 LTS / 18 / 19`).
- [ ] `docs/documentation/ai/umbraco-ai.md` & `docs/documentation/ai/developer-setup-with-ai.md`: add `4.x` / `Umbraco.AI.Core [19.0.0, 20.0.0)` compatibility and the **knowledge-set opt-in step** required on Umbraco.AI 19.
- [ ] `docs/documentation/automation/index.md`: add `4.x` / `Umbraco.Automate.Core [19.0.0, 20.0.0)` compatibility and note that Automate 19 no longer treats a picker's minimum count as "required".
- [ ] `docs/documentation/extending/config-sync-and-devops.md`: document the per-line default folder (`uSync/v17/Merchello`, `uSync/v18/Merchello`, `uSync/v19/Merchello`) and Umbraco Deploy 19 compatibility.
- [ ] `docs/documentation/api/openapi-swagger.md`: document `/umbraco/openapi` on Umbraco 18 & 19 (OpenAPI 3.1 on both; `Microsoft.OpenApi 3.x` on v19).
- [ ] `docs/documentation/backoffice/backoffice-overview.md`: note Umbraco 19 cookie-based auth & refresh screenshots if the Umbraco 19 UI chrome changed noticeably.
- [ ] `docs/documentation/advanced/solution-layout.md`, `entity-relationships.md`, `umbraco-ef-core.md`: update `.NET 10 / .NET 11` and tri-branch (`v17/main`, `v18/main`, `v19/main`) notes.
- [ ] `docs/documentation/products/product-routing.md` & `element-type-properties.md`: mention Umbraco 19 split pickers, and state that core segment variation on Element Types is untested / `4.1+`.
- [ ] `docs/documentation/global-commerce/multi-store.md` (uSync folder at L205), `multi-language.md`, `storefront/drop-in-widgets.md`, `widgets/web-components.md`, `orders/draft-orders-and-quotes.md`, `payments/payment-providers.md`: sweep any stale `v17`/`v18`-only references.
- [ ] `docs/documentation/planned/planned-features.md`: mark **Umbraco 19 / .NET 11 (`4.0.0`)** shipped and clarify that remaining roadmap items target `4.1+`.
- [ ] **Regenerate `llms.txt` & validate the strict MkDocs build:**
  ```powershell
  .\scripts\generate-llms-txt.ps1
  mkdocs build --strict
  ```

#### 7.2 Umbraco Marketplace Metadata, NuGet Descriptions & Package READMEs
> [!WARNING]
> **Never create a root `umbraco-marketplace.json`!** Keep every package-specific Marketplace README **byte-for-byte identical** to its NuGet `src/*/README.md` counterpart.

- [ ] Update all 3 Umbraco Marketplace JSON manifests (`Umbraco v17 LTS, v18 & v19`):
  - `umbraco-marketplace-umbraco.community.merchello.json` (also update the `RelatedPackages` uSync description from `uSync/v17/Merchello` to `uSync/v{17,18,19}/Merchello`)
  - `umbraco-marketplace-umbraco.community.merchello.ai.json`
  - `umbraco-marketplace-umbraco.community.merchello.automate.json`
- [ ] Update the **NuGet `<Description>` text** that still names old versions: `src/Merchello/Merchello.csproj` (L14, "Umbraco v17 LTS & v18") and `src/Merchello.uSync/Merchello.uSync.csproj` (L11, "Umbraco v17+ ... uSync/v17/Merchello").
- [ ] Update and **byte-for-byte sync** all 3 README pairs:
  - `umbraco-marketplace-readme-umbraco.community.merchello.md` ↔ `src/Merchello/README.md`
  - `umbraco-marketplace-readme-umbraco.community.merchello.ai.md` ↔ `src/Merchello.AI/README.md`
  - `umbraco-marketplace-readme-umbraco.community.merchello.automate.md` ↔ `src/Merchello.Automate/README.md`
- [ ] Update all 7 remaining NuGet package READMEs:
  - `src/Merchello.Core/README.md`
  - `src/Merchello.Core.Sqlite/README.md`
  - `src/Merchello.Core.SqlServer/README.md`
  - `src/Merchello.uSync/README.md` (it currently states only `uSync/v17/Merchello` at L7 and L31: replace with a per-line default table for v17 / v18 / v19)
  - `src/Merchello.Deploy/README.md`
  - `src/Merchello.Testing/README.md`
  - `src/Merchello.StarterSite.Template/README.md` (add `4.x` / Umbraco 19 / `.NET 11` install instructions; fix "Settings > uSync" at L34)
- [ ] **Verify byte-for-byte hash parity:**
  ```powershell
  $pairs = @(
    @("umbraco-marketplace-readme-umbraco.community.merchello.md", "src/Merchello/README.md"),
    @("umbraco-marketplace-readme-umbraco.community.merchello.ai.md", "src/Merchello.AI/README.md"),
    @("umbraco-marketplace-readme-umbraco.community.merchello.automate.md", "src/Merchello.Automate/README.md")
  )
  foreach ($p in $pairs) {
    $h1 = (Get-FileHash $p[0] -Algorithm SHA256).Hash
    $h2 = (Get-FileHash $p[1] -Algorithm SHA256).Hash
    if ($h1 -ne $h2) { throw "README mismatch: $($p[0]) vs $($p[1])" }
    Write-Host "OK: $($p[0]) == $($p[1])" -ForegroundColor Green
  }
  ```

#### 7.3 Internal Architecture Docs, `AGENTS.md` & Developer AI Skill
- [ ] `AGENTS.md`:
  - Update the release branches bullet to list all 3 active lines: `v17/main` (`2.x`, Umbraco 17 LTS, `net10.0`), `v18/main` (`3.x`, Umbraco 18, `net10.0`), and `v19/main` (`4.x`, Umbraco 19, `net11.0`, compiled with runtime async like Umbraco 19).
  - Add the runtime-async invariants: `<Features>` changes need a clean rebuild; `RunIsolatedAsync` isolation is guarded by `HostedServiceRuntimeGateTests`; new `ExecutionContext.SuppressFlow()` code should wrap `Task.Run`/`Timer` (BCL capture) instead of calling an async method directly.
  - Update *"Dual-branch migration parity"* → **Tri-branch migration parity** (`v17/main` → `v18/main` → `v19/main`) and add "never scaffold migrations on `v19/main`".
  - Document the Umbraco 19 auth invariants in the Security section: `MerchelloAuthorizationPolicies` must register both `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme` and `Constants.Security.BackOfficeAuthenticationType` on `v19/main`; cookie auth has no antiforgery token, so backoffice `GET` actions must never mutate state.
  - Correct the frontend build order note (`npm run build` runs `test:run`, then `build:backoffice`, `build:checkout`, `build:widgets`).
- [ ] `docs/internal/architecture.md` *(per branch: the uSync path at L14 and the CPM ranges at L21 differ on every branch)*: update on `v19/main`; update the shared tri-branch table on `v17/main`.
- [ ] `docs/internal/ef-core-and-migrations.md`: update dual-branch → tri-branch migration ID parity rule, add the EF Core 11 snapshot incompatibility and the `has-pending-model-changes` gate.
- [ ] `docs/internal/backoffice-ui.md`: update auth & SignalR notes for Umbraco 19 cookie auth (`credentials: "include"`, never call `token()`, no `accessTokenFactory`), the property editor UI aliases and `validationRange`/`validationLimit` config, the conditions `permitted` explicit boolean rule, and "editors must react to `value` changes in place".
- [ ] `docs/internal/services-and-apis.md`, `docs/internal/subsystems/multi-store-pricing-and-commerce.md`, `docs/internal/subsystems/checkout-and-payments.md`: update any `v17`/`v18`-only references.
- [ ] `skills/merchello-umbraco-setup/SKILL.md` & `skills/merchello-umbraco-setup/references/program-cs.md`: add the `4.x` / Umbraco 19 / `net11.0` version matrix and install commands.
- [ ] `docs/future/README.md`: update `Platform & Build Notes` to mark `v19/main` (`4.0.0`) shipped, keeping Umbraco Search / Core Segments / Engage & roadmap blueprints clearly scoped for `4.1+`. (Optionally delete or archive this one-off playbook once `4.0.0` is published and verified.)

---

### Phase 8: Publish `4.0.0`, Verify Live NuGet Packages & Sync All 3 Branches

1. **Push `v19/main` & confirm green GitHub Actions CI:**
   ```powershell
   git checkout v19/main
   git push -u origin v19/main
   ```
   Wait for `.github/workflows/ci.yml` (`Client Tests` on Node 24 + `.NET Tests` on `.NET 11`) to pass completely on GitHub. Confirm the Phase 7 merge-forward is already on this branch (the READMEs in the packages come from here).
2. **Pre-release soak (`4.0.0-rc.1`), recommended:** Umbraco 19 is days old and every client-side break is invisible to automation, so publish an RC and smoke-test it from `nuget.org` before GA.
   - Trigger **Actions → Release Package (Manual)** (`.github/workflows/release.yml`).
   - **"Use workflow from" must be `v19/main`.** A manual dispatch runs the workflow file from the selected branch; the default (`main`) pins `dotnet-version: 10.0.x` and `node-version: 22` and cannot build `net11.0`.
   - Inputs: `ref: v19/main`, `version: 4.0.0-rc.1`, then `version: 4.0.0` for GA.
   - Confirm all **10** packages push in dependency order to `nuget.org` via OIDC Trusted Publishing (`leen3o`) and GitHub Release `v4.0.0` is created. (No `.snupkg` symbol packages are published today for any release line; that is unchanged.)
3. **Curate GitHub Release `v4.0.0` Notes:**
   - Highlights (Umbraco 19.0.0 + `.NET 11`, compiled with runtime async like Umbraco 19, cookie-based backoffice auth, `uSync/v19`, 100% feature & migration parity with `2.x`/`3.x`).
   - Breaking changes for custom host extensions (auth policy scheme, `credentials: "include"` and no `token()`, `ConvertToElement`, property editor UI aliases).
   - Upgrade notes (back up first: one-way database upgrade; keep `AllowEditInvariantFromNonDefault` for the first boot; re-export uSync) and upgrade paths (`v1 → v4`, `v2 → v4`, `v3 → v4`), plus a reminder that `2.x` (Umbraco 17 LTS) and `3.x` (Umbraco 18) remain actively maintained.
   - Known limitations (Library blocks in product rich text).
4. **Live `nuget.org` Post-Publish Smoke Test** (after NuGet indexing completes, ~5–15 mins):
   ```powershell
   dotnet new install Umbraco.Community.Merchello.StarterSite@4.0.0
   dotnet new merchello-starter -n LiveSmokeTestV4
   dotnet build LiveSmokeTestV4/LiveSmokeTestV4.slnx
   ```
   Boot briefly and confirm storefront + `/umbraco` load cleanly from real `nuget.org` packages.
5. **Publish Documentation & Sync Branches:**
   - Fast-forward/merge `main` to `v17/main` so `.github/workflows/docs.yml` deploys the updated docs + `llms.txt` to GitHub Pages.
   - Merge `v17/main` → `v18/main` → `v19/main` once more, preserving each branch's own files (the per-branch list under "Where an edit lands").
   - Verify GitHub Pages (`https://YodasMyDad.github.io/Merchello/`) renders the updated `2.x` / `3.x` / `4.x` compatibility tables and upgrading guide, and check the Umbraco Marketplace package pages refresh with `4.0.0`.

---

## 4. Final Sign-Off Summary Checklist

- [ ] `v17/main` (`2.x` LTS), `v18/main` (`3.x`), and `v19/main` (`4.x`) are all green in GitHub Actions CI.
- [ ] All 23 breaking-change items (`BC-1` through `BC-23`) resolved, verified, or consciously deferred with a note (Library blocks, Core Segments).
- [ ] Runtime async confirmed active in the shipped assemblies (`RuntimeAsyncBuildTests`) and the 30-minute soak log is clean (BC-14).
- [ ] `has-pending-model-changes` clean for both providers on EF Core 11; no migration was scaffolded on `v19/main`.
- [ ] All 8 manual browser install/upgrade scenarios (`A`–`H`, including `v1 → v4`, `v2 → v4`, `v3 → v4`, SQLite + SQL Server, Starter Site, bare NuGet, companions) passed with zero errors.
- [ ] Full Backoffice Admin UI/UX walkthrough (Phase 6) passed on Umbraco 19 (cookie auth, session timeout while active, live SignalR presence, DataSync progress, single-select dropdowns / media pickers / numeric bounds, RTL/28 languages, variant picker switching, User Group permissions).
- [ ] All 10 `4.0.0` NuGet packages live on `nuget.org` and smoke-tested.
- [ ] All public docs, `llms.txt`/`llms-full.txt`, Umbraco Marketplace JSONs + byte-for-byte synced READMEs, NuGet descriptions, all 10 package READMEs, `AGENTS.md`, `docs/internal/`, and `skills/merchello-umbraco-setup/` updated and deployed.

---

## 5. If Something Goes Wrong

- **Before Phase 8 step 2 nothing is irreversible.** `v19/main` is a new branch; abandon or reset it freely. The only outward actions before then are the pushes to `v17/main`/`v18/main` in Phase 0, and those changes are valid on .NET 10 by design.
- **A bad package cannot be deleted from `nuget.org`, only unlisted.** Fix forward with `4.0.1` and unlist all 10 lockstep packages of the bad version together, so no one restores a mixed set.
- **A site that upgraded cannot roll back in place.** Umbraco 17/18 cannot open a database the 19 migrations have touched; the only route back is the pre-upgrade database backup plus the old package versions. That is why the backup step is in the upgrade docs and the release notes.
- **A defect that only occurs with runtime async** (BC-14): confirm it by clean-rebuilding with the `<Features>` line in `src/Directory.Build.props` removed and re-running the failing case. If it disappears, report it to `dotnet/runtime` with the repro and ship the next `4.0.x` built without the line. That is a one-line, source-only change: public signatures are identical either way, so host sites just update the package. Re-enable it once the runtime fix is in a .NET 11 servicing release.
- **Docs published too early:** revert the docs commit on `main`; GitHub Pages redeploys from the revert.
- **A later Umbraco `19.0.x` patch breaks something:** the `[19.0.0, 20.0.0)` range floats, so host sites pick patches up without a Merchello release. Reproduce on `Merchello.Site` with the new patch pinned and ship a `4.0.x` fix; do not narrow the range.
