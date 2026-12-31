---
description: Populate a local development Merchello store with realistic Simple Mode or Advanced Mode sample products, tax, shipping, customers, discounts, and orders using DbSeeder.
---

# Seed Data

<p class="merch-lead">
  Merchello's opt-in development seeder (<a href="https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Data/Seeding/DbSeeder.cs">DbSeeder.cs</a>) populates a realistic catalog, warehouses, customers, discounts, upsells, and 100+ orders through real application services (<code>ProductService</code>, <code>CheckoutService</code>, <code>InvoiceService</code>) with zero direct <code>DbContext</code> writes.
</p>

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/analytics</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Seeded Analytics Dashboard](../assets/screenshots/backoffice-analytics.png){ loading=lazy }

<figcaption><strong>Rich Analytics &amp; Order History:</strong> Seeded invoices immediately populate revenue trends, comparison curves, returning customer rate, and AOV metrics.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/warehouses</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Seeded Multi-Warehouse Network](../assets/screenshots/backoffice-warehouses.png){ loading=lazy }

<figcaption><strong>Global Warehouses (Advanced Mode):</strong> Four regional warehouses across EU, UK, US East, and US West pre-configured with suppliers, service regions, and shipping rates.</figcaption>
</figure>
</div>

!!! info "Seed Data vs Starter Site uSync"
    **`DbSeeder`** creates Merchello commerce data (products, collections with deterministic IDs matching Starter Site categories, tax, shipping, customers, orders). **uSync** imports the Starter Site's Umbraco CMS layer (document types, templates, content nodes). Run both on a fresh Starter Site install.

!!! warning "Development & testing only"
    Keep `Merchello:InstallSeedData` set to `false` in staging and production. Essential items like the TipTap product description DataType always initialize regardless of this flag.

## Running Seed Data

1. Set `"Merchello": { "InstallSeedData": true }` in `appsettings.json` (seeding **never** runs automatically on startup).
2. Choose **Simple** or **Advanced** Store Mode first (**Merchello → Store Settings → General & Policies → Store & Currency**).
3. Enable **Install sample store data** on Step 5 of the Setup Wizard, or open **Merchello → Store Settings → General & Policies → Store & Currency** and click **Install Sample Data** (`POST /umbraco/api/v1/seed-data/install`; status via `GET /umbraco/api/v1/seed-data/status`). Takes a few seconds in Simple Mode or ~1 minute in Advanced Mode; the panel hides once complete. It goes on when you close the browser.

## Simple Mode vs Advanced Mode Seeding

`SeedDataApiController` passes the active store mode from `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()` to `DbSeeder.SeedAsync(storeMode, defaultWarehouseId)`:

=== "Simple Mode (Default on Fresh Installs)"

    Calls `DbSeeder.SeedSimpleModeAsync()` for a fast single-location catalog with zero supplier/multi-warehouse complexity:

    | Step | Seeded Data |
    | --- | --- |
    | 1. Tax | Reuses existing tax group or creates `Standard Tax` (20%); activates `manual` tax provider. |
    | 2. Types & Collections | 9 product types & 10 collections (`Clothing`, `T-Shirts`, `Hoodies & Sweatshirts`, `Drinkware`, `Accessories`, `Digital Products`, etc.). |
    | 3. Location & Shipping | Reuses default warehouse or creates `Main Store Location` (`MAIN`, serves `*`) with `Standard Shipping` (`4.99`) and `Express Shipping` (`12.99`). No suppliers. |
    | 4. Filters | Color and Size filter groups + values. |
    | 5. Products (6) | **Classic Cotton T-Shirt** (Color × Size), **Heavyweight Pullover Hoodie**, **Ceramic Coffee Mug**, **Canvas Tote Bag**, **Limited Edition Enamel Pin Set** (low stock), **Digital Lookbook & Care Guide** (digital). |
    | 6. Discount | Active code **`WELCOME10`** (10% off order). |
    | 7. Customers & Orders | Sample customers, **1 split-shipment invoice** (two tracked shipments), + **8 single-location orders**. |
    | 8. Starter Email Presets | Creates starter transactional email configurations via `IEmailStarterPresetsService` (**disabled by default** so seeding does not attempt to send mail without SMTP configured). |

