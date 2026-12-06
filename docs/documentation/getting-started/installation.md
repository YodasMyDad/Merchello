---
description: Install Merchello on Umbraco 17 LTS (v2.x) or Umbraco 18 (v3.x) via the Starter Site template or NuGet package, configure Program.cs, and place your first test order.
---

# Installing Merchello

Install Merchello either as a ready-to-run **Starter Site template** or as a **NuGet package** inside an existing Umbraco project. Both options share Umbraco's existing database (SQLite or SQL Server) and run EF Core migrations automatically on startup.

## Which Option Should I Pick?

| Option | Best for | What you get out of the box |
| --- | --- | --- |
| **Starter Site Template** | Brand-new stores, demos, or learning Merchello patterns quickly | Full Umbraco site with Merchello pre-wired, sample Razor views (Home, Category, Product, Basket), ViewComponents, and uSync starter content. |
| **NuGet Package** | Adding ecommerce to an existing Umbraco site or building a custom/headless frontend | Merchello backoffice section, automatic DB migrations, REST APIs, virtual product routing, and built-in `/checkout/*` views. **Storefront pages** (Home, Category, Product, Basket) are yours to build in Umbraco. |

## Prerequisites & Version Compatibility

- **.NET 10 SDK** (`net10.0`)
- **Umbraco 17 LTS (`17.4.0+`)** or **Umbraco 18 (`18.0.0+`)**

