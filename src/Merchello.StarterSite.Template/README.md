# Merchello Starter Site Template

A `dotnet new` template scaffolding a ready-to-run Umbraco site with **Merchello** pre-configured, including responsive Razor views (Home, Category, Product, Basket), 8 storefront ViewComponents, bundled studio product & color-variant photography (auto-imported into Umbraco Media on first seed), and pre-exported uSync starter content for all 6 top-level categories.

## Version Compatibility

| Template Version | Umbraco CMS | Merchello Package |
| --- | --- | --- |
| **`2.x`** | Umbraco 17 LTS (`[17.4.0, 18.0.0)`) | `Umbraco.Community.Merchello` `2.x` |
| **`3.x`** | Umbraco 18 (`[18.0.0, 19.0.0)`) | `Umbraco.Community.Merchello` `3.x` |

## Usage

```bash
# Umbraco 17 LTS (Merchello 2.x)
dotnet new install Umbraco.Community.Merchello.StarterSite@2.*
dotnet new merchello-starter -n MyStore

# Umbraco 18 (Merchello 3.x)
dotnet new install Umbraco.Community.Merchello.StarterSite@3.*
dotnet new merchello-starter -n MyStore
```

Override the generated `.Web` project name with `--projectName`:

```bash
dotnet new merchello-starter -n MyStore --projectName MyCustomStore
```

## First-Run Steps

1. Run `dotnet run --project MyStore.Web` and complete the Umbraco installer.
2. Open **Merchello** (auto-granted to **Administrators**) and complete the **Setup Wizard** (optionally checking **Install sample store data** on Step 5, or clicking **Install Sample Data** under **Merchello → Store Settings**).
3. Open **Settings → uSync** and run **Import** to load the starter document types, templates, and Home, Basket, and 6 Category pages (`/clothing`, `/headwear`, `/bags-totes`, `/drinkware`, `/accessories`, `/digital-products`).
4. Browse `/`, test faceted filtering and variant swatches on `/clothing` and product pages, add an item to `/basket`, and test `/checkout` with **Purchase Order**.

Full documentation: [YodasMyDad.github.io/Merchello](https://YodasMyDad.github.io/Merchello/).
