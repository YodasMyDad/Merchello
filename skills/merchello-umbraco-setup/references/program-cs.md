# `Program.cs`, NuGet Packages & `appsettings.json`

## Version Compatibility

| Umbraco CMS | Merchello Package Line | Target Framework |
| --- | --- | --- |
| Umbraco 17 LTS (`[17.4.0, 18.0.0)`) | `Umbraco.Community.Merchello` **`2.x`** | `net10.0` |
| Umbraco 18 (`[18.0.0, 19.0.0)`) | `Umbraco.Community.Merchello` **`3.x`** | `net10.0` |

## Install via CLI

```bash
# Option A: Brand-new Starter Site (Umbraco 17 LTS 2.x; use 3.x for Umbraco 18)
dotnet new install Umbraco.Community.Merchello.StarterSite
dotnet new merchello-starter -n MyStore
cd MyStore && dotnet run --project MyStore.Web

# Option B: Add to an existing Umbraco project
dotnet add package Umbraco.Community.Merchello

# Optional companion packages
dotnet add package Umbraco.AI
dotnet add package Umbraco.Community.Merchello.AI
dotnet add package Umbraco.Automate
dotnet add package Umbraco.Community.Merchello.Automate
dotnet add package Umbraco.Community.Merchello.uSync
dotnet add package Umbraco.Community.Merchello.Deploy
dotnet add package Umbraco.Community.Merchello.Testing
```

## Verified `Program.cs`

```csharp
using Merchello;

var builder = WebApplication.CreateBuilder(args);

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello() // Optional: pass external pluginAssemblies if providers live in separate class libraries
    .Build();

var app = builder.Build();

await app.BootUmbracoAsync();

app.UseUmbraco()
    .WithMiddleware(u =>
    {
        u.UseBackOffice();
        u.UseWebsite();
    })
    .WithEndpoints(u =>
    {
        u.UseBackOfficeEndpoints();
        u.UseWebsiteEndpoints();
    });

await app.RunAsync();
```

## Database (SQLite vs SQL Server)

Merchello shares Umbraco's `ConnectionStrings:umbracoDbDSN` automatically via `UseUmbracoDatabaseProvider` and runs provider-specific EF Core migrations (`Umbraco.Community.Merchello.Core.Sqlite` or `.Core.SqlServer`) on startup:

- **SQLite:** ideal for local development, demos, and single-node sites (zero external DB setup).
- **SQL Server:** recommended for multi-node / high-concurrency production deployments.

## Minimal `appsettings.json`

Keep merchant-facing settings (store name, currency, shipping country, tax display, checkout branding, MCP toggles) in Umbraco Backoffice (**Merchello → Store Settings**). Only put deployment/infrastructure settings in `appsettings.json`:

```json
{
  "Merchello": {
    "InstallSeedData": false,
    "EnableCheckout": true,
    "EnableProductRendering": true,
    "Mcp": {
      "AllowEnable": true
    }
  }
}
```
