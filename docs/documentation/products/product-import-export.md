---
description: Bulk import and export Merchello products using Shopify-compatible or Merchello Extended CSV profiles with background validation, image downloading, and run tracking.
---

# Product Import and Export

Merchello supports asynchronous bulk CSV import and export using a Shopify-compatible schema. Runs execute in the background via `ProductSyncWorkerJob`, with old artifacts and run logs cleaned up automatically by `ProductSyncCleanupJob`.

## Backoffice Workflow and API

Open **Product Import/Export** in the Umbraco backoffice (backed by `/umbraco/api/v1/product-sync/*` endpoints: `POST /imports/validate`, `POST /imports/start`, `POST /exports/start`, `GET /runs`, `GET /runs/{id}`, `GET /runs/{id}/issues`, `GET /runs/{id}/download`):

1. **Import:** Upload a CSV, run validation to preview warnings and errors, then start the import. Only one import can be queued or running at a time (concurrent requests return `409 Conflict`).
2. **Export:** Choose a profile, start the export, and download the generated CSV from run history once its status reaches `Completed`.

## Profiles

| Profile | Best For | Add-on Option Behavior on Update |
|---------|----------|----------------------------------|
| **Shopify Strict** (`ShopifyStrict`) | Migrating from Shopify or editing standard Shopify CSVs | Preserves existing Merchello add-on options on matched products |
| **Merchello Extended** (`MerchelloExtended`) | Full Merchello CSV round-trips; adds 4 `Merchello:*` JSON columns | Replaces add-on options from `Merchello:AddonOptionsJson` |

## CSV Structure

Each row represents a **variant**. Multi-variant products share the same `Handle`: the first row supplies product-level fields (`Title`, `Body (HTML)`, `Image Src`), and subsequent rows supply variant fields:

| Handle | Title | Option1 Name | Option1 Value | Variant SKU | Variant Price |
|--------|-------|--------------|---------------|-------------|---------------|
| `classic-tee` | Classic T-Shirt | Size | Small | `TEE-SM` | `19.99` |
| `classic-tee` | | Size | Large | `TEE-LG` | `19.99` |

Simple products use a single row with no option columns (`Handle`, `Title`, `Variant SKU`, `Variant Price`).

## Product Matching and Updates

For each distinct `Handle`, Merchello resolves an existing `ProductRoot` in order:

1. **Handle match:** Case-insensitive match against `ProductRoot.RootUrl`.
2. **SKU fallback:** Matches `Variant SKU` values against `Product.Sku`. If SKUs match multiple different product roots, the handle fails with `ambiguous_sku_match`.

Matched products are updated; unmatched handles create a new `ProductRoot`.

!!! warning "Updates replace the variant matrix"
    Updating an existing product replaces its variant options and variant matrix to match the CSV. Always include every variant you want to keep.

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

The validator accepts standard Shopify columns so raw Shopify exports validate cleanly, though these fields are **not** written to Merchello entities:

- **`Collection`:** emits a `collection_ignored` warning; raw string is stored only in `ExtendedData["Shopify:Collection"]` and is **not** assigned to `ProductCollection`.
- **`Variant Inventory Qty`:** emits an `inventory_qty_ignored` warning; ignored on import (no warehouse assignment) and blank on export.
- **`Status`:** emits a `status_ignored` warning (`Published` controls availability; export writes `active`/`draft`).
- **`Metafield:*`:** passes validation without failing, but values are not persisted (use `Merchello:RootExtendedDataJson` for custom root metadata).
- **Other Shopify columns:** `Image Position`, `Image Alt Text`, `Variant Grams`, `Variant Weight Unit`, `Variant Requires Shipping`, `Variant Taxable`, `Gift Card`, `SEO Title`, `SEO Description`, `Google Shopping / *`, and market columns are accepted during validation without mapping.

## Image Handling and Settings