=== "Advanced Mode (Multi-Warehouse & B2B)"

    Switch to **Advanced Mode** before seeding to run `DbSeeder.SeedAsync(StoreMode.Advanced)`:

    | Step | Seeded Data |
    | --- | --- |
    | 1. Tax | Reuses existing tax group or creates `UK VAT 20%`; activates `manual` tax provider. |
    | 2. Product Types (9) | T-Shirt, Hoodie, Polo Shirt, Jacket, Cap/Hat, Bag, Mug, Accessories, Digital Product. |
    | 3. Collections (10) | Clothing, T-Shirts, Hoodies & Sweatshirts, Polo Shirts, Jackets & Outerwear, Headwear, Bags & Totes, Drinkware, Accessories, Digital Products. |
    | 4. Suppliers (2) | `Merchello UK Ltd` (`MERCH-UK`), `Merchello US Inc` (`MERCH-US`). |
    | 5. Warehouses (4) | `UK Fulfillment Center`, `EU Distribution Hub`, `US East Coast`, `US West Coast` with service regions & domestic/international shipping. |
    | 6. Filters | Color and Size filter groups + values. |
    | 7. Products | Full apparel, headwear, bags, mugs, untracked, digital, and UK-only catalog (Color × Size matrices, tracked/untracked stock, COGS). |
    | 8. Customers & B2B | Sample customers + B2B account customers with payment terms & credit limits. |
    | 9. Segments & Discounts | Manual **VIP** segment (first 5 customers), automated **High Spenders** segment (created post-orders), + 3 automatic discounts (**15% VIP Exclusive**, **10% Off All T-Shirts**, **Free Shipping Over £100**). |
    | 10. Upsell Rules (5) | Inline cross-sell, checkout interstitial, checkout order bump, free-shipping threshold, post-purchase offer. |
    | 11. Invoices | Explicit multi-warehouse test invoices, 100 randomized checkout invoices, and B2B account invoices with varied due dates. |
    | 12. Starter Email Presets *(Step 16b)* | Creates starter transactional email configurations via `IEmailStarterPresetsService` (**disabled by default** so seeding never attempts to send mail before SMTP is configured; enable individual topics under **Merchello → Emails**). |

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/customers/segments</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Seeded Customer Segments](../assets/screenshots/backoffice-segments.png){ loading=lazy }

<figcaption><strong>Seeded Segments:</strong> Both criteria-based <em>High Spenders</em> (Automated) and <em>VIP Customers</em> (Manual) are created automatically.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/upsells</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Seeded Upsell Rules](../assets/screenshots/backoffice-upsells.png){ loading=lazy }

<figcaption><strong>Seeded Upsell Rules:</strong> Ready-to-test Post Purchase, Inline, Order Bump, and Interstitial rules with live impression tracking.</figcaption>
</figure>
</div>

## Behavior & Resetting Locally

- **Idempotent & concurrency-safe:** Skips automatically if `productService.AnyProductsExistAsync()` is `true`; returns `409 Conflict` if a seed run is already active (`ISeedDataInstallationState.IsInstalling` also pauses background jobs).
- **Deterministic RNG:** Uses `Random(42)` (main invoices), `Random(43)` (B2B invoices), and `Random(101)` (Simple Mode split-shipment order).
- **Re-seeding locally:** Because seeding skips when any product exists, either stop the app and delete the local SQLite DB under `umbraco/Data/` (fastest), or restore a clean post-uSync DB backup / clear `merchello*` tables and restart so caches flush.

## Next Steps

- [Starter Site Walkthrough](./starter-site-walkthrough.md) | [Store Settings & Modes](../store-configuration/store-settings.md) | [Products Overview](../products/products-overview.md)
