---
description: Bulk import and export Merchello products using Shopify-compatible or Merchello Extended CSV profiles with background validation, image downloading, AI staging, and run tracking.
---

# Product Import and Export

Merchello runs asynchronous bulk CSV import and export using a Shopify-compatible schema via `ProductSyncWorkerJob`, with old artifacts and logs pruned by `ProductSyncCleanupJob`.

## Backoffice Workflow, API & Profiles

Open **Product Import/Export** in the backoffice (`/umbraco/api/v1/product-sync/*`: `POST /imports/validate`, `POST /imports/start`, `POST /exports/start`, `GET /runs`, `GET /runs/{id}`, `GET /runs/{id}/issues`, `GET /runs/{id}/download`):

- **Import:** Upload CSV, validate to preview issues, then start. Only one import can be queued or running at a time (concurrent requests return `409 Conflict`).
- **Export:** Select a profile, start export, and download the CSV once status reaches `Completed`.

| Profile | Best For | Add-on Option Behavior on Update |
| --- | --- | --- |
| **Shopify Strict** (`ShopifyStrict`) | Migrating from Shopify / standard Shopify CSVs | Preserves existing Merchello add-on options on matched products |
| **Merchello Extended** (`MerchelloExtended`) | Full Merchello CSV round-trips (+4 `Merchello:*` JSON columns) | Replaces add-on options from `Merchello:AddonOptionsJson` |

## CSV Structure & Product Matching

Each row is a **variant**. Multi-variant products share a `Handle`: row 1 supplies root fields (`Title`, `Body (HTML)`, `Image Src`), and subsequent rows supply variant fields (simple products use 1 row with no option columns):

| Handle | Title | Option1 Name | Option1 Value | Variant SKU | Variant Price |
| --- | --- | --- | --- | --- | --- |
| `classic-tee` | Classic T-Shirt | Size | Small | `TEE-SM` | `19.99` |
| `classic-tee` | | Size | Large | `TEE-LG` | `19.99` |

For each distinct `Handle`, Merchello matches an existing `ProductRoot` by: **1. Handle** (case-insensitive `ProductRoot.RootUrl`), then **2. SKU fallback** (`Variant SKU` → `Product.Sku`; fails with `ambiguous_sku_match` if SKUs span multiple roots). Matched roots update; unmatched handles create a new `ProductRoot`.

!!! warning "Updates replace the variant matrix"
    Updating an existing product replaces its variant options and matrix to match the CSV — always include every variant you want to keep.

## Column Reference

### Mapped Standard Columns

| Column | Import Behavior |
| --- | --- |
| `Handle` *(required)* | Matches `ProductRoot.RootUrl` (case-insensitive) / sets URL slug for new products |
| `Title` | Sets `ProductRoot.RootName` (fallback: existing name or `Handle`; warns if empty on row 1) |
| `Body (HTML)` | Stored as TipTap JSON on `ProductRoot.Description` |
| `Vendor` | Sets `ProductRoot.ShoppingFeedBrand` and `ExtendedData["Shopify:Vendor"]` |
| `Type` | Matches/creates `ProductType` by name (fallback: existing type or `"Default"`) |
| `Tags` / `Product Category` | Stored in `ProductRoot.ExtendedData` (`Shopify:Tags`, `Shopify:ProductCategory`) |
| `Published` | `TRUE`/`FALSE`/`1`/`0` (default `true`); sets `AvailableForPurchase` and `CanPurchase` |
| `Option1–3 Name` & `Value` | Up to 3 variant options (`IsVariant = true`); `OptionTypeAlias` inferred unless mapped |
| `Variant SKU` / `Variant Barcode` | `Product.Sku` / `Product.Gtin` |
| `Variant Price` / `Cost per item` | `Product.Price` / `Product.CostOfGoods` |
| `Variant Compare At Price` | When `> Variant Price`, sets `OnSale = true` and `PreviousPrice` |
| `Variant Tax Code` | Matches `TaxGroup` by name; unknown/missing falls back to auto-created 0% `"No Tax"` (warns on unknown) |
| `Image Src` / `Variant Image` | Downloads public HTTP/HTTPS images into Umbraco Media Library for root/variant |

