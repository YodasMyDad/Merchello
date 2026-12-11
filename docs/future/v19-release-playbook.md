# Umbraco v19 / Merchello `4.x` One-Off Release Playbook

> **Purpose:** End-to-end, agent-executable runbook to create the `v19/main` branch, migrate Merchello to **Umbraco CMS 19** on **.NET 11**, verify every install and upgrade path (`v1 → v4`, `v2 → v4`, `v3 → v4`) manually in the browser, audit Backoffice Admin UI/UX, update all documentation & Marketplace listings, and ship **`Umbraco.Community.Merchello` `4.0.0`** (all 10 lockstep NuGet packages) while **continuing active parallel support for `v17/main` (`2.x` LTS) and `v18/main` (`3.x`)**.
>
> **Scope Gate for `4.0.0`:** Ship `4.0.0` first as a **clean Umbraco 19 + .NET 11 platform parity release** with **100% EF Core migration parity** with `2.x`/`3.x` so `v1/v2/v3 → v4` upgrades are rock-solid and non-destructive. Keep post-parity roadmap features ([v19-enterprise-roadmap.md](v19-enterprise-roadmap.md), [returns-rma.md](returns-rma.md), [audit-trail.md](audit-trail.md), [rate-limiting-v2.md](rate-limiting-v2.md)) and optional Umbraco Search / Core Segments integrations for **`4.1+`** once `4.0.0` is live.

---

## 1. Confirmed Platform & Package Baseline (Verified Dec 11, 2026)

Umbraco CMS **19.0.0** shipped GA on **December 10, 2026** (Standard-Term Support / STS: full support until **September 10, 2027**, security phase until **December 10, 2027**). All required NuGet and npm ecosystem dependencies have stable `19.0.0` / `11.0.1` releases:

| Dependency | Confirmed GA Version | `v19/main` Version / Range | Notes |
| --- | --- | --- | --- |
| **.NET SDK / TFM** | `.NET 11` (`11.0.101+`) | `net11.0` | All 13 non-analyzer projects; keep `Merchello.ArchitectureAnalyzers` on `netstandard2.0` |
| **Node.js** | `24.13+` (`24.22.1` local) | CI `node-version: 24` | Required by Umbraco 19 frontend tooling |
| **`Umbraco.Cms.*`** (`Core`, `Persistence.EFCore`, `Web.Website`, `Web.Common`, `Api.Common`, `Api.Management`) | `19.0.0` | `[19.0.0, 20.0.0)` | Direct upgrade supported from Umbraco `16.4+` (covers Merchello `v1`, `v2`, and `v3`!) |
| **`Umbraco.Templates`** | `19.0.0` | `19.0.0` | Used for fresh NuGet install browser QA (`dotnet new umbraco`) |
| **`Microsoft.EntityFrameworkCore.{Sqlite,SqlServer,Design}`** | `11.0.1` | `11.0.1` | Matches `Umbraco.Cms.Persistence.EFCore 19.0.0` transitive graph |
| **`Umbraco.AI.Core`** | `19.0.0` | `[19.0.0, 20.0.0)` | Targets `net11.0`, `Microsoft.Extensions.AI [11.1.0, 11.999.999)` |
| **`Umbraco.Automate.Core` & `.Testing`** | `19.0.0` | `[19.0.0, 20.0.0)` | Targets `net11.0`, requires `Umbraco.Cms.* 19.0.0` |
| **`uSync` & `uSync.BackOffice`** | `19.0.0` | `[19.0.0, 20.0.0)` | Uses `uSync/v19/` folder; shows uSync in its own top-level section by default |
| **`Umbraco.Deploy.Core`** *(reference only)* | `19.0.0` | *(no direct pkg ref)* | `Merchello.Deploy` currently uses only `Umbraco.Cms.Core` UDI APIs |
| **`@umbraco-cms/backoffice`** (npm) | `19.0.0` | `^19.0.0` | Bundles `@umbraco-ui/uui` `2.2.1` and Tiptap `3.35.1` |

### Tri-Branch Maintenance Model (Keep `v17` & `v18` Supported!)

| Release Line | Git Branch | Umbraco CMS | Target Framework | Maintenance Role |
| --- | --- | --- | --- | --- |
| **`2.x`** | `v17/main` *(tracked by `main`)* | `[17.4.0, 18.0.0)` (LTS) | `net10.0` | **Primary branch** for shared bug fixes, shared features, public docs (`main` deploys GitHub Pages), and **all shared EF Core migrations** |
| **`3.x`** | `v18/main` | `[18.0.0, 19.0.0)` (STS) | `net10.0` | Receives forward merges from `v17/main` |
| **`4.x`** | `v19/main` | `[19.0.0, 20.0.0)` (STS) | `net11.0` | **Cut from `v18/main`**; receives forward merges from `v18/main` (and houses `4.x`-only enhancements) |

> [!IMPORTANT]
> **Tri-Branch EF Core Migration Parity Rule:** Whenever a shared schema change is needed across `2.x`/`3.x`/`4.x`, ALWAYS generate the paired SQLite + SQL Server migrations **once** on `v17/main` via `.\scripts\add-migration.ps1` and merge/cherry-pick the **exact same migration files and timestamp IDs** forward `v17/main → v18/main → v19/main`. Never regenerate shared migrations separately on `v18/main` or `v19/main`, or `v2 → v4` and `v3 → v4` upgrades will collide on `__EFMigrationsHistory`.

---

## 2. Umbraco 19 & .NET 11 Breaking-Change Impact Audit (Code-Verified)

Every breaking change from Umbraco 19.0.0, .NET 11, Umbraco.AI 19, Umbraco.Automate 19, uSync 19, and Umbraco Deploy 19 has been traced directly against Merchello's codebase. Resolve every **`MUST FIX`** item before building `4.0.0`.

