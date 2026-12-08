---
description: Install Merchello on Umbraco 17 LTS (v2.x) or Umbraco 18 (v3.x) via the Starter Site template or NuGet package, configure Program.cs, and place your first test order.
---

# Installing Merchello

<p class="merch-lead">
  Install Merchello either as a ready-to-run <strong>Starter Site template</strong> or as a <strong>NuGet package</strong> inside an existing Umbraco project. Both options share Umbraco's existing database (SQLite or SQL Server) and run EF Core migrations automatically on startup.
</p>

## Which Option Should I Pick?

<div class="grid cards" markdown="1">

-   :material-rocket-launch:{ .lg .middle .merch-icon } **Option 1: Starter Site Template**

    ---

    **Best for:** Brand-new stores, local demos, or learning Merchello patterns quickly.

    Includes a full Umbraco project with Merchello pre-wired, sample Razor views (Home, Category, Product, Basket), 8 ViewComponents, and pre-exported uSync starter content.

    [:octicons-arrow-right-24: Jump to Starter Site instructions](#option-1-starter-site-template-new-projects)

-   :material-package-variant-plus:{ .lg .middle .merch-icon } **Option 2: NuGet Package**

    ---

    **Best for:** Adding ecommerce to an existing Umbraco site or building a custom/headless storefront.

    Adds the Merchello backoffice section, automatic DB migrations, REST APIs, virtual product routing, and built-in `/checkout/*` views while keeping your own Razor/SPA frontend.

    [:octicons-arrow-right-24: Jump to NuGet instructions](#option-2-nuget-package-existing-project)

</div>

## Prerequisites & Version Compatibility

- **.NET 10 SDK** (`net10.0`)
- **Umbraco 17 LTS (`17.4.0+`)** or **Umbraco 18 (`18.0.0+`)**

Each Merchello major version targets one Umbraco CMS major release line. All 6 NuGet packages (`Umbraco.Community.Merchello`, `.Core`, `.Core.Sqlite`, `.Core.SqlServer`, `.AI`, and `.StarterSite`) ship in lockstep on [nuget.org](https://www.nuget.org/packages/Umbraco.Community.Merchello) and [GitHub Releases](https://github.com/YodasMyDad/Merchello/releases):

| Merchello Release Line | Umbraco CMS Range | `Umbraco.AI.Core` (optional) | Example Version |
| --- | --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `2.4.0` |
| **`3.x`** | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `3.4.0` |

!!! tip "Upgrading an existing v1.x store?"
    Merchello automatically detects `v1.x` databases on first boot, pauses legacy unpaid-invoice expiration until confirmed, and launches the interactive **Backoffice Upgrade Assistant** with 1-click fixes for user groups, settings import, secret encryption, and providers. Run the pre-flight CLI scanner (`.\scripts\upgrade-v1-to-v2.ps1`) before building and see the [Upgrading Guide (v1.x → v2 / v3)](./upgrading.md).

## Option 1: Starter Site Template (New Projects)

Scaffolds a complete working store mirroring [src/Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) with Merchello referenced via NuGet and pre-exported uSync content.

=== "Umbraco 17 LTS (v2.x)"

    ```bash
    dotnet new install Umbraco.Community.Merchello.StarterSite@2.4.0
    dotnet new merchello-starter -n MyStore
    ```

=== "Umbraco 18 (v3.x)"

    ```bash
    dotnet new install Umbraco.Community.Merchello.StarterSite@3.4.0
    dotnet new merchello-starter -n MyStore
    ```

The template appends `.Web` automatically (`MyStore.Web`). Override the project name with `--projectName`:

```bash
dotnet new merchello-starter -n MyStore --projectName MyCustomProjectName
```

See the [Starter Site Walkthrough](./starter-site-walkthrough.md) or watch the [setup video](https://www.youtube.com/watch?v=jRSXaJpZekE) for an end-to-end tour.

## Option 2: NuGet Package (Existing Project)

Install `Umbraco.Community.Merchello` matching your Umbraco major version. If your site uses [Umbraco.AI](https://github.com/umbraco/Umbraco.AI), you can also add the optional `Umbraco.Community.Merchello.AI` companion package. It adds native AI entity adapters, 18 permission-gated Copilot tools across 7 scopes (15 read-only + 3 guarded Backoffice staging tools), and the `MerchelloKnowledgeSet` (requires `Umbraco.AI.Core`).

=== "Umbraco 17 LTS (v2.x)"

    ```bash
    dotnet add package Umbraco.Community.Merchello --version 2.4.0

    # Optional: Umbraco.AI integration (install alongside Umbraco.AI matching your Umbraco major version)
    dotnet add package Umbraco.AI --version 17.*
    dotnet add package Umbraco.Community.Merchello.AI --version 2.4.0
    ```

=== "Umbraco 18 (v3.x)"

    ```bash
    dotnet add package Umbraco.Community.Merchello --version 3.4.0

    # Optional: Umbraco.AI integration (install alongside Umbraco.AI matching your Umbraco major version)
    dotnet add package Umbraco.AI --version 18.*
    dotnet add package Umbraco.Community.Merchello.AI --version 3.4.0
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

1.  Optional: pass external `pluginAssemblies` to `.AddMerchello(pluginAssemblies)` if custom providers live in assemblies not yet loaded at startup.

!!! info "Shared database: no extra connection string needed"
    Merchello shares Umbraco's database (SQLite or SQL Server) via `UseUmbracoDatabaseProvider` and creates its own prefixed tables automatically on first boot.

??? info "What `AddMerchello()` registers under the hood"
    `AddMerchello()` ([Startup.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs)) is idempotent (duplicate calls are ignored) and wires up:

    - **Database & configuration:** `MerchelloDbContext` (sharing Umbraco's connection) and all 18 `Merchello:*` configuration sections (including `Merchello:Mcp` and `Merchello:DataSync`).
    - **Services & factories:** All application services, singleton domain factories, `ExtensionManager` (12 plugin interfaces), built-in MCP server services (OAuth 2.1 + PKCE, scoped API keys, 63 MCP tools, 7 resources, 8 prompts, guarded proposal engine), and outbound SSRF-safe `HttpClient`s.
    - **Startup & security handlers:**
        1. `RunMerchMigration`: applies SQLite or SQL Server EF Core migrations.
        2. `EnsureBuiltInPaymentProvidersHandler`: ensures the Manual Payment provider is enabled so Purchase Order works immediately.
        3. `EnsureAdminSectionAccessHandler`: grants the `Merchello.Section` section to the built-in `Administrators` group once on first run.
        4. `EnsureMerchelloPermissionsHandler`: performs a one-time idempotent backfill granting all 18 granular `Merchello.*` permissions to existing `Merchello.Section` user groups on upgrade.
        5. `MerchelloUserGroupPrivilegeGuardHandler`: prevents non-Administrator users from escalating Merchello permissions or refund caps when saving User Groups.
        6. `InitializeMerchelloDataTypesHandler`: ensures the product description TipTap DataType exists (runs even when `InstallSeedData` is `false`).
        7. `LogStoreConfigurationDiagnosticsHandler`: logs startup warnings if redundant merchant keys remain in `appsettings.json` once Backoffice store settings exist, or if `DownloadTokenSecret` is missing/short when digital products are configured.
    - **Virtual routing:** Registers `ProductContentFinder` (when `EnableProductRendering` is `true`) for root-level product URLs and `CheckoutContentFinder` (when `EnableCheckout` is `true`) for `/checkout/*`.
    - **Host integration & jobs:** Dedicated `SectionAccessMerchello` plus granular RBAC authorization policies (`MerchelloAuthorizationPolicies`), rate limiters (`downloads`, `ucp`), OpenAPI documents, SignalR editing presence & DataSync progress hubs (`MerchelloPresenceHub`, `MerchelloDataSyncHub`), and 20 hosted background jobs gated by Umbraco scheduling-node roles (see [Background Jobs](../background-jobs/background-jobs.md)).

### Minimal `appsettings.json`

`appsettings.json` is for **infrastructure, routing, and secrets** only. You do not need to duplicate store name, currency, tax display, or checkout branding in `appsettings.json`. For a fresh local install, a minimal `"Merchello"` section is all you need:

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

| Setting | Default | Purpose |
| --- | --- | --- |
| `InstallSeedData` | `false` | Shows the **Install Sample Data** panel on the Merchello backoffice root workspace (dev/testing only; disable in production). |
| `DownloadTokenSecret` | `""` | Required in production only if you sell digital products (set via environment variables or Key Vault; see [Configuration Reference](./configuration-reference.md)). |

**Single source of truth for store settings:** All merchant-facing settings (store identity, base currency (`StoreCurrencyCode`), default shipping country, display toggles (`DisplayPricesIncTax`, `ShowStockLevels`, `LowStockThreshold`), policies, checkout branding, email sender/theme, and **Store Mode**: **Simple Mode** for single-location stores or **Advanced Mode** for multi-warehouse/3PL setups) are configured once in the first-run **Setup Wizard** and managed under **Merchello > Settings** (persisted in `MerchelloStore`). See [Store Settings & Modes](../store-configuration/store-settings.md) and [Configuration Reference](./configuration-reference.md).

!!! warning "Choose your base currency carefully"
    All product prices and basket amounts are stored in your store's base currency (`StoreCurrencyCode`, chosen during the Setup Wizard) and converted on-the-fly for display currency (see [Multi-Currency Overview](../multi-currency/multi-currency-overview.md)). Merchello locks the base currency once your first order is created.

## First-Run Setup

1. **Boot the app** (`dotnet run`) and complete the Umbraco install wizard.
2. **Verify backoffice access:** The built-in **Administrators** group receives **Merchello** section access automatically on first run. For any other user groups (Editors, Store Managers, or API service users), go to **Users > User Groups**, enable **Merchello** under **Allowed Sections**, select the desired **Merchello permissions** (and optional store-currency Refund Cap), and save. See [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md).
3. **Complete the Setup Wizard:** Open the **Merchello** section. Fresh installs start in **Simple Mode** (single-location streamlined UI) with a guided Setup Wizard and a Getting Started checklist on the Overview dashboard. You can switch to **Advanced Mode** (multi-warehouse, suppliers, 3PL fulfilment) anytime under **Merchello > Settings**.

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

<figcaption><strong>Merchello Overview Dashboard:</strong> Re-launch the Setup Wizard anytime, track store readiness in the Getting Started checklist, and monitor monthly orders, revenue, products, and customers.</figcaption>
</figure>
</div>

4. **Import starter content (Starter Site template only):** Open **Settings > uSync** and run an import to load the sample document types, templates, and content tree (`Home`, `Clothing`, `Accessories`, `Bags & Totes`, `Digital Products`, `Basket`).
5. **Install sample data (optional, dev only):** Check **Install sample store data** on Step 5 of the Setup Wizard, or open the **Merchello** root node (`Merchello > Settings`) and click **Install Sample Data**. The panel disappears automatically once seeding finishes (and skips safely if products already exist; see [Seed Data](./seed-data.md)). Seeded collections use deterministic IDs matching the Starter Site's uSync categories, so all category pages populate automatically.
6. **Place a test order:** Browse your storefront, open a product page (e.g. `/classic-cotton-t-shirt` with Simple Mode seed data, or `/classic-cotton-tee` in Advanced Mode), add an item to the basket, and head to `/checkout`. At payment, select **Purchase Order** and enter any test PO number (such as `PO-2026-0042`) to complete the order. *(The pre-enabled Manual Payment provider exposes **Purchase Order** in checkout by default, while **Manual Payment** itself is reserved for backoffice recording of cash, check, and bank transfers.)*

!!! info "Adding Merchello to a brand-new empty Umbraco site?"
    Umbraco only executes custom `IContentFinder` routes (such as `/checkout` and virtual root-level product URLs) once the site has **at least one published Umbraco content node**. Until then, Umbraco displays its default *No Published Content* screen on frontend URLs (while `/umbraco` backoffice and `/api/merchello/storefront/*` REST APIs work immediately).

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

!!! warning "Never install seed data in production"
    Keep `InstallSeedData` set to `false` in staging and production environments.

!!! tip "Setting up or coding with Claude, ChatGPT, or Cursor?"
    Merchello publishes machine-readable docs at `/llms.txt` and `/llms-full.txt`, ships an installable Agent Skill (`skills/merchello-umbraco-setup/`), and includes a **Built-In MCP Server** (`/merchello/mcp`) that can walk you through store setup, stage DataSync catalog imports, and guide zero-secret payment setup. See [Developer Setup with AI](../ai/developer-setup-with-ai.md) and [Built-In MCP Server](../ai/mcp-server.md).

## Next Steps

<div class="grid cards" markdown="1">

-   :material-layers-triple-outline:{ .lg .middle .merch-icon } **[How Merchello Works](./project-structure.md)**

    ---

    Understand what lives in Umbraco vs Merchello and explore the 12 pluggable extension points.

-   :material-hammer-wrench:{ .lg .middle .merch-icon } **[Build Your Store](./build-your-store.md)**

    ---

    Step-by-step code walkthrough to build category, product, mini-cart, and basket pages on your site.

-   :material-storefront-outline:{ .lg .middle .merch-icon } **[Starter Site Walkthrough](./starter-site-walkthrough.md)**

    ---

    Visual tour of the controllers, Razor views, ViewComponents, and routing inside `Merchello.Site`.

-   :material-check-decagram-outline:{ .lg .middle .merch-icon--emerald } **[Go-Live Checklist](./go-live-checklist.md)**

    ---

    Verify production security, Data Protection keys, live payments, shipping, tax, and Health Checks.

</div>