### Merchello Extended Columns (`MerchelloExtended` Only)

- `Merchello:AddonOptionsJson`: JSON array of add-on (`IsVariant = false`) options saved on the root.
- `Merchello:OptionTypeMapJson`: JSON map of option names → `OptionTypeAlias` (falls back to inference if invalid).
- `Merchello:RootExtendedDataJson`: JSON object merged into `ProductRoot.ExtendedData`.
- `Merchello:VariantExtendedDataJson`: ignored on import (`variant_extended_data_ignored` warning); exported empty.

### Accepted Shopify Compatibility Columns (Not Mapped)

Standard Shopify columns validate cleanly without persisting to Merchello entities: `Collection` (`collection_ignored` warning; raw string stored only in `ExtendedData["Shopify:Collection"]`), `Variant Inventory Qty` (`inventory_qty_ignored`; blank on export), `Status` (`status_ignored`; `Published` governs availability; export writes `active`/`draft`), `Metafield:*` (use `Merchello:RootExtendedDataJson` instead), plus `Image Position`, `Image Alt Text`, `Variant Grams`, `Variant Weight Unit`, `Variant Requires Shipping`, `Variant Taxable`, `Gift Card`, `SEO Title`, `SEO Description`, `Google Shopping / *`, and market columns.

## Image Handling, Settings & Limitations

- **Images:** Downloaded from public HTTP/HTTPS URLs only (SSRF-validated on initial URL and redirects), verified by content type + magic bytes (JPEG, PNG, GIF, WebP, BMP, TIFF, AVIF), deduplicated per handle, and saved under `{MediaImportRootFolderName}/{handle}` (default `Products/{handle}`). `ContinueOnImageFailure` defaults `false` (fails handle on image error; `true` warns and continues without image).
- **`Merchello:ProductSync` (`ProductSyncSettings`):** `MaxCsvBytes` (`15728640` / 15 MB), `MaxImageBytes` (`20971520` / 20 MB), `ImageDownloadTimeoutSeconds` (`30`), `MaxImageRedirects` (`5`), `MaxValidationIssuesReturned` (`1000`), `WorkerIntervalSeconds` (`10`), `StaleRunTimeoutMinutes` (`60`), `RunRetentionDays` (`90`), `ArtifactRetentionDays` (`30`), `MediaImportRootFolderName` (`"Products"`).
- **Shopify migration & limits:** Export from Shopify (**Products → Export**), validate and import with `ShopifyStrict`. Current limits: `ProductCollection` memberships, `ProductFilter` assignments, warehouses/stock (`Variant Inventory Qty`), `Merchello:VariantExtendedDataJson`, and `Metafield:*` are not imported; products with >3 variant options truncate to the first 3 on export (`variant_options_truncated` warning).

## AI-Assisted Catalog Staging via Built-In MCP

With [Built-In MCP Server](../ai/mcp-server.md) and **Allow AI Write Proposals** enabled, AI assistants can normalize supplier spreadsheets, Shopify exports, or product drafts into a validated Backoffice **DataSync Import Workbench** session without auto-committing:

- `stage_product_import` converts structured JSON or raw CSV (up to 500 rows / 5 MB) into a `DataSyncSession`, validates it, and returns a Backoffice deep link (`/umbraco/section/merchello/workspace/merchello-product-import-export/edit/import-export/view/workbench?sessionId={id}`).
- `patch_datasync_session` and `apply_datasync_autofix` iteratively repair blocking issues before human review.
- Committing (`POST /umbraco/api/v1/data-sync/sessions/{id}/commit`) is **Backoffice-only** — inspect the grid and dry-run diff, click **Commit & Import Products**, and retain 1-click **Revert Run** safety.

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

- [Built-In MCP Server](../ai/mcp-server.md) · [Products Overview](./products-overview.md) · [Inventory and Stock](./inventory-and-stock.md) · [Backoffice UI Development](../backoffice/backoffice-overview.md)