- Images download only from public HTTP/HTTPS URLs (SSRF-validated on both the initial URL and redirects), are verified by content type and magic bytes (JPEG, PNG, GIF, WebP, BMP, TIFF, AVIF), deduplicated per handle, and saved under `{MediaImportRootFolderName}/{handle}` (default `Products/{handle}`).
- **Continue on image failure (`ContinueOnImageFailure`):** `false` (default) fails the handle on any image error; `true` logs a warning and imports the product without the failed image.
- Tune limits under `Merchello:ProductSync` (`ProductSyncSettings`): `MaxCsvBytes` (`15728640` / 15 MB), `MaxImageBytes` (`20971520` / 20 MB), `ImageDownloadTimeoutSeconds` (`30`), `MaxImageRedirects` (`5`), `MaxValidationIssuesReturned` (`1000`), `WorkerIntervalSeconds` (`10`), `StaleRunTimeoutMinutes` (`60`), `RunRetentionDays` (`90`), `ArtifactRetentionDays` (`30`), `MediaImportRootFolderName` (`"Products"`).

## Shopify Migration and Current Limitations

To migrate from Shopify: export products as CSV from Shopify Admin (**Products → Export**), upload under **Product Import/Export** with the **Shopify Strict** profile, validate, and import.

Keep these current limitations in mind:

- **Collections & filters:** Neither `ProductCollection` memberships nor `ProductFilter` assignments are imported from CSV.
- **Warehouses & stock:** `Variant Inventory Qty` is ignored; assign warehouses and stock levels after import.
- **Variant option cap:** Shopify CSV supports at most 3 variant options (`Option1`–`Option3`); exporting a product with more than 3 variant options truncates to the first 3 with a `variant_options_truncated` warning.
- **Variant extended data & metafields:** `Merchello:VariantExtendedDataJson` and `Metafield:*` values are not imported.

## AI-Assisted Catalog Staging via Built-In MCP

When Merchello's [Built-In MCP Server](../ai/mcp-server.md) is enabled with **Allow AI Write Proposals** turned on, AI assistants (Claude, ChatGPT, Cursor, Claude Code) can normalize messy supplier spreadsheets, Shopify exports, or plain-English product drafts into a validated Backoffice **DataSync Import Workbench** session without committing anything automatically:

- `stage_product_import` converts structured product JSON or raw CSV (up to 500 rows / 5 MB) into a real `DataSyncSession`, runs full validation, and returns a direct Backoffice deep link (`/umbraco/section/merchello/workspace/merchello-product-import-export/edit/import-export/view/workbench?sessionId={id}`).
- `patch_datasync_session` and `apply_datasync_autofix` let the AI iteratively repair blocking validation issues on uncommitted sessions before handing over to you.
- Committing the import (`POST /umbraco/api/v1/data-sync/sessions/{id}/commit`) is **Backoffice-only** — you inspect the spreadsheet grid and dry-run diff, click **Commit & Import Products**, and keep 1-click **Revert Run** safety afterward.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-product-import-export/edit/import-export/view/workbench?sessionId=...</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![AI-Staged Catalog Import in DataSync Workbench](../assets/screenshots/backoffice-mcp-datasync-workbench.png){ loading=lazy }

<figcaption><strong>AI-Staged Import Workbench:</strong> Deep-linking a session staged by <code>stage_product_import</code> opens directly to Pre-Flight Issue Triage and the inline spreadsheet grid, ready for Dry-Run Diff and human Commit.</figcaption>
</figure>

## Related Guides

- [Built-In MCP Server](../ai/mcp-server.md): staging product imports and guided catalog audits with AI
- [Products Overview](./products-overview.md): `ProductRoot`, `Product`, variants, and add-ons
- [Inventory and Stock](./inventory-and-stock.md): assigning warehouses and managing stock after import
- [Backoffice UI Development](../backoffice/backoffice-overview.md): extending the Merchello backoffice workspace
