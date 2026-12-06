# Installing Merchello

## Prerequisites & Version Compatibility

- **.NET 10 SDK** (`net10.0`; see [Merchello.csproj](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Merchello.csproj))
- **Umbraco v17 LTS (`17.4.0+`) or Umbraco v18 (`18.0.0+`)**

Each Merchello major version targets one Umbraco CMS major release line. All 6 NuGet packages (`Umbraco.Community.Merchello`, `.Core`, `.Core.Sqlite`, `.Core.SqlServer`, `.AI`, and `.StarterSite`) ship in lockstep on [nuget.org](https://www.nuget.org/packages/Umbraco.Community.Merchello) and [GitHub Releases](https://github.com/YodasMyDad/Merchello/releases):

| Merchello Release Line | Umbraco CMS Range | `Umbraco.AI.Core` (optional) | Example Version |
| --- | --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` | `[17.9.0, 18.0.0)` | `2.0.0` |
| **`3.x`** | `[18.0.0, 19.0.0)` | `[18.9.0, 19.0.0)` | `3.0.0` |

> **Upgrading from `v1.0.x`?** Read the [Upgrading Guide (v1.x → v2 / v3)](./upgrading.md) before updating packages.

## Option 1: Starter Site Template (New Projects)

Scaffolds a working store mirroring [src/Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) (generated via [prepare-starter-template.ps1](https://github.com/YodasMyDad/Merchello/blob/main/scripts/prepare-starter-template.ps1)) with Merchello referenced as a NuGet package and pre-exported uSync content:

```bash
# Umbraco 17 LTS (replace 2.0.0 with 3.0.0 for Umbraco 18)
dotnet new install Umbraco.Community.Merchello.StarterSite::2.0.0
dotnet new merchello-starter -n MyStore
```

The template appends `.Web` automatically (`MyStore.Web`, defined in [.template.config/template.json](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/.template.config/template.json)). Override with `--projectName`:

```bash
dotnet new merchello-starter -n MyStore --projectName MyCustomProjectName
```

See the [Starter Site Walkthrough](./starter-site-walkthrough.md) or watch the [setup video](https://www.youtube.com/watch?v=jRSXaJpZekE) for an end-to-end demo.

## Option 2: NuGet Package (Existing Project)

```bash
# Umbraco 17 LTS (replace 2.0.0 with 3.0.0 for Umbraco 18)
dotnet add package Umbraco.Community.Merchello --version 2.0.0

# Optional: Native Umbraco.AI integration
dotnet add package Umbraco.Community.Merchello.AI --version 2.0.0
```

### Register in Program.cs

Add `.AddMerchello()` to the Umbraco builder (matches [src/Merchello.Site/Program.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Program.cs)):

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

`AddMerchello()` ([Startup.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs)) registers `MerchelloDbContext`, all services, singleton factories, 16 background jobs, notification handlers, content finders, rate limiting, OpenAPI docs, and SignalR hubs. Middleware and hubs are wired internally via `MerchelloStartupFilter` and `UmbracoPipelineFilter`.

> **Note:** Merchello shares Umbraco's database (SQLite or SQL Server) via `UseUmbracoDatabaseProvider` — no separate connection string is required.

### Minimal appsettings.json

```json
{
  "Merchello": {
    "InstallSeedData": true,
    "StoreCurrencyCode": "USD",
    "DefaultShippingCountry": "US"
  }
}
```

| Setting | Default | Description |
| --- | --- | --- |
| `InstallSeedData` | `false` | Shows the **Install Sample Data** panel on the Merchello backoffice root workspace. |
| `StoreCurrencyCode` | `"USD"` | ISO 4217 base currency for all stored prices and basket totals. |
| `DefaultShippingCountry` | `null` (`"US"` fallback) | ISO 3166-1 alpha-2 default shipping country when no customer preference is set. |

> **Warning:** `StoreCurrencyCode` is the store's base currency. Basket amounts stay in store currency and are converted on-the-fly for display (see [Multi-Currency Overview](../multi-currency/multi-currency-overview.md)). Changing `StoreCurrencyCode` after go-live is not supported.

See [Configuration Reference](./configuration-reference.md) for all 14 configuration sections.

## First-Run Setup

1. **Boot the app** (`dotnet run`) and complete the Umbraco install wizard.
2. **Verify section access:** `EnsureAdminSectionAccessHandler` grants the **Merchello** section (`Merchello.Section`) to the built-in **Administrators** group automatically on first run. For any other user groups (Editors, Store Managers, or API users), go to **Settings > User Groups**, enable **Merchello** under **Allowed Sections**, and save.
3. **Complete the Setup Wizard (or choose Store Mode):** fresh installs start in **Simple Mode** (single-warehouse streamlined UI) with a guided setup wizard; you can switch to **Advanced Mode** (multi-warehouse, suppliers, 3PL fulfilment) anytime in **Merchello > Settings** (see [Store Settings](../store-configuration/store-settings.md)).
4. **Import starter content (template only):** open the **uSync** dashboard and run an import to load the sample document types and content tree.
5. **Install sample data (optional, dev only):** open the **Merchello** section, click the **Merchello** root node, and click **Install Sample Data**. The panel disappears once seeding completes (skipped automatically if products already exist; see [Seed Data](./seed-data.md)).
6. **Verify storefront & checkout:** browse the homepage, open a category or product URL (e.g. `/classic-cotton-tee`), add an item to the basket, and complete a test order at `/checkout` using the pre-enabled Manual Payment provider.

> **Warning:** Never install seed data in production.

## What Happens at Startup

On boot, `AddMerchello()` runs three `UmbracoApplicationStartedNotification` handlers and configures routing/workers:

1. **EF Core migrations** (`RunMerchMigration`) — creates/updates all Merchello tables in Umbraco's database.
2. **Built-in payment providers** (`EnsureBuiltInPaymentProvidersHandler`) — creates and enables Manual Payment for immediate testing.
3. **Essential DataTypes** (`InitializeMerchelloDataTypesHandler`) — ensures the product description TipTap editor exists (runs regardless of `InstallSeedData`).
4. **Virtual routing** — registers `ProductContentFinder` (when `EnableProductRendering` is `true`) for root-level product URLs and `CheckoutContentFinder` (when `EnableCheckout` is `true`) for `/checkout/*`.
5. **Background jobs** — starts all 16 hosted `BackgroundService` workers (exchange rates, abandoned checkout, unpaid checkout invoice expiration, outbound email/webhook delivery, fulfilment polling/retry, product feeds, CSV sync, etc. — see [Background Jobs](../background-jobs/background-jobs.md)).

## Next Steps

- [Upgrading (v1.x to v2 / v3)](./upgrading.md) — migrating existing v1.x stores or moving from Umbraco 17 to Umbraco 18
- [Starter Site Walkthrough](./starter-site-walkthrough.md) — controllers, views, and routing in `Merchello.Site`
- [Project Structure](./project-structure.md) — solution layout and layering rules
- [Configuration Reference](./configuration-reference.md) — all `appsettings.json` keys and defaults
- [Seed Data](./seed-data.md) — full list of seeded entities
- [Store Settings](../store-configuration/store-settings.md) — backoffice-persisted store configuration
