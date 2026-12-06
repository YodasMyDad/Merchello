---
description: Populate a local development Merchello store with realistic Simple Mode or Advanced Mode sample products, tax, shipping, customers, discounts, and orders using DbSeeder.
---

# Seed Data

Merchello includes an opt-in database seeder ([DbSeeder.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Data/Seeding/DbSeeder.cs)) for local development and testing. It creates every entity through the real application services (`ProductService`, `CheckoutService`, `InvoiceService`, etc.) with no direct `DbContext` writes, so running it also exercises your store's tax, shipping, and discount pipeline end to end.

!!! info "Merchello Seed Data vs Starter Site uSync"
    **`DbSeeder`** creates **Merchello commerce data** (products, variants, collections, tax groups, warehouses/shipping, customers, discounts, upsells, and sample orders).
    In the Starter Site template, **uSync** handles the **Umbraco CMS layer** (document types, templates, and Home/Category/Basket content nodes). On a fresh Starter Site install, run the uSync import *and* install Merchello sample data so your category pages have products to display.

!!! warning "Development & testing only"
    Never enable or install seed data in staging or production environments. Keep `Merchello:InstallSeedData` set to `false` outside local development.

## Installing or Disabling Seed Data

Enable the backoffice installer panel in `appsettings.json`:

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

Set `InstallSeedData` to `false` (the default) to hide the panel. Essential items such as the product description TipTap DataType always initialize at startup regardless of this setting.

To run the seeder:

1. Open the **Merchello** section in the Umbraco backoffice and choose your desired **Store Mode** (**Simple** or **Advanced** — see below).
2. Click the **Merchello** root node and click **Install Sample Data** (calls `POST /umbraco/api/v1/seed-data/install`; status checked via `GET /umbraco/api/v1/seed-data/status`).
3. Wait for completion (a few seconds in Simple Mode; up to ~1 minute in Advanced Mode). The panel disappears automatically once seeding succeeds.

Even when `InstallSeedData` is `true`, seeding **never runs automatically at startup** — it only runs when you trigger it manually.

## Simple Mode vs Advanced Mode Seeding

`SeedDataApiController` reads your current store mode from `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()` and passes it to `DbSeeder.SeedAsync(storeMode, defaultWarehouseId)`. Pick the mode that matches what you want to test **before** clicking **Install Sample Data**:

=== "Simple Mode (Default on Fresh Installs)"

    Calls `DbSeeder.SeedSimpleModeAsync()` to create a fast, clean single-location catalog without suppliers or multi-warehouse complexity:

    | Step | Seeded Data |
    | --- | --- |
    | 1. Tax | Reuses an existing tax group or creates `Standard Tax` (20%), and activates the `manual` tax provider. |
    | 2. Product Types & Collections | 9 product types and 10 collections (Clothing, T-Shirts, Hoodies & Sweatshirts, Drinkware, Accessories, Digital Products, etc.). |
    | 3. Single Location & Shipping | Reuses your configured default warehouse (or creates `Main Store Location` / `MAIN` serving all countries `*` with `Standard Shipping` at `4.99` and `Express Shipping` at `12.99`). No suppliers are created. |
    | 4. Filters | Color and Size filter groups with values. |
    | 5. Products (6 curated items) | **Classic Cotton T-Shirt** (Color × Size variants), **Heavyweight Pullover Hoodie** (variants), **Ceramic Coffee Mug** (Color variants), **Canvas Tote Bag**, **Limited Edition Enamel Pin Set** (low-stock example), and **Digital Lookbook & Care Guide** (digital product, no warehouse needed). |
    | 6. Discount | Active promo code **`WELCOME10`** (10% off order). |
    | 7. Customers & Orders | Sample customers, **1 explicit split-shipment invoice** (two tracked shipments from a single order), plus **8 single-location orders**. |

