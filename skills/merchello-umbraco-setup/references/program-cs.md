# `Program.cs`, NuGet Packages & `appsettings.json`

## Version Compatibility

| Umbraco CMS | Merchello Package Line | Target Framework |
| --- | --- | --- |
| Umbraco 17 LTS (`[17.4.0, 18.0.0)`) | `Umbraco.Community.Merchello` **`2.x`** | `net10.0` |
| Umbraco 18 (`[18.0.0, 19.0.0)`) | `Umbraco.Community.Merchello` **`3.x`** | `net10.0` |
| Umbraco 19 (`[19.0.0, 20.0.0)`) | `Umbraco.Community.Merchello` **`4.x`** | `net11.0` |

## Install via CLI

```bash
# Option A: Brand-new Starter Site (@2.* for Umbraco 17 LTS, @3.* for Umbraco 18, @4.* for Umbraco 19 / .NET 11)
dotnet new install Umbraco.Community.Merchello.StarterSite@4.*
dotnet new merchello-starter -n MyStore
cd MyStore && dotnet run --project MyStore.Web

# Option B: Add to an existing Umbraco project (match 2.*, 3.*, or 4.*)
dotnet add package Umbraco.Community.Merchello --version 2.*

# Optional companions (match major versions: 17.*/2.*, 18.*/3.*, or 19.*/4.*)
dotnet add package Umbraco.AI --version 17.*
dotnet add package Umbraco.Community.Merchello.AI --version 2.*
dotnet add package Umbraco.Automate --version 17.*
dotnet add package Umbraco.Community.Merchello.Automate --version 2.*
dotnet add package Umbraco.Community.Merchello.Search --version 2.*
dotnet add package Umbraco.Community.Merchello.uSync --version 2.*
dotnet add package Umbraco.Community.Merchello.Deploy --version 2.*
dotnet add package Umbraco.Community.Merchello.Testing --version 2.*
```

## Verified `Program.cs`

```csharp
using Merchello;

var builder = WebApplication.CreateBuilder(args);

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello() // External plugin assemblies: .AddMerchello([typeof(MyProvider).Assembly])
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

## Database (SQLite vs. SQL Server)

Merchello shares Umbraco's `ConnectionStrings:umbracoDbDSN` via `UseUmbracoDatabaseProvider` and runs provider-specific EF Core migrations (`Umbraco.Community.Merchello.Core.Sqlite` or `.Core.SqlServer`) on startup:

- **SQLite:** local dev, demos, single-node sites.
- **SQL Server:** multi-node or high-concurrency production deployments.

## Minimal `appsettings.json`

Deployment/infrastructure flags only (merchant settings belong in **Merchello → Store Settings**):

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
