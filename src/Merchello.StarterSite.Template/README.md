# Merchello Starter Site Template

A `dotnet new` template scaffolding a ready-to-run Umbraco site with **Merchello** pre-configured, including responsive Razor views (Home, Category, Product, Basket), 8 storefront ViewComponents, bundled studio product & color-variant photography (auto-imported into Umbraco Media on first seed), and pre-exported uSync starter content for all 6 top-level categories.

## Version Compatibility

| Template Version | Target Framework | Umbraco CMS | Merchello Package |
| --- | --- | --- | --- |
| **`2.x`** | `net10.0` | Umbraco 17 LTS (`[17.4.0, 18.0.0)`) | `Umbraco.Community.Merchello` `2.x` |
| **`3.x`** | `net10.0` | Umbraco 18 (`[18.0.0, 19.0.0)`) | `Umbraco.Community.Merchello` `3.x` |
| **`4.x`** | `net11.0` | Umbraco 19 (`[19.0.0, 20.0.0)`) | `Umbraco.Community.Merchello` `4.x` |

## Usage

```bash
# Umbraco 17 LTS (.NET 10, Merchello 2.x)
dotnet new install Umbraco.Community.Merchello.StarterSite@2.*
dotnet new merchello-starter -n MyStore

# Umbraco 18 (.NET 10, Merchello 3.x)
dotnet new install Umbraco.Community.Merchello.StarterSite@3.*
dotnet new merchello-starter -n MyStore

# Umbraco 19 (.NET 11, Merchello 4.x)
dotnet new install Umbraco.Community.Merchello.StarterSite@4.*
dotnet new merchello-starter -n MyStore
```

Override the generated `.Web` project name with `--projectName`:

```bash
dotnet new merchello-starter -n MyStore --projectName MyCustomStore
```

## First-Run Steps

1. Run `dotnet run --project MyStore.Web` and complete the Umbraco installer.
2. Open **Merchello** (auto-granted to **Administrators**) and complete the **Setup Wizard** (which can automatically import both the starter storefront uSync content and sample store data on Step 5, or trigger sample data later under **Merchello → Store Settings**).
3. If you skipped starter-storefront import during the Setup Wizard, open the **uSync** dashboard (**Settings → uSync** on Umbraco 17/18, or the top-level **Synchronisation** section on Umbraco 19) and run **Import** to load the starter document types, templates, and Home, Basket, and 6 Category pages (`/clothing`, `/headwear`, `/bags-totes`, `/drinkware`, `/accessories`, `/digital-products`).
4. Browse `/`, test faceted filtering and variant swatches on `/clothing` and product pages, add an item to `/basket`, and test `/checkout` with **Purchase Order**.

Full documentation: [YodasMyDad.github.io/Merchello](https://YodasMyDad.github.io/Merchello/).
