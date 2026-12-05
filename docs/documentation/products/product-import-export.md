# Product Import and Export

Merchello supports asynchronous bulk CSV import and export using a Shopify-compatible schema. Runs execute in the background via `ProductSyncWorkerJob`, with artifact and run cleanup handled by `ProductSyncCleanupJob`.

## Backoffice Workflow and API

Open **Product Import/Export** in the Umbraco backoffice (backed by `/umbraco/api/v1/product-sync/*` endpoints: `POST /imports/validate`, `POST /imports/start`, `POST /exports/start`, `GET /runs`, `GET /runs/{id}`, `GET /runs/{id}/issues`, `GET /runs/{id}/download`):

1. **Import:** Upload a CSV, run validation, then start the import. Only one import may be queued or running at a time (concurrent requests return `409 Conflict`).
2. **Export:** Select a profile and start an export, then download the generated CSV from run history once `Completed`.

## Profiles

| Profile | Use Case | Add-on Option Behavior on Update |
|---------|----------|----------------------------------|
| **Shopify Strict** (`ShopifyStrict`) | Migrating from Shopify or editing standard Shopify CSVs | Preserves existing Merchello add-on options on matched products |
| **Merchello Extended** (`MerchelloExtended`) | Full Merchello CSV round-trips; adds 4 `Merchello:*` JSON columns | Replaces add-on options from `Merchello:AddonOptionsJson` |

## CSV Structure

Each row represents a **variant**. Multi-variant products share the same `Handle`; the first row supplies product-level fields (`Title`, `Body (HTML)`, `Image Src`), and subsequent rows supply variant fields:

| Handle | Title | Option1 Name | Option1 Value | Variant SKU | Variant Price |
|--------|-------|--------------|---------------|-------------|---------------|
| `classic-tee` | Classic T-Shirt | Size | Small | `TEE-SM` | `19.99` |
| `classic-tee` | | Size | Large | `TEE-LG` | `19.99` |

Simple products use a single row with no option columns (`Handle`, `Title`, `Variant SKU`, `Variant Price`).

## Column Reference

### Mapped Product and Variant Columns

| Column | Import Behavior |
|--------|-----------------|
| `Handle` *(required)* | Matches `ProductRoot.RootUrl` (case-insensitive) and sets URL slug for new products |
| `Title` | Sets `ProductRoot.RootName` (falls back to existing name or `Handle`; warning if empty on first row) |
| `Body (HTML)` | Stored as TipTap JSON on `ProductRoot.Description` |
| `Vendor` | Sets `ProductRoot.ShoppingFeedBrand` and `ExtendedData["Shopify:Vendor"]` |
| `Type` | Matches existing `ProductType` by name or creates it; falls back to existing type or creates `"Default"` |
| `Tags` / `Product Category` | Stored in `ProductRoot.ExtendedData` (`Shopify:Tags`, `Shopify:ProductCategory`) |
| `Published` | Accepts `TRUE`/`FALSE`/`1`/`0` (default `true`); sets `AvailableForPurchase` and `CanPurchase` |
| `Option1–3 Name` & `Value` | Up to 3 variant options (`IsVariant = true`); `OptionTypeAlias` inferred from name unless mapped |
| `Variant SKU` / `Variant Barcode` | Sets `Product.Sku` / `Product.Gtin` |
| `Variant Price` / `Cost per item` | Sets `Product.Price` / `Product.CostOfGoods` |
| `Variant Compare At Price` | When greater than `Variant Price`, sets `OnSale = true` and `PreviousPrice` |
| `Variant Tax Code` | Matches existing `TaxGroup` by name; unknown or missing codes fall back to auto-created 0% `"No Tax"` (warning for unknown codes) |
| `Image Src` / `Variant Image` | Downloads public HTTP/HTTPS image URLs into Umbraco Media Library for root / variant images |

### Merchello Extended Columns (`MerchelloExtended` Only)

