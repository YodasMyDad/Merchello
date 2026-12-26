---
description: Install Merchello on Umbraco 17 LTS (2.x), Umbraco 18 (3.x), or Umbraco 19 (4.x) via the Starter Site template or NuGet package, wire up Program.cs, and place your first test order.
---

# Installing Merchello

<p class="merch-lead">
  Install Merchello as a ready-to-run <strong>Starter Site template</strong> or as a <strong>NuGet package</strong> inside an existing Umbraco project. Both share Umbraco's SQLite or SQL Server database and apply EF Core migrations automatically on startup.
</p>

## Which Option Should I Pick?

<div class="grid cards" markdown="1">

-   :material-rocket-launch:{ .lg .middle .merch-icon } **Option 1: Starter Site Template**

    ---

    **Best for:** Brand-new stores, demos, or learning Merchello patterns quickly.

    Includes a pre-wired Umbraco project with Razor storefront views, built-in Merchello widgets (live search, country switcher, slide-over mini-cart, product cards), studio photography, and pre-exported uSync starter content.

    [:octicons-arrow-right-24: Starter Site instructions](#option-1-starter-site-template-new-projects)

-   :material-package-variant-plus:{ .lg .middle .merch-icon } **Option 2: NuGet Package**

    ---

    **Best for:** Existing Umbraco sites or custom Razor / headless SPA storefronts.

    Adds the Merchello backoffice section, migrations, 30 drop-in storefront widgets, REST APIs, virtual product routing, and built-in `/checkout/*` views.

    [:octicons-arrow-right-24: NuGet instructions](#option-2-nuget-package-existing-project)

</div>

## Prerequisites & Version Compatibility

- **.NET 10 SDK** (`net10.0`) for Umbraco 17 LTS (`2.x`) and Umbraco 18 (`3.x`), or **.NET 11 SDK / runtime `11.0.1+`** (`net11.0`) for **Umbraco 19 (`4.x`)**
- **Umbraco 17 LTS (`17.4.0+`)**, **Umbraco 18 (`18.0.0+`)**, or **Umbraco 19 (`19.0.0+`)**

Each Merchello major version targets one Umbraco major release line. All **11 lockstep NuGet packages** (`Umbraco.Community.Merchello`, `.Core`, `.Core.Sqlite`, `.Core.SqlServer`, `.AI`, `.Automate`, `.Search`, `.uSync`, `.Deploy`, `.Testing`, and `.StarterSite`) publish together on [nuget.org](https://www.nuget.org/packages/Umbraco.Community.Merchello) and [GitHub Releases](https://github.com/YodasMyDad/Merchello/releases):

| Merchello Line | Target Framework | Umbraco CMS Range | `Umbraco.AI.Core` *(optional)* | `Umbraco.Automate.Core` *(optional)* | `Umbraco.Cms.Search.Core` *(optional)* | `uSync.BackOffice` *(optional)* |
| --- | --- | --- | --- | --- | --- | --- |
| **`2.x`** | `net10.0` | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `[17.6.0, 18.0.0)` | `[17.2.0, 18.0.0)` | `[17.6.0, 18.0.0)` |
| **`3.x`** | `net10.0` | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `[18.6.0, 19.0.0)` | `[18.2.0, 19.0.0)` | `[18.3.0, 19.0.0)` |
| **`4.x`** | `net11.0` | `[19.0.0, 20.0.0)` (Umbraco 19) | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` | Built into Umbraco 19 Core | `[19.0.0, 20.0.0)` |

!!! tip "Upgrading an existing store?"
    Merchello auto-detects `v1.x` databases on first boot, pauses legacy unpaid-invoice expiration until confirmed, and launches the interactive **Backoffice Upgrade Assistant** with 1-click fixes. Run `.\scripts\upgrade-v1-to-v2.ps1` before building and see the [Upgrading Guide (v1.x / 2.x / 3.x → 2.x / 3.x / 4.x)](./upgrading.md).

## Option 1: Starter Site Template (New Projects)

Scaffolds a complete working store mirroring [src/Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) with Merchello referenced via NuGet and pre-exported uSync content. Pick the template line matching your Umbraco version (`2.*` for Umbraco 17 LTS, `3.*` for Umbraco 18, or `4.*` for Umbraco 19 on `.NET 11`):

```bash
# Install the Starter Site template for your Umbraco major version (use @<version> on .NET 11 SDK)
dotnet new install Umbraco.Community.Merchello.StarterSite@2.*   # Umbraco 17 LTS (.NET 10)
dotnet new install Umbraco.Community.Merchello.StarterSite@3.*   # Umbraco 18 (.NET 10)
dotnet new install Umbraco.Community.Merchello.StarterSite@4.*   # Umbraco 19 (.NET 11)

dotnet new merchello-starter -n MyStore
# Optional: override the default MyStore.Web project name
# dotnet new merchello-starter -n MyStore --projectName MyCustomProjectName

cd MyStore
dotnet run --project MyStore.Web
```

See the [Starter Site Walkthrough](./starter-site-walkthrough.md) or watch the [setup video](https://www.youtube.com/watch?v=jRSXaJpZekE) for an end-to-end tour.

## Option 2: NuGet Package (Existing Project)

Install `Umbraco.Community.Merchello` matching your Umbraco major line (`2.*` for Umbraco 17 LTS, `3.*` for Umbraco 18, or `4.*` for Umbraco 19 on `.NET 11`) plus any optional companion packages you need:

```bash
# Core ecommerce package (pulls .Core, .Core.Sqlite, and .Core.SqlServer transitively)
# Replace 2.* with 3.* (Umbraco 18) or 4.* (Umbraco 19 / .NET 11)
dotnet add package Umbraco.Community.Merchello --version 2.*

# Optional companion packages (match your Merchello major line: 2.*, 3.*, or 4.*)
dotnet add package Umbraco.Community.Merchello.AI --version 2.*       # 8 entity adapters, 28 RBAC Copilot tools (25 read + 3 staging), KnowledgeSet
dotnet add package Umbraco.Community.Merchello.Automate --version 2.* # 45 store-aware triggers & 32 actions for Umbraco Automate
dotnet add package Umbraco.Community.Merchello.Search --version 2.*   # Native Umbraco Search (IIndexer/ISearcher) storefront provider
dotnet add package Umbraco.Community.Merchello.uSync --version 2.*    # Zero-PII/zero-secret store config sync
dotnet add package Umbraco.Community.Merchello.Deploy --version 2.*   # Umbraco Deploy UDI artifact connector
dotnet add package Umbraco.Community.Merchello.Testing --version 2.*  # Test project only: fluent builders & InMemoryMerchelloTestHost
```

### Register in `Program.cs`

Call `.AddMerchello()` on the Umbraco builder (matches [src/Merchello.Site/Program.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Program.cs)):

```csharp
using Merchello;

var builder = WebApplication.CreateBuilder(args);

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello() // (1)!
    .Build();

var app = builder.Build();
await app.BootUmbracoAsync();

app.UseUmbraco()
    .WithMiddleware(u => { u.UseBackOffice(); u.UseWebsite(); })
    .WithEndpoints(u => { u.UseBackOfficeEndpoints(); u.UseWebsiteEndpoints(); });

await app.RunAsync();
```

1.  Pass external `pluginAssemblies` to `.AddMerchello(pluginAssemblies)` if custom providers live in assemblies not yet loaded at startup.

!!! info "Shared database: no extra connection string needed"
    Merchello shares Umbraco's SQLite or SQL Server database via `UseUmbracoDatabaseProvider` and creates its prefixed EF Core tables automatically on first boot. Use SQL Server for a live shop ([why](../advanced/umbraco-ef-core.md#sql-server-for-a-live-shop)).

??? info "What `AddMerchello()` registers under the hood"
    `AddMerchello()` ([Startup.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs)) is idempotent and registers:

    - **Database & config:** `MerchelloDbContext` and **18** `IOptions<T>` types (**19** `Configure<T>` bindings across `Merchello:*`, incl. `AuditTrail`, `DataSync`, `Mcp`, `Authorization`, plus `ReverseProxySettings` and `StorefrontCookieSettings` host bindings).
    - **Services, factories & plugins:** Application services, **60** singleton factories (58 domain + 2 helpers), `ExtensionManager` (**18** plugin interfaces), built-in MCP server (OAuth 2.1 + PKCE, scoped API keys, 91 tools, 9 resources, 5 resource templates, 11 prompts, guarded proposals), and SSRF-safe `HttpClient`s.
    - **Startup & security handlers:** `EnsureAdminSectionAccessHandler`, `EnsureMerchelloPermissionsHandler` (idempotent backfill of the granular permissions, `v1` to `v3`), `RunMerchMigration`, `EnsureBuiltInPaymentProvidersHandler` (enables Manual/Purchase Order), `EnsureDefaultReturnReasonsHandler`, `EnsureProductVendorAndTagsBackfillHandler`, `EnsureProductCollectionSlugBackfillHandler`, `ResetMerchelloStartupStateHandler`, `MerchelloUserGroupPrivilegeGuardHandler`, `InitializeMerchelloDataTypesHandler`, and `LogStoreConfigurationDiagnosticsHandler`.
    - **Routing, host & jobs:** Optional `ProductContentFinder`/`CheckoutContentFinder` plus `UrlRedirectContentFinder`, `SectionAccessMerchello` + granular RBAC policies, **4** ASP.NET rate limiters (`downloads`, `ucp`, `mcp-oauth`, `mcp`), OpenAPI docs (`merchello`, `merchello-storefront`), SignalR hubs (`MerchelloPresenceHub`, `MerchelloDataSyncHub`), and **32** hosted background jobs (see [Background Jobs](../background-jobs/background-jobs.md)).

### Minimal `appsettings.json`

`appsettings.json` holds **infrastructure, routing, and secrets** only — all merchant settings (store identity, base currency, tax display, policies, checkout branding, Store Mode) live in Backoffice (**Merchello → Store Settings**; see [Store Settings & Modes](../store-configuration/store-settings.md) and [Configuration Reference](./configuration-reference.md)). For local development:

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

- `InstallSeedData` (`false` by default): enables dev sample seeding (**never enable in production**).
- `DownloadTokenSecret` (`""` by default): required in production only for digital products (min 32 chars via env vars / Key Vault).

!!! warning "Choose your base currency carefully"
    Product prices and baskets store amounts in `StoreCurrencyCode` (chosen during Setup Wizard) and convert on the fly for display ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)). Merchello locks `StoreCurrencyCode` permanently once your first invoice exists.

## First-Run Quickstart

1. **Boot & verify access:** Run `dotnet run`, finish Umbraco setup, and verify non-Admin groups have **Merchello** enabled under **Users → User Groups** with desired `Merchello.*` permissions ([Permissions & Roles](../store-configuration/permissions-and-rbac.md)).
2. **Run the Setup Wizard:** Open the **Merchello** section to configure Simple vs Advanced Mode, currency, tax defaults, and initial shipping (or click **Set up with AI** to use `/merchello/mcp`).

!!! note "At least one published Umbraco content node is required for `/checkout` and virtual product routes"
    Umbraco only runs custom `IContentFinder` routes (such as `/checkout/*` and product URLs like `/classic-cotton-tee`) once your site has **at least one published Umbraco content node**. On a blank Umbraco install, create and publish a Home node (or import the Starter Site uSync content on Step 5) before browsing storefront/checkout pages. `/umbraco` and all `/api/merchello/*` endpoints work immediately either way.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/overview</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello First-Run Setup Wizard](../assets/screenshots/backoffice-setup-wizard.png){ loading=lazy }

<figcaption><strong>First-Run Setup Wizard:</strong> Choose Simple Store or Multi-Warehouse / Enterprise mode, set region/currency, tax, and shipping, and optionally install sample store data.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/overview</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Overview Dashboard and Getting Started Checklist](../assets/screenshots/backoffice-overview.png){ loading=lazy }

<figcaption><strong>Merchello Overview Dashboard:</strong> Re-launch the Setup Wizard anytime, track readiness in the Getting Started checklist, and monitor monthly store KPIs.</figcaption>
</figure>
</div>

3. **Starter content & sample data (dev only):** For the Starter Site template, the Setup Wizard can automatically import the starter storefront uSync content and sample data on Step 5 — or run **Import** anytime from the **uSync** dashboard (**Settings → uSync** on Umbraco 17/18, or the top-level **Synchronisation** section on Umbraco 19; see [Starter Site Walkthrough](./starter-site-walkthrough.md) and [Seed Data](./seed-data.md)).
4. **Place a test order:** Open a product page, add to basket, visit `/checkout`, and complete payment with **Purchase Order** (any PO number, e.g. `PO-2026-0042`).

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Test Checkout with Purchase Order](../assets/screenshots/checkout-single-page.png){ loading=lazy }

<figcaption><strong>Built-In Checkout:</strong> Ready out of the box with shipping quotes, automatic discounts, and Purchase Order test payments.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout/confirmation/inv-0113</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Order Confirmation Page](../assets/screenshots/checkout-confirmation.png){ loading=lazy }

<figcaption><strong>Instant Confirmation:</strong> Once submitted, Merchello generates the invoice, reserves stock, and displays the signed receipt.</figcaption>
</figure>
</div>

!!! tip "Coding or setting up with Claude, ChatGPT, or Cursor?"
    Merchello publishes `/llms.txt` and `/llms-full.txt`, ships an Agent Skill (`skills/merchello-umbraco-setup/`), and includes a **Built-In MCP Server** (`/merchello/mcp`). See [Developer Setup with AI](../ai/developer-setup-with-ai.md) and [Built-In MCP Server](../ai/mcp-server.md).

## Next Steps

<div class="grid cards" markdown="1">

-   :material-compass-outline:{ .lg .middle .merch-icon--emerald } **[Choose Your Storefront Approach](./ways-to-build.md)**

    ---

    Compare all 4 storefront build approaches—Starter Site, Drop-In Widgets, Custom Razor, and Headless SPA—plus scaling into Multi-Store and enterprise commerce.

-   :material-widgets-outline:{ .lg .middle .merch-icon } **[Storefront Widgets Overview](../widgets/index.md)**

    ---

    Add live search, country switcher, slide-over mini-cart, product shelves, and account portal in minutes.

-   :material-storefront-outline:{ .lg .middle .merch-icon } **[Starter Site Walkthrough](./starter-site-walkthrough.md)**

    ---

    Guided tour of views, built-in widgets, controllers, and studio photography in `Merchello.Site`.

-   :material-hammer-wrench:{ .lg .middle .merch-icon } **[Add a Store to an Existing Site](./build-your-store.md)**

    ---

    Step-by-step guide with both Widget-First (5 min) and Custom Razor code walkthroughs.

-   :material-layers-triple-outline:{ .lg .middle .merch-icon } **[How Merchello Works](./project-structure.md)**

    ---

    Understand Umbraco vs Merchello boundaries and explore all 18 pluggable extension points.

-   :material-check-decagram-outline:{ .lg .middle .merch-icon--emerald } **[Go-Live Checklist](./go-live-checklist.md)**

    ---

    Verify production security, Data Protection keys, live payments, shipping, tax, and Health Checks.

</div>