Each Merchello major version targets one Umbraco CMS major release line. All 6 NuGet packages (`Umbraco.Community.Merchello`, `.Core`, `.Core.Sqlite`, `.Core.SqlServer`, `.AI`, and `.StarterSite`) ship in lockstep on [nuget.org](https://www.nuget.org/packages/Umbraco.Community.Merchello) and [GitHub Releases](https://github.com/YodasMyDad/Merchello/releases):

| Merchello Release Line | Umbraco CMS Range | `Umbraco.AI.Core` (optional) | Example Version |
| --- | --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `2.0.0` |
| **`3.x`** | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `3.0.0` |

!!! tip "Upgrading an existing v1.x store?"
    Read the [Upgrading Guide (v1.x → v2 / v3)](./upgrading.md) before updating packages — it covers breaking changes, security defaults, and the Umbraco 17 → 18 migration.

## Option 1: Starter Site Template (New Projects)

Scaffolds a complete working store mirroring [src/Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) with Merchello referenced via NuGet and pre-exported uSync content.

=== "Umbraco 17 LTS (v2.x)"

    ```bash
    dotnet new install Umbraco.Community.Merchello.StarterSite::2.0.0
    dotnet new merchello-starter -n MyStore
    ```

=== "Umbraco 18 (v3.x)"

    ```bash
    dotnet new install Umbraco.Community.Merchello.StarterSite::3.0.0
    dotnet new merchello-starter -n MyStore
    ```

The template appends `.Web` automatically (`MyStore.Web`). Override the project name with `--projectName`:

```bash
dotnet new merchello-starter -n MyStore --projectName MyCustomProjectName
```

See the [Starter Site Walkthrough](./starter-site-walkthrough.md) or watch the [setup video](https://www.youtube.com/watch?v=jRSXaJpZekE) for an end-to-end tour.

## Option 2: NuGet Package (Existing Project)

Install `Umbraco.Community.Merchello` matching your Umbraco major version. If your site uses [Umbraco.AI](https://github.com/umbraco/Umbraco.AI), you can also add the optional `Umbraco.Community.Merchello.AI` companion package — it adds native AI entity adapters, 11 read-only Copilot tools, and the `MerchelloKnowledgeSet` (requires `Umbraco.AI.Core`).

=== "Umbraco 17 LTS (v2.x)"

    ```bash
    dotnet add package Umbraco.Community.Merchello --version 2.0.0

    # Optional: Umbraco.AI integration (requires Umbraco.AI.Core >= 17.9.0)
    dotnet add package Umbraco.Community.Merchello.AI --version 2.0.0
    ```

=== "Umbraco 18 (v3.x)"

    ```bash
    dotnet add package Umbraco.Community.Merchello --version 3.0.0

    # Optional: Umbraco.AI integration (requires Umbraco.AI.Core >= 18.9.0)
    dotnet add package Umbraco.Community.Merchello.AI --version 3.0.0
    ```

### Register in `Program.cs`

Call `.AddMerchello()` on the Umbraco builder (matches [src/Merchello.Site/Program.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Program.cs)):

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello() // Optional: pass pluginAssemblies if external providers aren't loaded yet
    .Build();

var app = builder.Build();
await app.BootUmbracoAsync();

app.UseUmbraco()
    .WithMiddleware(u => { u.UseBackOffice(); u.UseWebsite(); })
    .WithEndpoints(u => { u.UseBackOfficeEndpoints(); u.UseWebsiteEndpoints(); });

await app.RunAsync();
```

!!! info "Shared database — no extra connection string needed"
    Merchello shares Umbraco's database (SQLite or SQL Server) via `UseUmbracoDatabaseProvider` and creates its own prefixed tables automatically on first boot.

??? info "What `AddMerchello()` registers under the hood"
    `AddMerchello()` ([Startup.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs)) is idempotent (duplicate calls are ignored) and wires up:

    - **Database & configuration:** `MerchelloDbContext` (sharing Umbraco's connection) and all 14 `Merchello:*` configuration sections.
    - **Services & factories:** All application services, 27 singleton domain factories, `ExtensionManager` (12 plugin interfaces), and outbound SSRF-safe `HttpClient`s.
    - **Startup handlers (4):**
        1. `RunMerchMigration` — applies SQLite or SQL Server EF Core migrations.
        2. `EnsureBuiltInPaymentProvidersHandler` — ensures the Manual Payment provider is enabled so Purchase Order works immediately.
        3. `EnsureAdminSectionAccessHandler` — grants the `Merchello.Section` section to the built-in `Administrators` group once on first run.
        4. `InitializeMerchelloDataTypesHandler` — ensures the product description TipTap DataType exists (runs even when `InstallSeedData` is `false`).
    - **Virtual routing:** Registers `ProductContentFinder` (when `EnableProductRendering` is `true`) for root-level product URLs and `CheckoutContentFinder` (when `EnableCheckout` is `true`) for `/checkout/*`.
    - **Host integration & jobs:** Dedicated `SectionAccessMerchello` authorization policy, rate limiters (`downloads`, `ucp`), OpenAPI documents, SignalR editing presence hub (`MerchelloPresenceHub`), and 16 hosted background jobs (see [Background Jobs](../background-jobs/background-jobs.md)).

### Minimal `appsettings.json`

Add a `"Merchello"` section to `appsettings.json`:

```json
{
  "Merchello": {
    "InstallSeedData": true,
    "StoreCurrencyCode": "USD",
    "DefaultShippingCountry": "US"
  }
}
```

| Setting | Default | Purpose |
| --- | --- | --- |
| `InstallSeedData` | `false` | Shows the **Install Sample Data** panel on the Merchello backoffice root workspace (dev/testing only). |
| `StoreCurrencyCode` | `"USD"` | ISO 4217 base currency for all stored prices and basket totals. |
| `DefaultShippingCountry` | `null` (`"US"` fallback) | ISO 3166-1 alpha-2 default shipping country before a customer chooses one. |

**How `appsettings.json` relates to Backoffice Store Settings:** `appsettings.json` supplies initial defaults and structural toggles (like `EnableCheckout`, `InstallSeedData`, and `DownloadTokenSecret`). Once you complete the first-run **Setup Wizard** or save **Merchello > Settings** in the backoffice, those database-backed values (`MerchelloStore`) take precedence at runtime — including store identity, display toggles (`DisplayPricesIncTax`, `ShowStockLevels`, `LowStockThreshold`), checkout branding, and your chosen **Store Mode** (**Simple Mode** for single-location stores or **Advanced Mode** for multi-warehouse/3PL setups). See [Store Settings & Modes](../store-configuration/store-settings.md) and [Configuration Reference](./configuration-reference.md).

!!! warning "Choose `StoreCurrencyCode` carefully"
    All product prices and basket amounts are stored in `StoreCurrencyCode` and converted on-the-fly for display currency (see [Multi-Currency Overview](../multi-currency/multi-currency-overview.md)). Merchello locks the base currency once your first order is created.

## First-Run Setup

1. **Boot the app** (`dotnet run`) and complete the Umbraco install wizard.
2. **Verify backoffice access:** The built-in **Administrators** group receives **Merchello** section access automatically on first run. For any other user groups (Editors, Store Managers, or API service users), go to **Settings > User Groups**, enable **Merchello** under **Allowed Sections**, and save.
3. **Complete the Setup Wizard:** Open the **Merchello** section. Fresh installs start in **Simple Mode** (single-location streamlined UI) with a guided Setup Wizard; you can switch to **Advanced Mode** (multi-warehouse, suppliers, 3PL fulfilment) anytime under **Merchello > Settings**.
4. **Import starter content (Starter Site template only):** Open the **uSync** dashboard and run an import to load the sample document types, templates, and content tree.
5. **Install sample data (optional, dev only):** Click the **Merchello** root node and click **Install Sample Data**. The panel disappears automatically once seeding finishes (and skips safely if products already exist; see [Seed Data](./seed-data.md)).
6. **Place a test order:** Browse your storefront, open a product page (e.g. `/classic-cotton-tee` with seed data), add an item to the basket, and head to `/checkout`. At payment, select **Purchase Order** and enter any test PO number (such as `TEST-001`) to complete the order. *(The pre-enabled Manual Payment provider exposes **Purchase Order** in checkout by default, while **Manual Payment** itself is reserved for backoffice recording of cash, check, and bank transfers.)*

!!! warning "Never install seed data in production"
    Keep `InstallSeedData` set to `false` in staging and production environments.

## Next Steps

- [How Merchello Works](./project-structure.md) — understand what lives in Umbraco vs Merchello and the 12 extension points
- [Build Your Store](./build-your-store.md) — step-by-step guide to building category, product, and basket pages on an existing site
- [Starter Site Walkthrough](./starter-site-walkthrough.md) — tour of controllers, views, and routing in `Merchello.Site`
- [Store Settings & Modes](../store-configuration/store-settings.md) — Simple vs Advanced Mode, Setup Wizard, and runtime settings
- [Configuration Reference](./configuration-reference.md) — common recipes and all 14 `appsettings.json` sections
- [Seed Data](./seed-data.md) — Simple vs Advanced seed catalogs and how to reset locally
- [Go-Live Checklist](./go-live-checklist.md) — production security, payment, shipping, tax, and health check verification
- [Upgrading (v1.x to v2 / v3)](./upgrading.md) — migrating existing v1.x stores or moving from Umbraco 17 to Umbraco 18
