# Seed Data

Merchello includes an opt-in database seeder ([DbSeeder.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Data/Seeding/DbSeeder.cs)) for development and testing. It creates all records through the real application services (`ProductService`, `CheckoutService`, `InvoiceService`, etc.) with no direct `DbContext` access.

> **Warning:** Seed data is for development and testing only. Never install it in production.

## Installing or Disabling Seed Data

Enable the backoffice installer panel in `appsettings.json`:

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

Set `InstallSeedData` to `false` (the default) to hide the panel. Essential items such as the product description TipTap data type always initialize at startup regardless of this setting.

To run the seeder:

1. Open the **Merchello** section in the Umbraco backoffice and click the **Merchello** root node.
2. In the **Install Sample Data** panel, click **Install Sample Data** (invokes `POST /umbraco/api/v1/seed-data/install`; status checked via `GET /umbraco/api/v1/seed-data/status`).
3. Wait for completion (~1 minute); the panel disappears automatically once installed.

Even when `InstallSeedData` is `true`, seeding never runs automatically at startup — it runs only when triggered manually.

## What Gets Created

`DbSeeder.SeedAsync()` runs sequentially through these steps:

| Step | Seeded Data |
| --- | --- |
| 1. Tax | `UK VAT 20%` tax group and activates the `manual` tax provider. |
| 2. Product Types | 9 types: T-Shirt, Hoodie, Polo Shirt, Jacket, Cap/Hat, Bag, Mug, Accessories, Digital Product. |
| 3. Collections | 10 collections: Clothing, T-Shirts, Hoodies & Sweatshirts, Polo Shirts, Jackets & Outerwear, Headwear, Bags & Totes, Drinkware, Accessories, Digital Products. |
| 4. Suppliers | 2 suppliers: `Merchello UK Ltd` (`MERCH-UK`) and `Merchello US Inc` (`MERCH-US`). |
| 5. Warehouses | 4 warehouses (`UK Fulfillment Center`, `EU Distribution Hub`, `US East Coast`, `US West Coast`) linked to suppliers with service regions and domestic/international shipping options. |
| 6. Filters | Color and size filter groups with values for faceted category browsing. |
| 7. Products | Apparel, headwear, bags, mugs, untracked print/accessory items, digital gift cards/services, and UK-only restricted products via `ProductSeederExtensions` (auto-generated color/size variant matrices, per-warehouse tracked/untracked stock, COGS, collections, filters). |
| 8. Customers & B2B | Sample customers plus B2B account customers configured with payment terms and credit limits. |
| 9. VIP Segment & Discounts | Manual **VIP** customer segment (first 5 customers) plus 3 active automatic discounts: **15% VIP Exclusive** (VIP segment), **10% Off All T-Shirts**, and **Free Shipping Over £100**. |
| 10. Upsell Rules | 5 active rules covering inline cross-sell, checkout interstitial, checkout order bump, free-shipping threshold message, and post-purchase confirmation offer. |
| 11. Invoices | Explicit multi-warehouse test invoices, 100 randomized checkout invoices (exercising full tax, discount, shipping, and payment flows), and account-customer invoices with varied due dates. |
| 12. Automated Segment | **High Spenders** criteria-based customer segment created after order history exists. |

## Behavior Notes

- **Idempotent:** Skips execution if `productService.AnyProductsExistAsync()` returns `true`. To re-seed, clear existing product data first.
- **Reproducible:** Stock generation and main invoices use `new Random(42)` (account-customer invoices use `new Random(43)`).
- **Concurrency-safe:** `SeedDataApiController` returns `409 Conflict` if an installation is already in progress.
- **Service-driven:** Errors during seeding indicate a real store configuration issue (tax, shipping, or provider setup).

## Next Steps

- [Starter Site Walkthrough](./starter-site-walkthrough.md) — how the starter site renders seeded data
- [Products Overview](../products/products-overview.md) — product roots, variants, and options
- [Store Settings](../store-configuration/store-settings.md) — configuring store identity and defaults