=== "Advanced Mode (Multi-Warehouse & B2B)"

    Switch to **Advanced Mode** under **Merchello > Settings** before seeding to run `DbSeeder.SeedAsync(StoreMode.Advanced)` for a comprehensive multi-warehouse, multi-supplier dataset:

    | Step | Seeded Data |
    | --- | --- |
    | 1. Tax | Reuses an existing tax group or creates `UK VAT 20%`, and activates the `manual` tax provider. |
    | 2. Product Types | 9 types: T-Shirt, Hoodie, Polo Shirt, Jacket, Cap/Hat, Bag, Mug, Accessories, Digital Product. |
    | 3. Collections | 10 collections: Clothing, T-Shirts, Hoodies & Sweatshirts, Polo Shirts, Jackets & Outerwear, Headwear, Bags & Totes, Drinkware, Accessories, Digital Products. |
    | 4. Suppliers | 2 suppliers: `Merchello UK Ltd` (`MERCH-UK`) and `Merchello US Inc` (`MERCH-US`). |
    | 5. Warehouses | 4 warehouses (`UK Fulfillment Center`, `EU Distribution Hub`, `US East Coast`, `US West Coast`) linked to suppliers with service regions and domestic/international shipping options. |
    | 6. Filters | Color and Size filter groups with values for faceted category browsing. |
    | 7. Products | Full catalog across apparel, headwear, bags, mugs, untracked items, digital gift cards/services, and UK-only restricted products (auto-generated Color × Size variant matrices, per-warehouse tracked/untracked stock, COGS, collections, and filters). |
    | 8. Customers & B2B | Sample customers plus B2B account customers with payment terms and credit limits. |
    | 9. VIP Segment & Discounts | Manual **VIP** segment (first 5 customers) plus 3 active automatic discounts: **15% VIP Exclusive**, **10% Off All T-Shirts**, and **Free Shipping Over £100**. |
    | 10. Upsell Rules | 5 active rules covering inline cross-sell, checkout interstitial, checkout order bump, free-shipping threshold message, and post-purchase confirmation offer. |
    | 11. Invoices | Explicit multi-warehouse test invoices, 100 randomized checkout invoices (exercising tax, discounts, shipping, and payments), and account-customer invoices with varied due dates. |
    | 12. Automated Segment | **High Spenders** criteria-based customer segment created after order history exists. |

## Behavior Notes

- **Idempotent:** Skips execution automatically if `productService.AnyProductsExistAsync()` returns `true`.
- **Reproducible:** Stock generation and randomized invoices use deterministic seeds (`new Random(42)` for main invoices, `new Random(43)` for account-customer invoices, `new Random(101)` for the Simple Mode split-shipment order).
- **Concurrency-safe:** `SeedDataApiController` returns `409 Conflict` if a seed run is already in progress.
- **Service-driven:** Any error logged during seeding indicates a real store configuration issue (tax, shipping, or provider setup).

## Resetting and Re-Seeding Locally

Because `DbSeeder` skips whenever at least one product exists, you need a clean catalog before re-seeding (for example, when switching from Simple Mode seed data to Advanced Mode seed data):

- **Local SQLite (fastest):** Stop the app, delete the SQLite database file under `umbraco/Data/`, restart with `dotnet run`, complete the quick Umbraco setup (and uSync import if using the Starter Site), choose your Store Mode, and run **Install Sample Data** again.
- **Keeping Umbraco CMS content (SQLite or SQL Server):** Restore a database backup taken right after Umbraco/uSync setup (before clicking **Install Sample Data**), or delete your test orders/products/warehouses from the `merchello*` tables in your local dev database and restart the app so caches clear before re-seeding.

## Next Steps

- [Starter Site Walkthrough](./starter-site-walkthrough.md) — how the starter site renders seeded data
- [Store Settings & Modes](../store-configuration/store-settings.md) — switching between Simple and Advanced Mode
- [Products Overview](../products/products-overview.md) — product roots, variants, and options