| # | Breaking Change (Source) | Severity | Exact Merchello Files Affected | Required Action |
| --- | --- | --- | --- | --- |
| **BC-1** | **Cookie-based backoffice auth — Server Policies** (Umbraco PR `#23484`) | **MUST FIX (Blocker)** | `src/Merchello/Authorization/MerchelloAuthorizationPolicies.cs` (L86, L209) | Currently only adds `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme`. MUST add `Umbraco.Cms.Core.Constants.Security.BackOfficeAuthenticationType` alongside OpenIddict (matching Umbraco's `BackOfficeAuthPolicyBuilderExtensions.AddAuthenticationSchemes`) or every backoffice API & SignalR hub returns `401 Unauthorized`! |
| **BC-2** | **Cookie-based backoffice auth — SignalR User Claims** (Umbraco PR `#23484`) | **MUST FIX (Blocker)** | `src/Merchello/Presence/MerchelloPresenceHub.cs` (L46–56, L307–313) | `JoinEntity()` calls `GetUserKey()` BEFORE `ResolveUserAsync()` and requires `OpenIdDictSubClaimType` or `ClaimTypes.NameIdentifier` to parse as a `Guid`. Under cookie auth, `NameIdentifier` may be the integer user ID (`-1`), silently aborting presence! Resolve `IUser` via `authorizationHelper.TryGetUmbracoUser(Context.User, out var authUser)` FIRST and read `authUser.Key`. (`MerchelloDataSyncHub.cs` already calls `TryGetUmbracoUser` first — verify it under cookie auth too.) |
| **BC-3** | **Cookie-based backoffice auth — Client Fetch, `isApiAuthReady()`, SignalR & `ActionExamples`** (Umbraco PR `#23484`) | **MUST FIX (Blocker)** | `src/Merchello/Client/src/entrypoints/entrypoint.ts` (L338–369)<br>`src/Merchello/Client/src/api/merchello-api.ts` (L6–60)<br>`src/Merchello/Client/src/shared/presence/presence.context.ts` (L161–178)<br>`src/Merchello/Client/src/product-import-export/contexts/product-import-export-workspace.context.ts` (L194–208)<br>`src/Merchello/Client/src/localization/conditions/multi-language.condition.ts` (L39–41)<br>`src/Merchello.ActionExamples/Client/src/panels/*.element.ts` (all 7 panels)<br>`src/Merchello.ActionExamples/Client/src/utils/store-headers.ts` | Umbraco 19 removes `getLatestToken()` and makes `getOpenApiConfiguration().token()` return `undefined` + log deprecation warnings on every call. Migrate to `UMB_SERVER_CONTEXT.getServerUrl()` + `credentials: "include"`, remove `Authorization: Bearer` header injection and SignalR `accessTokenFactory` (keep `withCredentials: true`). **CRITICAL:** fix `isApiAuthReady()` in `merchello-api.ts` (it currently checks `typeof apiConfig.token === 'function'`, which would always return `false`!). Guard `multi-language.condition.ts` with `isApiAuthReady()`. Update all 7 `ActionExamples` panels + `store-headers.ts`. |
| **BC-4** | **Removed obsolete 4-arg `BlockEditorConverter.ConvertToElement`** (Umbraco PR `#24015`/`#24177`/`#24285`) | **MUST FIX (Compile break)** | `src/Merchello/Services/RichTextRenderer.cs` (L189–195, L217–223) | Umbraco 19 removed the 4-argument overload (currently wrapped in `#pragma warning disable CS0618`). Switch both calls to the 5-argument signature `ConvertToElement(owner, blockItemData, PropertyCacheLevel.None, preview: false, owningPropertyCulture: null)` and delete the `#pragma` suppressions. Also verify RTE regex handles Umbraco 19's `data-key` attribute on `<umb-rte-block*>` elements (PR `#23870`). |
| **BC-5** | **New `IPublishedElement.OwningContentId` property & `IPublishedContent` cleanup** (Umbraco PR `#22448`/`#23753`) | **MUST FIX / CLEANUP** | `src/Merchello/Models/MerchelloPublishedElement.cs`<br>`src/Merchello/Services/MinimalPublishedElement.cs`<br>`src/Merchello/Models/MerchelloPublishedProduct.cs`<br>`src/Merchello/Models/MerchelloCheckoutPage.cs`<br>`src/Merchello.Tests/Models/MerchelloPublishedElementTests.cs` | Explicitly implement `public int? OwningContentId => null;` on all 4 types and add test assertions in `MerchelloPublishedElementTests.cs`. Verify whether obsolete `Parent`/`Children`/`ChildrenForAllCultures` on `MerchelloPublishedProduct` & `MerchelloCheckoutPage` are unused and remove if safe (keep `UrlSegment` until Umbraco 20). |
| **BC-6** | **`UmbContentWorkspaceContext` new write-guard members** (Umbraco PR `#24022`) | **MUST FIX** | `src/Merchello/Client/src/products/contexts/products-workspace.context.ts` (L64)<br>`src/Merchello/Client/src/products/contexts/products-workspace.context.test.ts` | `MerchelloProductsWorkspaceContext` sets `IS_CONTENT_WORKSPACE_CONTEXT = true`. Umbraco 19 requires `nameWriteGuard`, `isWritableVariant()`, and `getIsWritableVariant()` on `UmbContentWorkspaceContext`. Inspect `@umbraco-cms/backoffice@19.0.0` type definition and implement them cleanly so Umbraco 19 & Umbraco.AI 19 extensions never hit runtime `TypeError`s. |
| **BC-7** | **Property editor splits (`Single`/`Multiple`) & constant rename** (Umbraco PR `#23853`/`#24568`/`#23470`) | **MUST FIX** | `src/Merchello/Factories/MerchelloPublishedElementFactory.cs` (L126–135)<br>`src/Merchello.Site/uSync/v19/` | Replace obsolete `Constants.PropertyEditors.Aliases.DropDownListFlexible` with `MultipleDropDown`, and handle `SingleDropDown` (`Umbraco.DropDown.Single`), `SingleMediaPicker` (`Umbraco.MediaPicker.Single`), and `SingleUrlPicker` (`Umbraco.UrlPicker.Single`) in `NormalizeSourceValues()` (verify stored shapes with a unit test!). Do **NOT** copy `uSync/v18/DataTypes/*` verbatim — regenerate `uSync/v19/` cleanly (see Phase 3.7). |
| **BC-8** | **`.NET 11` `Microsoft.OpenApi` 3.10+ & Shared Framework `NU1510`** (.NET 11) | **MUST FIX** | `src/Directory.Packages.props`<br>`src/Merchello.Site/Merchello.Site.csproj`<br>`src/Merchello/Merchello.csproj` | Remove `Microsoft.OpenApi 2.11.0` pin (`Microsoft.AspNetCore.OpenApi 11` requires `Microsoft.OpenApi 3.10+`). Remove stale `10.0.16` transitive pins (`Microsoft.Bcl.Cryptography`, `Microsoft.Extensions.Identity.Core`, `System.Security.Cryptography.Pkcs`, `System.Security.Cryptography.Xml`) and re-audit with `dotnet list package --vulnerable --include-transitive`. Verify zero `NU1510` warnings (`Microsoft.Extensions.Options`/`Hosting.Abstractions`/`Configuration.Abstractions`/`Caching.Abstractions`) and verify `Merchello.csproj` OpenAPI build (add `<InterceptorsNamespaces>$(InterceptorsNamespaces);Microsoft.AspNetCore.OpenApi.Generated</InterceptorsNamespaces>` if `CS9137` occurs). |
| **BC-9** | **`.NET 11` Exact `double`-to-`decimal` conversion** (.NET 11) | **MUST AUDIT / FIX** | `src/Merchello.Core/Customers/Services/SegmentCriteriaEvaluator.cs` (L394–395)<br>`src/Merchello.Core/Tax/Handlers/TaxTransactionLifecycleHandler.cs` (L1422)<br>Any `(decimal)double` / `Convert.ToDecimal(double)` in `src/` | Under `.NET 11`, `(decimal)1.65` yields `1.6499999999999999111821580300m` instead of `1.65m`, which can break exact equality comparisons in `SegmentCriteriaEvaluator` or tax comparisons! Convert floating-point JSON/runtime values via invariant decimal string parsing (e.g. `decimal.TryParse(dbl.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result)`) or verify tests pass with exact expectations. |
| **BC-10** | **Removed config keys & Kestrel-first `launchSettings.json`** (Umbraco PR `#24015`/`#24022`/`#22427`) | **MUST FIX** | `src/Merchello.Site/appsettings.json` (L23)<br>`src/Merchello.Site/Properties/launchSettings.json`<br>`scripts/prepare-starter-template.ps1` (L196)<br>`.github/workflows/release.yml` (L271) | Remove `"AllowEditInvariantFromNonDefault": true` from `src/Merchello.Site/appsettings.json`. Reorder `launchSettings.json` so Kestrel (`Umbraco.Web.UI`) is first ahead of `IIS Express` (keep profile name `Umbraco.Web.UI` so template rename regex still works, or update regex in both scripts). Remove legacy `"MacroErrors": "Throw"` from generated `appsettings.Development.json` in `prepare-starter-template.ps1` and `release.yml`. Check any Base64 keys (`HMACSecretKey`) for `.NET 11` canonical Base64 compliance. |
| **BC-11** | **uSync 19 folder `uSync/v19` & top-level section** (uSync PR `#1156`/`#1164`) | **MUST FIX** | `src/Merchello.uSync/Models/MerchelloUSyncOptions.cs` (L14)<br>`src/Merchello.uSync/Services/Interfaces/IMerchelloUSyncService.cs`<br>`src/Merchello.uSync/Services/MerchelloUSyncService.cs`<br>`src/Merchello.Tests/uSync/MerchelloUSyncLifecycleHandlerTests.cs`<br>`src/Merchello.Tests/Audit/AuditSecurityAndGiftCardRegressionTests.cs`<br>`src/Merchello.Site/uSync/v19/` | Change default `FolderPath` from `"uSync/v18/Merchello"` → `"uSync/v19/Merchello"`. Update tests & doc comments. Regenerate `src/Merchello.Site/uSync/v19/` cleanly (delete `uSync/v18/`). Note uSync 19 appears in its own top-level **uSync** section by default (update Starter Site walkthrough docs!). |
| **BC-12** | **Backoffice conditions `permitted` default (`undefined`) & property editor variant persistence (`supportsVariantChange` removed)** (Umbraco PR `#24189`/`#24222`) | **VERIFY** | `src/Merchello/Client/src/**/conditions/*.condition.ts` (4 files)<br>`src/Merchello/Client/src/property-editors/**/*.element.ts` (6 files)<br>`src/Merchello/Client/src/automate/components/*-property-editor.element.ts` (5 files) | Confirm all 4 conditions explicitly assign `this.permitted = <boolean>` in constructor & fallback branches. Confirm all 11 property editors reset/update `_selection` cleanly when `value` changes to `undefined`/`""` or another ID without element unmount/remount (test across culture variant switches!). |
| **BC-13** | **User Group new members (`HasAccessToInvariantForVariant`, Document Blueprint start nodes)** (Umbraco PR `#23906`/`#24022`) | **VERIFY** | `src/Merchello/Composers/EnsureAdminSectionAccessHandler.cs`<br>`src/Merchello/Composers/EnsureMerchelloPermissionsHandler.cs`<br>`src/Merchello/Composers/MerchelloUserGroupPrivilegeGuardHandler.cs`<br>`src/Merchello/Upgrade/WebUpgradeEnvironmentInspector.cs`<br>`src/Merchello.Tests/` mocks | Confirm calling `userGroupService.UpdateAsync(group, SuperUserKey)` preserves Umbraco 19's `HasAccessToInvariantForVariant` and Library/Document Blueprint access on existing groups. Confirm all `Mock<IUserGroup>`, `Mock<IReadOnlyUserGroup>`, `Mock<IUser>`, `Mock<IContentTypeService>` tests compile cleanly against Umbraco 19 interfaces. |
| **BC-14** | **`.NET 11` Runtime Async opt-in** (Umbraco PR `#24109`) | **OPT-IN & TEST** | `src/Directory.Build.props` | Add `<Features>$(Features);runtime-async=on</Features>` conditioned on `'$(MSBuildProjectName)' != 'Merchello.ArchitectureAnalyzers'`. Run full test suite + browser QA; if any third-party SDK (Stripe/Braintree/PayPal/SSH.NET/EF/Moq) exhibits a runtime-async issue, document and toggle off while filing an upstream issue. |
| **BC-15** | **Umbraco Search replaces core Examine** (Umbraco PR `#23321`) | **NO BREAKING IMPACT** (`4.1+` opportunity) | *(Merchello has zero Examine references; `LuceneSearchProvider` is pure C#)* | Confirm build/runtime works cleanly with Umbraco 19's built-in Umbraco Search + `Settings > Search` dashboard. Defer `UmbracoSearchProvider` and Backoffice Global Search integration to `4.1+`. |
| **BC-16** | **Umbraco.AI 19, Umbraco.Automate 19, Umbraco Deploy 19, ImageSharp 4, Markdown** | **VERIFY (Low Risk)** | `src/Merchello.AI/`, `src/Merchello.Automate/`, `src/Merchello.Deploy/` | `Merchello.AI` does not call removed `IAIChatService`/`IAIEmbeddingService` overloads (uses `IAIEntityAdapter`/`AIToolBase`/`AIKnowledgeSetBase`). `Merchello.Automate` does not use removed config keys (`Automate:Enabled`/`Governance`/`StatementTimeout`) — verify `Umbraco.Automate.Testing 19.0.0` compiles & passes, and verify strict picker validation on Merchello's 5 pickers. `Merchello.Deploy` has no direct `Umbraco.Deploy.*` package reference. Merchello has zero direct `ImageSharp` or `HeyRed` references. |
| **BC-17** | **Pre-flight CLI upgrade scanner & package manifest fallback** | **MUST UPDATE** | `scripts/upgrade-v1-to-v2.ps1` (L154–158)<br>`src/Merchello/Composers/MerchelloPackageManifestReader.cs` (L68) | Update `scripts/upgrade-v1-to-v2.ps1` so `$major -ge 19` reports `UMBRACO_19_USE_V4` ("Use Merchello 4.x for Umbraco 19") instead of `UMBRACO_18_USE_V3` (on `v17/main` + merged forward!). Update fallback version in `MerchelloPackageManifestReader.cs` on `v19/main` to `"4.0.0"`. |

---

## 3. Execution Runbook — Step-by-Step Phases

Execute Phases 0 through 8 in order. Do **not** skip verification gates between phases.

### Phase 0: Pre-Flight Environment & Branch Sync

1. **Verify local toolchain:**
   ```powershell
   dotnet --list-sdks   # Must include 11.0.x (e.g., 11.0.101) AND 10.0.x for v17/v18 maintenance
   node -v              # Must be >= v24.13.0
   npm -v
   git status           # Must be clean (no uncommitted source changes)
   ```
2. **Sync `v17/main` and `v18/main` first** so `v19/main` starts with 100% of latest fixes (including commit `5151f9d3` QA fixes, 28-language parity, and all 23 EF Core migrations):
   ```powershell
   git fetch origin --prune --tags
   git checkout v17/main; git pull origin v17/main
   git checkout v18/main; git pull origin v18/main
   git merge v17/main   # Resolve any expected v17/v18 boundary diffs (Directory.Packages.props, Directory.Build.props, package.json, uSync/v18)
   # Run quick sanity check on v18/main if merge brought commits in:
   dotnet test src/Merchello.Tests/Merchello.Tests.csproj
   git push origin v18/main
   ```

---

### Phase 1: Cut `v19/main` Branch & Configure Tri-Branch CI/CD

1. **Create `v19/main` directly from `v18/main`** (never from `v17/main` — `v18/main` already carries Umbraco 18's `IEFCoreScope<T>`, `AddBackOfficeOpenApiDocument`, `ContentFinderByUrl`, `MerchelloPublishedElement`, `MerchelloVariantPublishedProperty`, `IDocumentUrlService`, and tree `totalBefore`/`totalAfter` changes):
   ```powershell
   git checkout v18/main
   git checkout -b v19/main
   ```
2. **Update `.github/workflows/ci.yml` on `v19/main`:**
   - Add `v19/main` to `on.push.branches` and `on.pull_request.branches`: `[main, v17/main, v18/main, v19/main]` (also add `v19/main` to `ci.yml` on `v17/main` and `v18/main` later so PR targeting stays consistent).
   - On `v19/main`, update:
     - `node-version: 24` (was `22`)
     - `dotnet-version: 11.0.x` (was `10.0.x`)
   - Also build `src/Merchello.ActionExamples/Client` in `client-tests` (optional but catches ActionExamples TypeScript regressions in CI!).
3. **Update `.github/workflows/release.yml` on `v19/main`:**
   - `inputs.version.description`: `"Version to release (example: 2.0.0, 3.0.0, 4.0.0, or 4.0.0-rc.1)"`
   - `inputs.ref.description`: `"Git ref to release from (example: v17/main, v18/main, or v19/main)"`
   - `inputs.ref.default`: `"v19/main"`
   - Both `validate-and-test` and `publish-nuget` jobs:
     - `node-version: 24`
     - `dotnet-version: 11.0.x`
   - In the emitted starter-site `appsettings.Development.json` (around L269–277), remove `"MacroErrors": "Throw"` (obsolete/removed since macros were dropped).
   - Keep the exact 10-package publish order (`Core` → `Core.Sqlite` → `Core.SqlServer` → `Testing` → `Merchello` → `AI` → `Automate` → `uSync` → `Deploy` → `StarterSite`) via NuGet Trusted Publishing (`user: leen3o`).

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
   - **DO NOT touch** `src/Merchello.ArchitectureAnalyzers/Merchello.ArchitectureAnalyzers.csproj` (MUST remain `netstandard2.0`!).
2. **Update `src/Directory.Build.props`:**
   - Change default dev version: `<Version Condition="'$(Version)' == ''">4.0.0-dev</Version>`
   - Add `.NET 11` runtime-async opt-in (excluded from Roslyn analyzer project):
     ```xml
     <PropertyGroup Condition="'$(MSBuildProjectName)' != 'Merchello.ArchitectureAnalyzers'">
       <Features>$(Features);runtime-async=on</Features>
     </PropertyGroup>
     ```
3. **Update `src/Directory.Packages.props`:**
   - Update version variables:
     ```xml
     <UmbracoCmsPackageVersion Condition="'$(UmbracoCmsPackageVersion)' == ''">[19.0.0, 20.0.0)</UmbracoCmsPackageVersion>
     <UmbracoAiPackageVersion Condition="'$(UmbracoAiPackageVersion)' == ''">[19.0.0, 20.0.0)</UmbracoAiPackageVersion>
     <UmbracoAutomatePackageVersion Condition="'$(UmbracoAutomatePackageVersion)' == ''">[19.0.0, 20.0.0)</UmbracoAutomatePackageVersion>
     <USyncPackageVersion Condition="'$(USyncPackageVersion)' == ''">[19.0.0, 20.0.0)</USyncPackageVersion>
     ```
   - Update EF Core packages to `.NET 11`:
     ```xml
     <PackageVersion Include="Microsoft.EntityFrameworkCore.Design" Version="11.0.1" />
     <PackageVersion Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.1" />
     <PackageVersion Include="Microsoft.EntityFrameworkCore.SqlServer" Version="11.0.1" />
     ```
   - Clean up **Transitive Security Pins**:
     - Remove `Microsoft.OpenApi` `2.11.0` pin (Umbraco 19 / ASP.NET Core 11 requires `Microsoft.OpenApi 3.10+`!).
     - Remove stale `.NET 10` (`10.0.16`) pins (`Microsoft.Bcl.Cryptography`, `Microsoft.Extensions.Identity.Core`, `System.Security.Cryptography.Pkcs`, `System.Security.Cryptography.Xml`), and remove direct `<PackageReference Include="Microsoft.Bcl.Cryptography" />` from `Merchello.Core.csproj` and `Merchello.Site.csproj` if no longer required on `net11.0` (verify with `dotnet restore` and `dotnet list src/Merchello.sln package --vulnerable --include-transitive`; only re-pin packages that actually show a vulnerability or downgrade warning on `net11.0`!).
     - Keep `PDFsharp` pinned at `6.2.4` (MIT license — never bump to `6.5.0+` AGPL!).
4. **Update `src/Merchello.Site/Merchello.Site.csproj` & Starter Site metadata:**
   - `Umbraco.Cms` → `Version="19.0.0"` (or latest `19.0.x` patch if released before packing)
   - `uSync` → `Version="19.0.0"`
   - Remove stale `Microsoft.Bcl.Cryptography` `10.0.16` if clean under `net11.0`
   - Update `src/Merchello.Site/.template.config/template.json` description (`"An Umbraco v19 site..."`)
   - Update `src/Merchello.StarterSite.Template/Merchello.StarterSite.Template.csproj` description (`"...scaffolds an Umbraco v19 site..."`)
5. **Update frontend npm packages (`@umbraco-cms/backoffice` → `^19.0.0`):**
   - `src/Merchello/Client/package.json`: `"@umbraco-cms/backoffice": "^19.0.0"`
   - `src/Merchello.ActionExamples/Client/package.json`: `"@umbraco-cms/backoffice": "^19.0.0"`
   - Run `npm install` in both `src/Merchello/Client` and `src/Merchello.ActionExamples/Client` to regenerate `package-lock.json` cleanly, then verify `npm audit` and inspect any TypeScript errors immediately (`npx tsc --noEmit`).

---

### Phase 3: Apply All Umbraco 19 & .NET 11 Code Migrations

Work through each sub-step and update unit/integration tests alongside every code edit.

#### 3.1 Server-Side Backoffice Cookie Auth & SignalR Hub Fixes (BC-1, BC-2)
1. **`src/Merchello/Authorization/MerchelloAuthorizationPolicies.cs`:**
   - Add a helper matching Umbraco 19's `BackOfficeAuthPolicyBuilderExtensions.AddAuthenticationSchemes`:
     ```csharp
     private static void AddBackOfficeAuthenticationSchemes(AuthorizationPolicyBuilder policy)
         => policy.AddAuthenticationSchemes(
             OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme,
             Umbraco.Cms.Core.Constants.Security.BackOfficeAuthenticationType);
     ```
   - Call `AddBackOfficeAuthenticationSchemes(policy)` in BOTH `SectionAccessMerchello` (L86) and `AddCompositePolicy` (L209).
   - Update authorization policy tests (`src/Merchello.Tests/Security/BackofficeControllerAuthorizationCoverageTests.cs` / `StartupAndOpenApiTests.cs`) to assert that EVERY Merchello backoffice policy accepts **both** `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme` and `Constants.Security.BackOfficeAuthenticationType`.
2. **`src/Merchello/Presence/MerchelloPresenceHub.cs`:**
   - Update `JoinEntity(string? entityKey)` so it resolves `IUser` via `authorizationHelper.TryGetUmbracoUser(Context.User, out IUser? authUser)` **first**, and derives `userKey = authUser.Key`! Only fall back to `GetUserKey()` + `userService.GetAsync(userKey)` when `authorizationHelper` is null or returns false (e.g. unit test mocks).
   - Add a unit test in `src/Merchello.Tests/` verifying `JoinEntity` succeeds when `Context.User` carries an integer `ClaimTypes.NameIdentifier` (e.g. `"-1"`, no `sub` GUID claim) and `IAuthorizationHelper.TryGetUmbracoUser` resolves the backoffice `IUser`.
3. **Verify `src/Merchello/DataSync/MerchelloDataSyncHub.cs`:**
   - Confirm `[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]` now automatically accepts both cookie auth and OpenIddict via `MerchelloAuthorizationPolicies`, and confirm `authorizationHelper.TryGetUmbracoUser(Context.User, out IUser? user)` + per-run RBAC/store checks work cleanly under cookie auth.

#### 3.2 Backoffice Client Auth, `isApiAuthReady()`, SignalR & `ActionExamples` (BC-3)
1. **`src/Merchello/Client/src/api/merchello-api.ts`:**
   - Default `credentials: 'include' as RequestCredentials`.
   - Track `isInitialized: false` inside `apiConfig` (set `true` when `setApiConfig(...)` is called, resettable in tests).
   - Fix `isApiAuthReady()`:
     ```typescript
     export function isApiAuthReady(): boolean {
       if (!apiConfig.isInitialized) {
         return false;
       }
       if (typeof apiConfig.isAuthorized === 'function') {
         return apiConfig.isAuthorized();
       }
       return true;
     }
     ```
   - Only attach `Authorization: Bearer ...` when an explicit optional `token` callback is supplied (primarily for unit tests / external token callers); in normal Umbraco 19 backoffice mode, `token` is `undefined` and no `Authorization` header is sent.
   - Update `src/Merchello/Client/src/api/merchello-api.test.ts` to cover cookie-only mode (`token: undefined`, `isInitialized: true`, `credentials: 'include'`, no `Authorization` header).
2. **`src/Merchello/Client/src/entrypoints/entrypoint.ts`:**
   - Import `UMB_SERVER_CONTEXT` from `@umbraco-cms/backoffice/server`.
   - Consume `UMB_SERVER_CONTEXT` to resolve `baseUrl = serverContext.getServerUrl()` (avoid calling deprecated `authContext.getOpenApiConfiguration().token()`!).
   - In `UMB_AUTH_CONTEXT` consumer:
     - Call `setApiConfig({ baseUrl, credentials: "include", storeId: () => getActiveStoreId(), isAuthorized: () => authContext.getIsAuthorized() })` (no `token` callback!).
     - Keep subscribing to `authContext.isAuthorized` (or `session$` per Umbraco 19's `@umbraco-cms/backoffice@19.0.0` types — check exact property on `UmbAuthContext`!) to trigger `preloadAuthenticatedCaches()` once authorized.
   - Update `src/Merchello/Client/src/entrypoints/entrypoint.test.ts`.
3. **SignalR client contexts (`presence.context.ts` & `product-import-export-workspace.context.ts`):**
   - Remove `UMB_AUTH_CONTEXT` token lookup (`getOpenApiConfiguration()?.token`) and remove `accessTokenFactory` from `HubConnectionBuilder.withUrl(...)`.
   - Keep `withCredentials: true` and resolve server base URL from `UMB_SERVER_CONTEXT` (`serverContext?.getServerUrl() ?? ""`) when building hub URLs.
4. **Guard `multi-language.condition.ts`:**
   - In `src/Merchello/Client/src/localization/conditions/multi-language.condition.ts`, wrap `getConfiguredLanguages()` in `if (isApiAuthReady()) { ... }` (matching `permission.condition.ts`, `store-mode.condition.ts`, and `multi-store.condition.ts`) to eliminate pre-login 401 noise.
5. **Migrate all 7 `Merchello.ActionExamples` sidebar panels:**
   - Files: `src/Merchello.ActionExamples/Client/src/utils/store-headers.ts` and all 7 `src/Merchello.ActionExamples/Client/src/panels/{customer,invoice,order,product,product-root,supplier,warehouse}-panel.element.ts`.
   - Replace `UMB_AUTH_CONTEXT` + `getOpenApiConfiguration().token` with `UMB_SERVER_CONTEXT` (`getServerUrl()`), switch `credentials: "same-origin"` → `credentials: "include"`, drop `token` parameter & `Authorization: Bearer` header in `buildMerchelloApiHeaders()`.

#### 3.3 `RichTextRenderer`, `IPublishedElement` & `MerchelloPublishedElementFactory` (BC-4, BC-5, BC-7)
1. **`src/Merchello/Services/RichTextRenderer.cs`:**
   - Lines 189–195 and 217–223: remove `#pragma warning disable CS0618` / `restore` and pass the 5th argument `owningPropertyCulture: null` to `blockEditorConverter.ConvertToElement(...)`.
   - Inspect `RichTextRenderer.cs` regex for `<umb-rte-block>` / `<umb-rte-block-inline>` to confirm it tolerates Umbraco 19's optional `data-key="..."` layout attribute alongside `data-content-key="..."` (add a unit test with both `data-content-key` and `data-key` attributes!).
2. **`IPublishedElement.OwningContentId` & `IPublishedContent`:**
   - Add `public int? OwningContentId => null;` explicitly to:
     - `src/Merchello/Models/MerchelloPublishedElement.cs`
     - `src/Merchello/Services/MinimalPublishedElement.cs`
     - `src/Merchello/Models/MerchelloPublishedProduct.cs`
     - `src/Merchello/Models/MerchelloCheckoutPage.cs`
   - Update `src/Merchello.Tests/Models/MerchelloPublishedElementTests.cs` to assert `OwningContentId` is `null` and update doc comment for Umbraco 19.
   - Check via workspace grep whether anything references `.Parent` or `.Children` on `MerchelloPublishedProduct` or `MerchelloCheckoutPage`; if unused, remove the obsolete shims (keep `UrlSegment`).
3. **`src/Merchello/Factories/MerchelloPublishedElementFactory.cs`:**
   - Replace `Umbraco.Cms.Core.Constants.PropertyEditors.Aliases.DropDownListFlexible` with `MultipleDropDown`.
   - Also check `SingleDropDown` (`Umbraco.DropDown.Single`), `SingleMediaPicker` (`Umbraco.MediaPicker.Single`), and `SingleUrlPicker` (`Umbraco.UrlPicker.Single`) in `NormalizeSourceValues()` — confirm whether persisted JSON array strings vs scalar strings round-trip cleanly through `propertyEditor.GetValueEditor().FromEditor(...)` and add unit tests in `src/Merchello.Tests/`!

#### 3.4 Backoffice Workspace Context, Conditions & Property Editors (BC-6, BC-12)
1. **`src/Merchello/Client/src/products/contexts/products-workspace.context.ts`:**
   - Check `@umbraco-cms/backoffice/content` (`UmbContentWorkspaceContext`) in `node_modules/@umbraco-cms/backoffice` after `npm install`.
   - Implement `nameWriteGuard`, `isWritableVariant()`, and `getIsWritableVariant()` to match Umbraco 19's exact interface contract, and add tests to `products-workspace.context.test.ts`.
2. **Audit all 4 backoffice conditions (`UmbConditionBase`):**
   - `permission.condition.ts`, `multi-language.condition.ts`, `store-mode.condition.ts`, `multi-store.condition.ts`: verify every code path explicitly sets `this.permitted = true | false` (never left `undefined`).
3. **Audit all 11 custom property editors (`supportsVariantChange` removed):**
   - Inspect all 6 editors under `src/Merchello/Client/src/property-editors/` and all 5 under `src/Merchello/Client/src/automate/components/`: confirm that setting `el.value = undefined` or switching `el.value` from `"id-a"` → `"id-b"` → `undefined` immediately clears/reloads `_selection` cleanly (stale state when switching language variants in Umbraco 19 is a classic bug!).

#### 3.5 `.NET 11` Precision, Manifest Version & Upgrade Script Fixes (BC-9, BC-17)
1. **Audit `(decimal)double` and `Convert.ToDecimal(double)` sites for `.NET 11` exact conversion:**
   - Inspect `src/Merchello.Core/Customers/Services/SegmentCriteriaEvaluator.cs` (L394–395) and `src/Merchello.Core/Tax/Handlers/TaxTransactionLifecycleHandler.cs` (L1422), plus run a grep across `src/` for any other `double`/`float` → `decimal` conversions.
   - Where values originate from JSON/numeric criteria (e.g., `SegmentCriteriaEvaluator`), parse via `decimal.TryParse(dbl.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result)` (and `"G7"` for `float`) so `1.65d` converts to `1.65m` rather than `1.6499999999999999111821580300m`. Add a regression test for `(double)1.65` in `SegmentCriteriaEvaluatorTests`!
2. **`src/Merchello/Composers/MerchelloPackageManifestReader.cs`:**
   - Update fallback version (L68) from `"2.0.0"` to `"4.0.0"` on `v19/main` (and verify `MerchelloPackageManifestReaderTests.cs`).
3. **`scripts/upgrade-v1-to-v2.ps1`:**
   - Update L154–158 so `$major -eq 18` recommends `3.x` (`UMBRACO_18_USE_V3`) and `$major -ge 19` recommends `4.x` (`UMBRACO_19_USE_V4`, noting `.NET 11` + cookie auth + `uSync/v19`!). *(Apply this improvement on `v17/main` too and merge forward so users running the script from `main` get accurate v19/v4 guidance!)*

#### 3.6 `Merchello.uSync` & `Merchello.Site` Configuration Cleanup (BC-10, BC-11)
1. **`src/Merchello.uSync`:**
   - `Models/MerchelloUSyncOptions.cs`: change default `FolderPath` to `"uSync/v19/Merchello"`.
   - Update XML doc comments in `IMerchelloUSyncService.cs` & `MerchelloUSyncService.cs`.
   - Update tests in `MerchelloUSyncLifecycleHandlerTests.cs` and `AuditSecurityAndGiftCardRegressionTests.cs`.
2. **`src/Merchello.Site/appsettings.json`:**
   - Remove `"AllowEditInvariantFromNonDefault": true` (removed in Umbraco 19).
   - Confirm `"ModelsBuilder": { "ModelsMode": "SourceCodeManual" }` stays explicit.
3. **`src/Merchello.Site/Properties/launchSettings.json`:**
   - Reorder `profiles` so `"Umbraco.Web.UI"` (Kestrel) is first and `"IIS Express"` is second (matching Umbraco 19 PR `#22427`, while preserving `"Umbraco.Web.UI"` so `prepare-starter-template.ps1` and `release.yml` rename it to `"Merchello.Site.Web"` cleanly).
4. **`scripts/prepare-starter-template.ps1`:**
   - Remove `"MacroErrors": "Throw"` from the emitted `appsettings.Development.json` (L195–197).
5. **Regenerate `src/Merchello.Site/uSync/v19/` cleanly (CRITICAL — DO NOT blind-copy `uSync/v18/DataTypes/*`!):**
   - Remember Umbraco 19 splits Data Types (`Umbraco.MediaPicker.Single`, `Umbraco.UrlPicker.Single`, `Umbraco.DropDown.Single`, `Umbraco.Label.*`, `Umbraco.Slider.Range`, `validationRange`/`validationLimit`) and renames default Data Types on new installs. Importing old `uSync/v18/DataTypes/*` files onto a fresh Umbraco 19 database **reverts** Data Types back to legacy editors!
   - **Procedure:**
     1. Temporarily delete `src/Merchello.Site/umbraco/Data/*.sqlite.db*` and keep `uSync/v18/` aside while migrating.
     2. Boot `Merchello.Site` on Umbraco 19 with a temporary copy of `uSync/v18/` (or upgrade an existing v18 SQLite DB to Umbraco 19 so Umbraco's built-in v19 Data Type migrations run cleanly!), then open **uSync** (top-level section in uSync 19!) and run **Export** into `uSync/v19/`.
     3. Inspect `src/Merchello.Site/uSync/v19/` carefully:
        - Delete `src/Merchello.Site/uSync/v18/` completely.
        - **Remove built-in Umbraco default DataType/MemberType configs** if they conflict with fresh Umbraco 19 installs (just as commit `2b25ef79` removed `MerchelloProductDescriptionTipTap.config` and `MemberTypes/member.config` for v18 — verify that importing `uSync/v19/` onto a brand-new blank Umbraco 19 database produces **0 errors** and **0 Data Type regressions**!).
        - Verify `MerchelloCollectionPickerSingle.config`, all Starter Site `ContentTypes/*`, `Templates/*`, `Languages/*`, `Content/*`, and `usync.config` import cleanly on a brand-new empty SQLite database!
        - Check `Merchello.Site.csproj` for any stale `<_ContentIncludedByDefault Remove="uSync\v18\..." />` entries and update/remove them.

---

### Phase 4: Automated Build, Analyzer, Security & Local Pack Gate

Run EVERY command below on `v19/main` and confirm **0 errors, 0 unexpected warnings, 100% tests passing**:

```powershell
# 1. Build & test main Backoffice + Checkout + Storefront Widgets frontend
Push-Location src/Merchello/Client
npm ci
npm run build   # runs test:run, build:backoffice, build:checkout, build:widgets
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
dotnet test src/Merchello.Tests/Merchello.Tests.csproj -c Release --no-build
if ($LASTEXITCODE -ne 0) { throw ".NET tests failed" }

# 5. Pack all 10 packages into local NuGet feed for Phase 5 real-world install/upgrade QA
$localVer = "4.0.0-local.1"
$localFeed = Join-Path (Get-Location) "NugetSource"
if (Test-Path $localFeed) { Remove-Item "$localFeed\*.nupkg","$localFeed\*.snupkg" -Force }
New-Item -ItemType Directory -Force -Path $localFeed | Out-Null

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

# Verify all 10 .nupkg files exist in NugetSource/
Get-ChildItem $localFeed -Filter "*.$localVer.nupkg" | Select-Object Name
```

**Checklist Gate before Phase 5:**
- [ ] Zero compile warnings (`NU1510`, `CS0618`, `CS9137`, Roslyn `MERCH*` analyzers).
- [ ] Zero vulnerable packages reported by `dotnet list package --vulnerable --include-transitive`.
- [ ] All Vitest client tests (including 28-language localization parity + `entrypoint.test.ts` + `merchello-api.test.ts` + `storefront-widgets.test.ts`) pass.
- [ ] All xUnit backend tests pass (including `BackofficeControllerAuthorizationCoverageTests`, `MerchelloPublishedElementTests`, `MerchelloPackageManifestReaderTests`, `UpgradeAssistantServiceTests`, `MerchelloAutomateIntegrationTests`, `MerchelloAIToolAuthorizerTests`, `MerchelloUSyncLifecycleHandlerTests`).
- [ ] All **10** `4.0.0-local.1` `.nupkg` files exist in `NugetSource/`.

---

## 4. Phase 5: Manual Browser QA Matrix — All Fresh Installs & All Upgrade Paths

> [!CAUTION]
> **Umbraco 19 Localhost Cookie Collision Trap (PR `#23484`):** Because Umbraco 19 uses cookie-based backoffice auth and RFC 6265 cookies are **not port-scoped**, running two test sites on `https://localhost:<portA>` and `https://localhost:<portB>` in the same browser profile causes them to overwrite each other's backoffice auth cookie!
>
> **Mandatory Isolation Rule:**
> 1. Run every QA scenario in a clean directory outside the repo (e.g. `C:\Temp\merchello-v19-qa\<scenario>`).
> 2. Set a unique `"Umbraco": { "CMS": { "Security": { "AuthCookieName": "UMB_QA_<SCENARIO>" } } }` in each test site's `appsettings.Development.json` (or test one site at a time in a fresh incognito/private browser window).
> 3. Stop each running `dotnet run` process before moving to the next scenario so SQLite files and ports stay clean.

Use a real browser (with DevTools Console + Network open on every page!) or the built-in browser agent to walk through **all 8 scenarios (A–H)** below. Capture screenshots of any UI glitch or anomaly.

### Scenario A: `src/Merchello.Site` Direct Dev Run (SQLite, Fresh DB + uSync v19 + Seed Data)
- **Setup:** Delete `src/Merchello.Site/umbraco/Data/*.sqlite.db*`, set `Merchello:InstallSeedData = true` in `appsettings.Development.json`, run `dotnet run --project src/Merchello.Site`.
- **Manual Browser Verification:**
  - [ ] Complete Umbraco 19 installer (SQLite) → logs into Backoffice cleanly via cookie auth.
  - [ ] Open top-level **uSync** section → **Import** `uSync/v19/` → **0 errors**, all Content Types, Data Types (`MerchelloCollectionPickerSingle`), Templates, and Storefront Content nodes created.
  - [ ] Open **Merchello** section → **Setup Wizard** launches → test **Simple Mode** vs **Advanced Mode** selection, set store name/currency/tax/shipping, install Sample Data on Step 5.
  - [ ] Open Storefront `/` → verify Hero, Category cards (`IDocumentUrlService`), Product cards, live `<merchello-product-search>`, `<merchello-country-switcher>`, `<merchello-mini-cart>`.
  - [ ] Open a Product detail page (`/products/...`) → add variant + add-on to basket → open `/checkout` → select shipping quote → apply discount code → complete payment with **Purchase Order** (`PO-V19-001`) → verify `/checkout/confirmation/{id}` renders line item images, totals, and confirmation token cookie cleanly.
  - [ ] Return to Backoffice **Orders** → confirm `PO-V19-001` order appears, inspect detail, create shipment, issue partial refund.
  - [ ] DevTools: **0 console errors, 0 `401`/`403`/`500` responses, 0 `getOpenApiConfiguration().token` deprecation warnings**.

### Scenario B: Starter Site Template Install (`dotnet new merchello-starter` from Local `4.0.0-local.1` Feed)
- **Setup:**
  ```powershell
  $qaRoot = "C:\Temp\merchello-v19-qa\B-starter-site"
  New-Item -ItemType Directory -Force -Path $qaRoot | Out-Null
  # Create nuget.config pointing to local NugetSource + nuget.org
  dotnet new uninstall Umbraco.Community.Merchello.StarterSite 2>$null
  dotnet new install "c:\Projects\Merchello\NugetSource\Umbraco.Community.Merchello.StarterSite.4.0.0-local.1.nupkg"
  Push-Location $qaRoot
  dotnet new merchello-starter -n QaStarterStore
  # Add local NugetSource in QaStarterStore/nuget.config so 4.0.0-local.1 resolves
  dotnet restore QaStarterStore/QaStarterStore.slnx
  dotnet build QaStarterStore/QaStarterStore.slnx
  dotnet run --project QaStarterStore/QaStarterStore.Web
  Pop-Location
  ```
- **Manual Browser Verification:**
  - [ ] Project restores and compiles with **0 errors**, targets `net11.0`, references `Umbraco.Cms 19.0.0`, `uSync 19.0.0`, and `Umbraco.Community.Merchello 4.0.0-local.1` (zero leftover `<ProjectReference>`).
  - [ ] Umbraco 19 setup → uSync v19 import → Merchello Setup Wizard + Seed Data → complete end-to-end storefront + checkout + backoffice order check.
  - [ ] Verify `/App_Plugins/Merchello/js/checkout/checkout-app.js`, `css/checkout.css`, and storefront widget bundles return `200 OK`.
  - [ ] Clean up template afterwards: `dotnet new uninstall Umbraco.Community.Merchello.StarterSite`.

### Scenario C: Fresh Standard Umbraco 19 Site + NuGet Package Install (Bare Site — No Starter Views, No uSync)
- **Setup:**
  ```powershell
  dotnet new install Umbraco.Templates::19.0.0
  $qaRoot = "C:\Temp\merchello-v19-qa\C-fresh-nuget"
  New-Item -ItemType Directory -Force -Path $qaRoot | Out-Null
  Push-Location $qaRoot
  dotnet new umbraco -n QaFreshUmbraco19
  # Add nuget.config with local NugetSource + nuget.org
  dotnet add QaFreshUmbraco19 package Umbraco.Community.Merchello --version 4.0.0-local.1 --prerelease
  # Wire .AddMerchello() in QaFreshUmbraco19/Program.cs
  dotnet run --project QaFreshUmbraco19
  Pop-Location
  ```
- **Manual Browser Verification:**
  - [ ] Fresh boot runs `RunMerchMigration` cleanly on SQLite (0 migration errors).
  - [ ] Complete Setup Wizard in **Simple Mode** → confirm **Logistics** sidebar group is hidden; create a product manually with variants; verify **Simple Mode** default managed warehouse is auto-assigned.
  - [ ] Switch to **Advanced Mode** in **Store Settings** → confirm **Logistics** group (Warehouses, Suppliers, Fulfilment Providers) appears reactively without full hard refresh.
  - [ ] Create and publish 1 minimal Umbraco Home content node → visit `/checkout` and virtual product route → verify embedded RCL checkout views render cleanly with zero host view overrides.
  - [ ] Visit `/umbraco/openapi` → confirm both **Merchello Backoffice API** and **Merchello Storefront API** appear in definition selector, load valid OpenAPI 3.1 JSON (`/umbraco/openapi/merchello.json`, `/umbraco/openapi/merchello-storefront.json`), and test OAuth2 **Authorize** + executing a Backoffice endpoint.

### Scenario D: Companion Packages Install (`AI`, `Automate`, `uSync`, `Deploy`, `ActionExamples`)
- **Setup:** Into Scenario C (or a cloned copy `D-companions`), install:
  - `Umbraco.AI` (`19.0.0`) + `Umbraco.Community.Merchello.AI` (`4.0.0-local.1`)
  - `Umbraco.Automate` (`19.0.0`) + `Umbraco.Community.Merchello.Automate` (`4.0.0-local.1`)
  - `uSync` (`19.0.0`) + `Umbraco.Community.Merchello.uSync` (`4.0.0-local.1`)
  - `Umbraco.Community.Merchello.Deploy` (`4.0.0-local.1`)
  - Reference `Merchello.ActionExamples` (on `Merchello.Site` dev run)
- **Manual Browser Verification:**
  - [ ] App boots cleanly with **0 DI / composer / startup errors**.
  - [ ] **Umbraco.AI 19:** Open a Merchello Product, Order, and Customer workspace → confirm AI entity adapters resolve context, `MerchelloKnowledgeSet` & all 25 tools appear under Umbraco.AI tool scopes, and `MerchelloProductsWorkspaceContext` throws zero JS errors (`nameWriteGuard`/`isWritableVariant`!).
  - [ ] **Umbraco Automate 19:** Open Automate workflow editor → verify Merchello's 36 triggers and 30 actions appear, add an action using each of Merchello's 5 custom pickers (`StorePicker`, `WarehousePicker`, `CustomerSegmentPicker`, `ProductFeedPicker`, `ServerSideActionPicker`), verify selecting & saving passes Umbraco Automate 19's strict picker validation!
  - [ ] **Merchello.uSync 19:** Trigger a uSync Export → confirm `uSync/v19/Merchello/{storeKey}.json` & `.config` are written cleanly (zero secrets/PII); modify a setting, run uSync Import → confirm config restores cleanly.
  - [ ] **Merchello.ActionExamples:** Open all **7** custom sidebar action panels (Order, Invoice, ProductRoot, Product, Customer, Warehouse, Supplier) → confirm every panel fetches live JSON via **cookie auth** (`200 OK`, no `Authorization: Bearer`, no console warnings).

### Scenario E: Direct Upgrade — Merchello `v1.0.1` (Umbraco 17.x) → Merchello `4.0.0` (Umbraco 19.0.0)
- **Step 1 — Build authentic `v1.0.1` baseline (`C:\Temp\merchello-v19-qa\E-upgrade-v1-to-v4`):**
  1. Create an Umbraco `17.x` (`net10.0`) site with `Umbraco.Community.Merchello` `1.0.1` from `nuget.org` (`dotnet new umbraco` using `Umbraco.Templates::17.4.0` or `17.8.2` + `dotnet add package Umbraco.Community.Merchello --version 1.0.1`).
  2. Boot the `v1.0.1` site and seed realistic v1 production state:
     - Install sample data or create at least 2 products, 1 warehouse, 1 supplier, 1 paid order, **1 unpaid checkout invoice** (to test `UnpaidInvoiceExpirationJob` auto-pause!), and 1 digital product.
     - Add a plaintext webhook subscription secret or provider credential (to verify `dp::v1::` encryption step!).
     - Create a non-Admin User Group (e.g. `"Store Staff"`) with **Content** section access only (no `Merchello.Section` yet).
     - Put v1 merchant keys in `appsettings.json` (e.g., `Merchello:Store:Name`, `Merchello:StoreCurrencyCode`) and drop a sample custom `Views/Checkout/_AddressForm.cshtml` override to trigger Step 4 findings.
     - Verify `v1.0.1` storefront & backoffice work, then shut down and **back up the SQLite DB** (`Umbraco.sqlite.db.v1-backup`).
- **Step 2 — Run Pre-Flight & Upgrade to Umbraco 19 + Merchello `4.0.0-local.1`:**
  1. Run `.\scripts\upgrade-v1-to-v2.ps1 -Path C:\Temp\merchello-v19-qa\E-upgrade-v1-to-v4` → verify it flags `UMBRACO_MIN_VERSION` / `v1` refs, `Views/Checkout/_AddressForm.cshtml`, and v1 `appsettings.json` keys.
  2. Empty media recycle bin (per Umbraco 17→19 guide).
  3. Update `.csproj`: `<TargetFramework>net11.0</TargetFramework>`, `Umbraco.Cms` → `19.0.0`, `Umbraco.Community.Merchello` → `4.0.0-local.1` (using local `NugetSource`).
  4. Remove any removed Umbraco 19 `appsettings.json` keys (e.g. `AllowEditInvariantFromNonDefault`).
  5. Build and boot (`dotnet run`).
- **Step 3 — Manual Browser Verification:**
  - [ ] Umbraco 17 → 19 core migrations + all 23+ Merchello EF Core migrations complete with **0 errors**.
  - [ ] Logs confirm `UpgradeDetectionHelper.IsV1ToV2Upgrade == true`, `StoreMode.Advanced` preserved, and `UnpaidInvoiceExpirationJob` auto-paused.
  - [ ] **Cache-buster check:** DevTools Network shows `/App_Plugins/Merchello/merchello.js` loaded with `?umb__rnd=4.0.0-local.1` (no stale v1 cached bundle!).
  - [ ] Sign in as Admin (Umbraco 19 cookie auth) → open **Merchello** → **4-Step Upgrade Assistant** launches automatically!
  - [ ] **Step 1 (Permissions & Mode):** Verify `"Store Staff"` is flagged; use 1-click grant (`Merchello.Section` + `Store Manager` preset); confirm under **Users > User Groups** that `"Store Staff"` has Merchello verbs AND preserved Umbraco 19 settings (`Allow editing shared content` / `Library`).
  - [ ] **Step 2 (Settings, Secrets & Invoices):** Click **Import to Backoffice Settings**, click **Encrypt All Secrets Now** (verify `dp::v1::` prefix in DB), and click **Protect Legacy Invoices & Resume Job** (verify legacy unpaid invoice is protected!).
  - [ ] **Step 3 (Security & Providers):** Click **Generate 64-Char Secret** for `DownloadTokenSecret` and inspect all provider/webhook/Data Protection checks.
  - [ ] **Step 4 (Views, Extensions & Finish):** Confirm `Views/Checkout/_AddressForm.cshtml` is flagged with exact file path; delete the obsolete override, re-audit, and complete/dismiss the assistant.
  - [ ] Verify pre-existing v1 products, orders, and customers open cleanly and a new test order completes end-to-end.

### Scenario F: Direct Upgrade — Merchello `2.x` (Latest `v17/main` on Umbraco 17 LTS) → Merchello `4.0.0` (Umbraco 19.0.0)
- **Step 1 — Build populated `2.x` baseline (`C:\Temp\merchello-v19-qa\F-upgrade-v2-to-v4`):**
  1. Create an Umbraco `17.8.2` (`net10.0`) site with latest published `2.x` (`Umbraco.Community.Merchello`, `.AI`, `.Automate`, `.uSync`, `.Deploy`) — e.g. `2.6.0` (or locally packed `v17/main`).
  2. Configure & populate rich `2.x` features:
     - Multi-Store (2 stores + 1 store-specific payment provider override with encrypted `dp::v1::` secret).
     - Markets & Fixed Price List, Gross Pricing toggle test, 2nd Umbraco language + product translation.
     - 1 Bundle product, 1 Subscription product, 1 Gift Card, 1 Draft Order, 1 Custom Order Status.
     - 1 Element Type attached to a ProductRoot with Dropdown, Media Picker, URL Picker, and TipTap Rich Text + Block properties.
     - Non-Admin User Group with partial Merchello permissions + a Refund Cap (e.g. `£50`).
     - Enable MCP server (`Merchello:Mcp:AllowEnable = true`).
  3. Shut down, empty media recycle bin, and back up DB (`Umbraco.sqlite.db.v2-backup`).
- **Step 2 — Upgrade to Umbraco 19 (`19.0.0`) + Merchello `4.0.0-local.1`:**
  1. Switch TFM to `net11.0`; upgrade `Umbraco.Cms`, `Umbraco.AI`, `Umbraco.Automate`, `uSync` to `19.0.0`, and all `Umbraco.Community.Merchello.*` packages to `4.0.0-local.1`.
  2. Remove removed v19 `appsettings.json` keys (`AllowEditInvariantFromNonDefault`, etc.).
  3. Boot app.
- **Step 3 — Manual Browser Verification:**
  - [ ] **Zero EF Core migration errors or duplicate table/column collisions** (verifies `v17/main → v19/main` migration ID parity!).
  - [ ] **Upgrade Assistant does NOT falsely launch** (`IsV1ToV2Upgrade == false`).
  - [ ] All `2.x` entities survive intact: both stores, store-scoped provider credentials decrypt cleanly, Markets/Price Lists, Bundle, Subscription, Gift Card, Draft Order, Custom Status, Translations, Refund Cap, and MCP settings.
  - [ ] Open the Product with an Element Type → verify Umbraco 19's migrated Data Types (Single Media Picker, Single Dropdown, Single URL Picker, TipTap RTE with blocks) render properly in **both** Backoffice Product Editor AND Storefront Product Page!
  - [ ] Sign in as the non-Admin RBAC user → confirm sidebar hides unauthorized groups, refund cap (`£50`) still blocks over-cap refunds, and Umbraco 19's new **Allow editing shared content** / **Library** permissions weren't broken.

### Scenario G: Direct Upgrade — Merchello `3.x` (Latest `v18/main` on Umbraco 18) → Merchello `4.0.0` (Umbraco 19.0.0)
- **Step 1 — Build populated `3.x` baseline (`C:\Temp\merchello-v19-qa\G-upgrade-v3-to-v4`):**
  1. Create an Umbraco `18.3.2` (`net10.0`) site with latest `3.x` (`3.6.0` or locally packed `v18/main`, e.g., via `3.x` Starter Site template + uSync v18 import + seed data + a variant Element Type property exercising `MerchelloVariantPublishedProperty`).
  2. Place 1 test order, verify `/umbraco/openapi` works, shut down, back up DB (`Umbraco.sqlite.db.v3-backup`).
- **Step 2 — Upgrade to Umbraco 19 (`19.0.0`) + Merchello `4.0.0-local.1`:**
  1. Update TFM `net10.0` → `net11.0`, `Umbraco.Cms` → `19.0.0`, `uSync` → `19.0.0`, `Umbraco.Community.Merchello` → `4.0.0-local.1`.
  2. Remove `AllowEditInvariantFromNonDefault` from `appsettings.json`.
  3. Boot app.
- **Step 3 — Manual Browser Verification:**
  - [ ] Umbraco 18 → 19 migrations + Merchello `RunMerchMigration` complete with **0 errors**.
  - [ ] Export/migrate uSync folder from `uSync/v18` → `uSync/v19` cleanly without reverting Umbraco 19 migrated Data Types!
  - [ ] Product Element Type (invariant + variant properties) renders cleanly on storefront (`MerchelloPublishedElement` + `OwningContentId`) and in Backoffice.
  - [ ] `/umbraco/openapi` loads `merchello` and `merchello-storefront` OpenAPI 3.1 docs with zero schema errors.
  - [ ] Complete a new checkout order end-to-end.

### Scenario H: SQL Server Verification (Fresh Install + One Upgrade Path)
- **Setup:** Point Scenario C (fresh) and Scenario F (`v2 → v4` or `v3 → v4`) at SQL Server / LocalDB (`Microsoft.Data.SqlClient`) with explicit `Command Timeout=60` in the connection string (verifying Umbraco 19's removal of the `Connect Timeout` fallback!).
- **Manual Browser Verification:**
  - [ ] `Merchello.Core.SqlServer` EF Core 11 migrations (including all paired filtered unique indexes `WHERE [StoreId] IS NULL` / `IS NOT NULL`) apply cleanly on SQL Server.
  - [ ] Verify `shareUmbracoConnection: true` works under concurrent backoffice browsing + background jobs (no MARS/savepoint errors).
  - [ ] Complete a test order and verify background jobs tick cleanly in logs.

---

## 5. Phase 6: Backoffice Admin UI, UX & Umbraco 19 Visual Audit

Perform a thorough manual walkthrough of the **entire Merchello Backoffice Admin** in Chrome/Edge on Umbraco 19 (at both desktop `1440×900` and compact `1024×768` viewports, with DevTools Console & Network open). Follow [docs/internal/backoffice-ui.md](../internal/backoffice-ui.md) as the visual & interaction bar.

### 6.1 DevTools, Cookie Auth & Real-Time SignalR Gate
- [ ] **Zero Console Errors / Warnings:** No uncaught exceptions, no missing localization keys (`#merchello*` raw strings), no Umbraco 19 `getOpenApiConfiguration().token()` or `tryExecuteAndNotify` deprecation warnings.
- [ ] **Cookie-Only Network Requests:** Inspect XHR/fetch requests to `/umbraco/api/v1/*` → every request sends the Umbraco 19 `httpOnly` auth cookie, **zero** requests carry `Authorization: Bearer ...`, and **zero** unexpected `401`/`403`/`404`/`500` responses occur.
- [ ] **SignalR Presence (`MerchelloPresenceHub`):** Open the same Order and Product detail page in two separate browser profiles (2 different backoffice users) → confirm **live presence avatars appear in the header** (validates BC-1 & BC-2 cookie-auth user resolution!).
- [ ] **SignalR DataSync (`MerchelloDataSyncHub`):** Run a small CSV Product Import in **Product Import & Export** → confirm live real-time progress bar updates over SignalR without falling back to error states.
- [ ] **Session Expiry & User Switch:** Sign out and sign in as a different user (with different permissions/stores) → confirm permissions store and active store switcher reset cleanly (Umbraco 19 PR `#24382`).

### 6.2 Section-by-Section UI & UX Visual Checklist
Verify layout spacing (`--uui-size-layout-*`), UUI `2.2.1` component alignment, `modalLayoutStyles` pinned footers, `uui-select` carets, `tabular-nums` alignment, warning badge contrast (`#8a6500` + `#fff` text), keyboard focus rings, and empty/loading/error states on EVERY area:

1. **Navigation Shell & Header:**
   - [ ] **Grouped RBAC Sidebar:** All 4 groups (`Sales`, `Catalog & Marketing`, `Logistics`, `Configuration & Developer`) render cleanly; toggle Simple ↔ Advanced Mode and verify `Logistics` toggles reactively; test a restricted user group to confirm zero empty sidebar groups.
   - [ ] **Multi-Store Switcher:** Hidden in single-store mode; pinned at sidebar top in multi-store mode; switching stores intercepts unsaved changes (`merchello:before-store-change`) and refreshes lists/settings.
2. **Overview & Diagnostics:**
   - [ ] **Overview Dashboard:** Monthly KPI cards, `chart.js` revenue/orders chart, Getting Started checklist, Setup Wizard re-launch button.
   - [ ] **Health Checks:** Run all Merchello health checks; verify zero false failures on Umbraco 19.
   - [ ] **Analytics / Reporting:** Date range selector, charts, CSV exports (verify `OrdersExport` composite permission enforcement).
3. **Sales & Orders:**
   - [ ] **Orders List & Order Detail:** Filters, search toolbar alignment (`.search-box` + `.header-actions`), status chips (check compact warning chip contrast under UUI 2.2.1!), Edit Order modal, Shipments / Fulfilment modal, Payment Capture / Void / Refund modal (with refund cap display), Timeline & Notes.
   - [ ] **Draft Orders & Quotes:** Create draft order, add line items/customer, generate payment link, convert to invoice.
   - [ ] **Abandoned Checkouts:** List, detail, recovery trigger, stats.
   - [ ] **Custom Order Statuses & Document Templates:** Create/edit status colors, preview invoice/packing-slip PDF template.
4. **Catalog & Marketing:**
   - [ ] **Products List & Product Detail Workspace:** Core fields (`umb-property` inside `umb-property-dataset`), TipTap Rich Text Editor (test inserting inline block AND an Umbraco 19 reusable **Library** block!), Images picker, Variants tab & Variant Batch Update modal, Add-On options, Digital Product settings, SEO/Feeds tab, Element Type custom properties tab, `Ctrl/Cmd+S` save shortcut & unsaved-changes discard modal.
   - [ ] **Product Bundles, Collections, Filters, Product Types:** Create/edit modals (verify pinned footer buttons, neutral Cancel on left, primary Save on right).
   - [ ] **Discounts, Upsells, Gift Cards, Subscriptions:** Composable discount rules & coupon codes, upsell rules + analytics, gift card issuance/redemption history, subscription management.
   - [ ] **Customers & Customer Segments:** Customer list/detail, merge & GDPR erase flows, segment criteria builder (verify decimal threshold comparisons on `.NET 11`!).
5. **Logistics (Advanced Mode):**
   - [ ] **Warehouses, Shipping Options (Flat-Rate & Dynamic Carriers), Suppliers, Fulfilment Providers:** Provider install/configure/test modals, masked secret inputs (`********`).
6. **Configuration & Developer:**
   - [ ] **Stores & Store Settings:** `Stores` sits above `Store Settings`; verify Store Settings headline/save button clearly names the active store and guards `All Stores`; verify all tabs (General, Currency, Tax & Gross Pricing, Checkout Branding, Policies, Order Terms, UCP, etc.).
   - [ ] **Markets, Price Lists & Multi-Language Translations:** Create market + fixed price list; test product translations UI; switch current backoffice user language to **Arabic (`ar`) or Hebrew (`he`)** and **German (`de`)** → confirm localized strings, locale number/date formatting, and **RTL mirroring** look crisp in Umbraco 19!
   - [ ] **Payment, Tax, Address Lookup & Exchange Rate Providers:** Open **Test Provider Modal** on a payment provider and tax provider; verify SVG icons render cleanly via DOMPurify sanitization.
   - [ ] **Emails & Webhooks:** Preview an email template inside sandboxed `<iframe sandbox="" srcdoc>`; inspect webhook subscription modal (HMAC/Bearer/Basic auth) & delivery logs.
   - [ ] **Product Feeds, Product Import/Export (DataSync), Config Sync:** Verify export/import/diff preview UIs.
   - [ ] **Built-In MCP Server & Deep-Link Modals:** Open MCP Settings; test `?mcpAuthorize=`, `?mcpProposal=`, and `?mcpHandoff=` deep-link modals to verify Umbraco 19's router does **not** prematurely dismiss the modal (`replaceState` deferred to `finally`).
7. **Umbraco 19 Core Backoffice Surfaces:**
   - [ ] **Content Section — Custom Property Editors + Variant Switching:** Create a culture-variant Document Type with Merchello pickers (`Collection Picker`, `Product Picker`, `Filter Group Picker`, `Filter Value Picker`, `Product Type Picker`, `Google Shopping Category Picker`). Set different values on `en-US` vs a 2nd language and switch between variants repeatedly (and in split-view!) — confirm values update accurately without stale DOM state (`supportsVariantChange` removal check!).
   - [ ] **Users > User Groups:** Edit a User Group → verify Merchello permissions section, refund caps, store access, AND Umbraco 19's **Allow editing shared content** + **Library / Document Blueprints** settings all save cleanly together.
   - [ ] **Settings > Search & Library Sections:** Verify Umbraco 19's built-in Search dashboard indexes cleanly and Library Elements work seamlessly.

---

## 6. Phase 7: Update All Documentation, Marketplace Metadata, Agent Guides & `llms.txt`

> [!IMPORTANT]
> **Where Public Docs Deploy From:** `.github/workflows/docs.yml` builds and publishes GitHub Pages from **`main`** (`v17/main`). Therefore, update all shared public docs, Marketplace files, root `AGENTS.md`, and `skills/` on **`v17/main`** (synced to `main`), then merge forward to `v18/main` and `v19/main` so all three branches stay aligned! Keep branch-specific internal version numbers (`src/Directory.Packages.props`, `docs/internal/architecture.md` CPM line) accurate per branch.

### 7.1 Public Documentation Site (`docs/documentation/`, `mkdocs.yml`, `scripts/generate-llms-txt.ps1`)
Update EVERY file below so **all three actively supported lines** — **`2.x` (Umbraco 17 LTS / `.NET 10`)**, **`3.x` (Umbraco 18 / `.NET 10`)**, and **`4.x` (Umbraco 19 / `.NET 11`)** — are documented accurately:

- [ ] `mkdocs.yml`: update `site_description` to list Umbraco 17 LTS (`v2`), Umbraco 18 (`v3`), and Umbraco 19 (`v4`).
- [ ] `scripts/generate-llms-txt.ps1`: update fallback `$siteDescription` (L32).
- [ ] `docs/documentation/index.md`: update version badges/compatibility callouts for Umbraco 17 LTS (`2.x`), 18 (`3.x`), and 19 (`4.x`).
- [ ] `docs/documentation/getting-started/installation.md`:
  - Prerequisites: `.NET 10 SDK` (`2.x`/`3.x`) or **`.NET 11 SDK` (`4.x` / Umbraco 19)**.
  - Expand compatibility matrix to 3 rows (`2.x`, `3.x`, **`4.x`** with `[19.0.0, 20.0.0)` for CMS, `Umbraco.AI.Core`, `Umbraco.Automate.Core`, and `uSync.BackOffice`).
  - Update Starter Site & NuGet install commands to explain picking `2.x`, `3.x`, or `4.x` (`::4.0.0`).
- [ ] `docs/documentation/getting-started/upgrading.md`:
  - Promote the `4.x` (`v19/main`) table row from *(future)* to live (`[19.0.0, 20.0.0)`, `net11.0`).
  - Add a dedicated **"Upgrading to Umbraco 19 (`v4.x`)"** section covering:
    - Direct upgrades from **`v1.x` (Umbraco 17) → `4.x`**, **`2.x` (Umbraco 17) → `4.x`**, and **`3.x` (Umbraco 18) → `4.x`** (all supported directly on Umbraco 19 since Umbraco 19 upgrades from `16.4+`!).
    - Required `.NET 11` SDK/runtime & `net11.0` TFM update + canonical Base64 `HMACSecretKey` check + explicit `Command Timeout` + empty media recycle bin (when jumping from v17).
    - Custom C# & TS breaking changes for host sites/extensions: **cookie-based backoffice auth** (add `Constants.Security.BackOfficeAuthenticationType` to custom policies; remove `getLatestToken()`/`token()`/`Authorization: Bearer`; use `UMB_SERVER_CONTEXT.getServerUrl()` + `credentials: 'include'`), `BlockEditorConverter.ConvertToElement` 5-arg overload, `IPublishedElement.OwningContentId`, `uSync/v19/` Data Type migration warning, and `AllowEditInvariantFromNonDefault` removal.
    - Note 100% EF Core migration parity across `2.x`/`3.x`/`4.x`.
- [ ] `docs/documentation/getting-started/starter-site-walkthrough.md`: note `uSync/v19/` and that uSync 19 appears in its own top-level **uSync** section by default (instead of inside Settings).
- [ ] `docs/documentation/getting-started/why-merchello.md`, `ways-to-build.md`, `build-your-store.md`, `project-structure.md`, `migrating-from-umbraco-commerce.md`, `headless-spa-guide.md`, `configuration-reference.md`: update Umbraco version mentions (`17 LTS / 18 / 19`).
- [ ] `docs/documentation/ai/umbraco-ai.md` & `docs/documentation/ai/developer-setup-with-ai.md`: add `4.x` / `Umbraco.AI.Core [19.0.0, 20.0.0)` compatibility.
- [ ] `docs/documentation/automation/index.md`: add `4.x` / `Umbraco.Automate.Core [19.0.0, 20.0.0)` compatibility & mention Automate 19 strict picker validation.
- [ ] `docs/documentation/extending/config-sync-and-devops.md`: document `uSync/v19/Merchello` default folder on `4.x` and Umbraco Deploy 19 compatibility.
- [ ] `docs/documentation/api/openapi-swagger.md`: document `/umbraco/openapi` on Umbraco 18 & 19 (`Microsoft.OpenApi 3.x` on v19).
- [ ] `docs/documentation/backoffice/backoffice-overview.md`: note Umbraco 19 cookie-based auth & refresh screenshots if Umbraco 19 UI chrome changed noticeably.
- [ ] `docs/documentation/advanced/solution-layout.md`, `entity-relationships.md`, `umbraco-ef-core.md`: update `.NET 10 / .NET 11` and tri-branch (`v17/main`, `v18/main`, `v19/main`) notes.
- [ ] `docs/documentation/products/product-routing.md` & `element-type-properties.md`: mention Umbraco 19 split pickers & segment-variant Element Type compatibility.
- [ ] `docs/documentation/global-commerce/multi-store.md`, `multi-language.md`, `storefront/drop-in-widgets.md`, `widgets/web-components.md`, `orders/draft-orders-and-quotes.md`, `payments/payment-providers.md`: sweep any stale `v17`/`v18`-only references.
- [ ] `docs/documentation/planned/planned-features.md`: mark **Umbraco 19 / .NET 11 (`4.0.0`)** shipped and clarify that remaining roadmap items target `4.1+`.
- [ ] **Regenerate `llms.txt` & validate strict MkDocs build:**
  ```powershell
  .\scripts\generate-llms-txt.ps1
  mkdocs build --strict
  ```

### 7.2 Umbraco Marketplace Metadata & NuGet Package READMEs
> [!WARNING]
> **Never create a root `umbraco-marketplace.json`!** Keep every package-specific Marketplace README **byte-for-byte identical** to its NuGet `src/*/README.md` counterpart.

- [ ] Update all 3 Umbraco Marketplace JSON manifests (`Umbraco v17 LTS, v18 & v19`):
  - `umbraco-marketplace-umbraco.community.merchello.json` (also update `RelatedPackages` uSync description from `uSync/v17/Merchello` to `uSync/v{17,18,19}/Merchello`)
  - `umbraco-marketplace-umbraco.community.merchello.ai.json`
  - `umbraco-marketplace-umbraco.community.merchello.automate.json`
- [ ] Update and **byte-for-byte sync** all 3 README pairs:
  - `umbraco-marketplace-readme-umbraco.community.merchello.md` ↔ `src/Merchello/README.md`
  - `umbraco-marketplace-readme-umbraco.community.merchello.ai.md` ↔ `src/Merchello.AI/README.md`
  - `umbraco-marketplace-readme-umbraco.community.merchello.automate.md` ↔ `src/Merchello.Automate/README.md`
- [ ] Update all 7 remaining NuGet package READMEs:
  - `src/Merchello.Core/README.md`
  - `src/Merchello.Core.Sqlite/README.md`
  - `src/Merchello.Core.SqlServer/README.md`
  - `src/Merchello.uSync/README.md` (add `uSync/v19/Merchello` row)
  - `src/Merchello.Deploy/README.md`
  - `src/Merchello.Testing/README.md`
  - `src/Merchello.StarterSite.Template/README.md` (add `4.x` / Umbraco 19 / `.NET 11` install instructions)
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

### 7.3 Internal Architecture Docs, `AGENTS.md` & Developer AI Skill
- [ ] `AGENTS.md`:
  - Update release branches bullet to list all 3 active lines: `v17/main` (`2.x`, Umbraco 17 LTS, `net10.0`), `v18/main` (`3.x`, Umbraco 18, `net10.0`), and `v19/main` (`4.x`, Umbraco 19, `net11.0`, runtime async opt-in).
  - Update *"Dual-branch migration parity"* → **Tri-branch migration parity** (`v17/main` → `v18/main` → `v19/main`).
  - Document Umbraco 19 cookie-auth invariant in Security section (`MerchelloAuthorizationPolicies` must register both `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme` and `Constants.Security.BackOfficeAuthenticationType` on `v19/main`).
- [ ] `docs/internal/architecture.md`: update CPM ranges (`v19/main`), `uSync/v19/Merchello`, and tri-branch table.
- [ ] `docs/internal/ef-core-and-migrations.md`: update dual-branch → tri-branch migration ID parity rule (`v17/main → v18/main → v19/main`).
- [ ] `docs/internal/backoffice-ui.md`: update auth & SignalR notes for Umbraco 19 cookie auth (`UMB_SERVER_CONTEXT`, `credentials: "include"`, no `token()` / `accessTokenFactory`), `UmbContentWorkspaceContext` write guards, conditions `permitted` explicit boolean rule, and UUI `2.2.1`.
- [ ] `docs/internal/services-and-apis.md`, `docs/internal/subsystems/multi-store-pricing-and-commerce.md`, `docs/internal/subsystems/checkout-and-payments.md`: update any `v17`/`v18`-only references.
- [ ] `skills/merchello-umbraco-setup/SKILL.md` & `skills/merchello-umbraco-setup/references/program-cs.md`: add `4.x` / Umbraco 19 / `net11.0` version matrix and install commands.
- [ ] `docs/future/README.md`: update `Platform & Build Notes` to mark `v19/main` (`4.0.0`) shipped, keeping Umbraco Search / Core Segments / Engage & roadmap blueprints clearly scoped for `4.1+`! (Optionally delete or archive this one-off playbook once `4.0.0` is published and verified.)

---

## 7. Phase 8: Publish `4.0.0`, Verify Live NuGet Packages & Sync All 3 Branches

1. **Push `v19/main` & confirm green GitHub Actions CI:**
   ```powershell
   git checkout v19/main
   git push -u origin v19/main
   ```
   Wait for `.github/workflows/ci.yml` (`Client Tests` on Node 24 + `.NET Tests` on `.NET 11`) to pass completely on GitHub!
2. **Optional Pre-Release Soak (`4.0.0-rc.1`) before GA (`4.0.0`):**
   - Trigger **Actions → Release Package (Manual)** (`.github/workflows/release.yml`) with `ref: v19/main`, `version: 4.0.0-rc.1` (optional) or directly `version: 4.0.0`.
   - Confirm all **10** packages push cleanly in dependency order to `nuget.org` via OIDC Trusted Publishing (`leen3o`) with `.snupkg` symbols and GitHub Release `v4.0.0` is created.
3. **Curate GitHub Release `v4.0.0` Notes:**
   - Edit the auto-generated `v4.0.0` release notes on GitHub to include:
     - Highlights (Umbraco 19.0.0 + `.NET 11`, cookie-based backoffice auth, `uSync/v19`, 100% feature & migration parity with `2.x`/`3.x`).
     - Breaking changes for custom host extensions (auth policy scheme, `UMB_SERVER_CONTEXT` + `credentials: "include"`, `ConvertToElement`, `OwningContentId`).
     - Upgrade paths (`v1 → v4`, `v2 → v4`, `v3 → v4`) + reminder that `2.x` (Umbraco 17 LTS) and `3.x` (Umbraco 18) remain actively maintained.
4. **Live `nuget.org` Post-Publish Smoke Test** (after NuGet indexing completes, ~5–15 mins):
   ```powershell
   dotnet new install Umbraco.Community.Merchello.StarterSite::4.0.0
   dotnet new merchello-starter -n LiveSmokeTestV4
   dotnet build LiveSmokeTestV4/LiveSmokeTestV4.slnx
   ```
   Boot briefly and confirm storefront + `/umbraco` load cleanly from real `nuget.org` packages.
5. **Publish Documentation & Sync Branches:**
   - Push documentation & Marketplace updates to `v17/main` and fast-forward/merge `main` so `.github/workflows/docs.yml` deploys the updated docs + `llms.txt` to GitHub Pages.
   - Merge `v17/main` → `v18/main` → `v19/main` (preserving each branch's own `Directory.Packages.props`, `Directory.Build.props`, `package.json`, `ci.yml`/`release.yml`, `Merchello.Site.csproj`, `MerchelloUSyncOptions.cs`, and `uSync/v{17,18,19}/`).
   - Verify GitHub Pages (`https://YodasMyDad.github.io/Merchello/`) renders the updated `2.x` / `3.x` / `4.x` compatibility tables and upgrading guide cleanly, and check Umbraco Marketplace package pages refresh with `4.0.0`.

---

## 8. Final Sign-Off Summary Checklist

- [ ] `v17/main` (`2.x` LTS), `v18/main` (`3.x`), and `v19/main` (`4.x`) are all green in GitHub Actions CI.
- [ ] All 17 breaking-change items (`BC-1` through `BC-17`) verified resolved/tested.
- [ ] All 8 manual browser install/upgrade scenarios (`A`–`H`, including `v1 → v4`, `v2 → v4`, `v3 → v4`, SQLite + SQL Server, Starter Site, bare NuGet, companions) passed with zero errors.
- [ ] Full Backoffice Admin UI/UX walkthrough (Phase 6) passed on Umbraco 19 (cookie auth, live SignalR presence, DataSync progress, UUI `2.2.1` visual polish, RTL/28 languages, variant picker switching, User Group permissions).
- [ ] All 10 `4.0.0` NuGet packages live on `nuget.org` and smoke-tested.
- [ ] All public docs, `llms.txt`/`llms-full.txt`, Umbraco Marketplace JSONs + byte-for-byte synced READMEs, all 10 package READMEs, `AGENTS.md`, `docs/internal/`, and `skills/merchello-umbraco-setup/` updated and deployed.