| Column | Behavior |
|--------|----------|
| `Merchello:AddonOptionsJson` | JSON array of add-on (`IsVariant = false`) options to save on the product root |
| `Merchello:OptionTypeMapJson` | JSON object mapping option names to `OptionTypeAlias` values (falls back to inference if invalid) |
| `Merchello:RootExtendedDataJson` | JSON object merged into `ProductRoot.ExtendedData` |
| `Merchello:VariantExtendedDataJson` | Ignored on import (`variant_extended_data_ignored` warning); exported empty |

### Accepted Shopify Compatibility Columns (Not Mapped on Import)

The schema accepts standard Shopify columns so raw Shopify exports validate cleanly, though these fields are **not** written to Merchello entities:

- **`Collection`** — emits a `collection_ignored` warning; raw string is stored only in `ExtendedData["Shopify:Collection"]` and is **not** assigned to `ProductCollection`.
- **`Variant Inventory Qty`** — emits an `inventory_qty_ignored` warning; ignored on import (no warehouse assignment) and blank on export.
- **`Status`** — emits a `status_ignored` warning (`Published` controls availability; export writes `active`/`draft`).
- **`Metafield:*`** — passes validation so Shopify exports with metafield columns do not fail, but values are not persisted (use `Merchello:RootExtendedDataJson` for custom root metadata).
- **Other Shopify columns** — `Image Position`, `Image Alt Text`, `Variant Grams`, `Variant Weight Unit`, `Variant Requires Shipping`, `Variant Taxable`, `Gift Card`, `SEO Title`, `SEO Description`, `Google Shopping / *`, and market columns are accepted during validation without mapping.

## Product Matching and Updates

For each distinct `Handle`, Merchello resolves an existing product root in order:

1. **Handle match:** Case-insensitive match against `ProductRoot.RootUrl`.
2. **SKU fallback:** Matches `Variant SKU` values against `Product.Sku`. If SKUs match multiple different product roots, the handle fails with `ambiguous_sku_match`.

Matched products are updated; unmatched handles create a new `ProductRoot`.

> **Warning:** Updating an existing product replaces its variant options and variant matrix to match the CSV. Include every variant you want to keep.

## Image Handling and Settings

- Images are downloaded only from public HTTP/HTTPS URLs (SSRF-validated on initial URL and redirects), verified by content type and magic bytes (JPEG, PNG, GIF, WebP, BMP, TIFF, AVIF), deduplicated per handle, and saved under `{MediaImportRootFolderName}/{handle}` (default `Products/{handle}`).
- **Continue on image failure** (`ContinueOnImageFailure`): `false` (default) fails the handle on any image error; `true` logs a warning and imports the product without the failed image.
- Configure limits under `Merchello:ProductSync` (`ProductSyncSettings`): `MaxCsvBytes` (`15728640` / 15 MB), `MaxImageBytes` (`20971520` / 20 MB), `ImageDownloadTimeoutSeconds` (`30`), `MaxImageRedirects` (`5`), `MaxValidationIssuesReturned` (`1000`), `WorkerIntervalSeconds` (`10`), `RunRetentionDays` (`90`), `ArtifactRetentionDays` (`30`), `MediaImportRootFolderName` (`"Products"`).

## Shopify Migration and Limitations

To migrate from Shopify: export products as CSV from Shopify Admin (**Products > Export**), upload under **Product Import/Export** with the **Shopify Strict** profile, validate, and import.

Current limitations:

- **Collections & filters:** Neither `ProductCollection` memberships nor `ProductFilter` assignments are imported from CSV.
- **Warehouses & stock:** `Variant Inventory Qty` is ignored; assign warehouses and stock levels after import.
- **Variant option cap:** Shopify CSV supports at most 3 variant options (`Option1`–`Option3`); exporting a product with more than 3 variant options truncates to the first 3 with a `variant_options_truncated` warning.
- **Variant extended data & metafields:** `Merchello:VariantExtendedDataJson` and `Metafield:*` values are not imported.
