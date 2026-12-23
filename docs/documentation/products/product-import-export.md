---
title: DataSync — Import, Export & Shopify Migration
description: Migrate products, warehouse inventory, customers, historical orders, shipping profiles, and product reviews from Shopify (CSV or Admin GraphQL API), review platforms, or custom CSVs with pre-flight validation, inline repair, reusable mapping presets, SignalR progress, and 1-click rollback.
---

# DataSync: Import, Export & Shopify Migration

<p class="merch-lead">
  Merchello's <strong>Universal DataSync</strong> engine (<strong>Merchello &rarr; Catalog &amp; Marketing &rarr; Import &amp; Export</strong>) moves <strong>Products</strong>, <strong>Warehouse Inventory</strong>, <strong>Customers</strong>, <strong>Historical Orders</strong>, <strong>Shipping Profiles &amp; Rates</strong>, and <strong>Product Reviews</strong> from Shopify, review platforms, or any CSV source—complete with automatic column detection, inline cell repair, auto-fixes, reusable mapping presets, dry-run diff previews, live SignalR progress, and 1-click run rollback.
</p>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-product-import-export</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Store Migration Studio and DataSync Workbench](../assets/screenshots/backoffice-mcp-datasync-workbench.png){ loading=lazy }

<figcaption><strong>Store Migration Studio:</strong> Guided 6-step migration workflow (Products &amp; Media &rarr; Warehouse Inventory &rarr; Customers &amp; Addresses &rarr; Historical Orders &rarr; Shipping Profiles &amp; Rates &rarr; Product Reviews) alongside the Import Workbench, Export, and Run History views.</figcaption>
</figure>

## Guided Store Migration Order

When migrating a full store (for example from Shopify plus Judge.me/REVIEWS.io/Feefo/Trustpilot), import entities in dependency order so relationships link 100% cleanly:

```mermaid
flowchart LR
    S1["1. Products & Media<br/>(Products, Variants, Options, Images)"] --> S2["2. Warehouse Inventory<br/>(Per-Warehouse Stock, HS Codes)"]
    S2 --> S3["3. Customers & Addresses<br/>(Profiles, Tags, Saved Addresses)"]
    S3 --> S4["4. Historical Orders<br/>(Invoices, Orders, Line Items)"]
    S4 --> S5["5. Shipping Profiles & Rates<br/>(Zones, Flat/Price/Weight Tiers, Regions)"]
    S5 --> S6["6. Product Reviews<br/>(Ratings, Photos, Replies, Verified Match)"]
```

## Built-In Source Adapters (5)

`ExtensionManager` discovers all `IImportSourceAdapter` implementations automatically. Merchello supports **six `DataSyncEntityType` values** (`Products = 0`, `Inventory = 1`, `Customers = 2`, `Orders = 3`, `Shipping = 4`, `Reviews = 5`) across **five built-in adapters**:

| Adapter Alias | Display Name | Supported Entities | API Pull | Export | Best For |
| --- | --- | --- | :---: | :---: | --- |
| `shopify-admin-api` | **Shopify Admin GraphQL API** (`2025-10`) | `Products`, `Inventory`, `Customers`, `Orders`, `Shipping` | Yes | No | Pulling live catalog (with full nested cursor pagination for `>100` variants, `>30` media, `>10` collections), warehouse inventory (`>10` locations), customers, orders (`>100` line items, multi-fulfillment/multi-tracking parcels, historical `presentmentMoney` vs `shopMoney` FX rates), and `deliveryProfiles` shipping zones/rates (`read_shipping` scope) directly from a Shopify store (`ShopifyAdminApiSourceAdapter`, SSRF-validated public HTTPS) |
| `shopify-csv` | **Shopify CSV (2025/2026 Native)** | `Products`, `Inventory`, `Customers`, `Orders`, `Shipping` | No | Yes | Standard Shopify CSV exports/imports |
| `merchello-extended-csv` | **Merchello Extended CSV** | `Products`, `Inventory`, `Customers`, `Orders`, `Shipping` | No | Yes | Round-tripping Merchello add-ons (`Merchello:AddonOptionsJson`), option UI mappings (`Merchello:OptionTypeMapJson`), and `Merchello:RootExtendedDataJson` |
| `generic-csv` | **Generic / Custom CSV** | `Products`, `Inventory`, `Customers`, `Orders`, `Shipping`, `Reviews` | No | No | Arbitrary ERP, PIM, supplier, or review spreadsheets with custom column mapping and reusable presets |
| `reviews-csv` | **Reviews CSV (Judge.me / REVIEWS.io / Feefo / Trustpilot)** | `Reviews` | No | Yes | Migrating historical product reviews, verified-buyer badges, photos, and merchant replies from Judge.me, REVIEWS.io, Feefo, Trustpilot, Yotpo, or Merchello Reviews CSV (`ReviewsCsvSourceAdapter`) |

Need to ingest WooCommerce, Magento, BigCommerce, or a custom ERP feed? See **[Creating Custom DataSync Source Adapters](../extending/creating-import-source-adapters.md)**.

## Backoffice Workflow (Import Workbench)

1. Open **Merchello → Catalog & Marketing → Import & Export** and choose **Store Migration**, **Import Workbench**, **Export**, or **Run History**.
2. **Start a session:** Upload a CSV file (up to 60 MB), download a clean template CSV for any entity, or enter your Shopify store domain and Admin API token to pull live records directly via GraphQL.
3. **Map & validate:** DataSync auto-detects source format and entity type, proposes column mappings, and lets you save reusable **`DataSyncMappingPreset`** profiles (`Save Mapping Preset`) for recurring supplier feeds.
4. **Inspect & repair inline:** Browse the paginated dry-run grid (`All`, `Errors`, `Warnings`), edit individual cells directly in the browser, or apply 1-click **Auto-Fixes** before committing a single row to the database.
5. **Commit with real-time progress:** Committing queues an asynchronous `DataSyncRun` (`Queued` → `Running` → `Completed` / `CompletedWithErrors` / `Failed` / `Cancelled` / `Reverted`) with live progress streamed over SignalR (`MerchelloDataSyncHub`).
6. **Download artifacts or revert:** Under **Run History**, inspect per-row `DataSyncIssue` logs, download error/export artifacts, or click **Revert Run** (`POST /data-sync/runs/{runId}/revert`) to roll back a committed import cleanly.

### Staged Migration Cutovers & Order Re-Sync

When migrating from a live store (such as Shopify) over several days, you can safely re-export and re-import your latest **Products**, **Inventory**, **Customers**, and **Historical Orders** CSVs (or pull via Shopify Admin GraphQL) right before DNS cutover:

- **Duplicate-safe across entities:** Products match by handle/SKU without regenerating variant IDs (preserving `ProductStatus` `Active`/`Draft`/`Archived`, importing Markets `Price / *` & `Compare At Price / *` columns directly into `PriceListEntry` rows with automatic Market `PriceList` creation and rollback support, and importing multi-variant non-shipping products cleanly with a warning), Inventory updates stock and packed dimensions in place while preserving existing package weights and secondary boxes, Customers merge by email, Orders match by resolved `InvoiceNumber`, and Reviews deduplicate by `ExternalReviewId`.
- **Multi-fulfillment & historical FX accuracy:** Orders preserve multi-parcel / multi-tracking fulfillments (`Merchello:FulfillmentsJson`, multi-row tracking, or delimited tracking numbers) into distinct `Shipment` records and lock historical FX rates (`Exchange Rate`, `Shop Currency`, `Shop Total` from Shopify `presentmentMoney` vs `shopMoney`) instead of overwriting past orders with today's live exchange rate.
- **Forward-only Order lifecycle sync:** With **Update Mode** set to **Create new & update existing** (default) or **Patch non-empty fields only**, re-importing previously imported orders advances `Order.Status` monotonically (`Pending` → `ReadyToFulfill` → `PartiallyShipped` → `Completed` / `Cancelled`), appends newly arrived `Shipment` records or upgrades `Shipped` → `Delivered` with tracking backfill/updates, and appends delta payments/refunds using the invoice's locked exchange rate.
- **Custom statuses & live orders protected:** Unchanged orders are skipped cleanly (`ItemsSkipped`), `CustomOrderStatusId` is preserved whenever core `Order.Status` does not advance (and cleared only when core status transitions), older exports never regress statuses or line items, and native non-imported Merchello checkout orders (`Source.Type != "import"`) are never modified. Choose **Create new only (skip existing)** if you only want to add brand-new orders.

### Post-Migration: Customer Account Activation

Because Shopify and legacy platforms never export customer password hashes, Store Migration Studio includes a built-in **Post-Migration: Customer Account Activation** workflow (also available in **Merchello → Sales → Customers**):

- **Cryptographically signed single-use claim links:** Send invitations in controlled waves (all eligible unlinked customers up to 500 per wave, a specific Customer Segment, selected rows, or a single customer) using the built-in `customer.account_activation` MJML starter email template.
- **Safe order-history linking:** Invited shoppers visit `/account/activate?token=...` (or store-prefixed `/{storePrefix}/account/activate?token=...`), choose a password, and are linked to their imported `Customer` record and full order history automatically—without weakening unverified-signup protections (`ICustomerService.HasCustomerHistoryAsync`). Placeholders (`@imported.local`), anonymized customers, and already-linked accounts are skipped automatically.
- **Admin API (`CustomersApiController`, `/umbraco/api/v1`):**
  - `GET /customers/account-activation/summary` *(requires `Customers.Read`)* — store-scoped readiness counts and starter email template check.
  - `POST /customers/account-activation/send` *(requires `Customers.Write`)* — dispatch activation emails to explicit customers, a segment, or a batch wave.
  - `POST /customers/{id:guid}/send-account-activation` *(requires `Customers.Write`)* — send or resend a single customer's activation link.

### Importing & Exporting Shipping Profiles & Rates

Because Shopify Admin has no native Shipping CSV export button, DataSync supports **both** direct **Shopify Admin GraphQL API** pulls (`deliveryProfiles`, requiring the `read_shipping` scope) and a canonical **Shipping CSV** template/export:

- **1:1 rate & tier translation:** Imports flat country/state rates (`ShippingCosts`), Rest of World (`*`), price-conditioned rates (`ShippingPriceTiers` with inclusive-to-exclusive boundary conversion so there is zero 1p/1c gap), weight-conditioned rates (`ShippingWeightTiers` with automatic `0.00` base cost), quantity tiers (`ShippingQuantityTiers`), and region exclusions (`ExcludedRegions`).
- **Smart state splitting & service regions:** Countries in a single zone import cleanly as whole-country rates, while countries split across multiple zones (e.g. Contiguous US vs AK/HI) automatically expand into state/province rows. Enabling **Sync warehouse service regions** keeps each warehouse's `ServiceRegions` aligned with imported destinations.
- **Carrier-calculated rates & safe updates:** Live carrier-calculated rates (`DeliveryParticipant`) are flagged with a warning rather than silently dropped so you can enable Merchello's native dynamic carriers (`FedEx`, `UPS`, `DHL`, `EasyPost`, `Shipmondo`). Updating existing options preserves existing postcode rules and delivery-date schedules, invalidates `ShippingQuotes` cache automatically, and **Revert Run** safely removes newly created options/warehouses that aren't referenced by live orders.

### Product Reviews CSV Migration

Move historical ratings and UGC into Merchello's native reviews engine (Step 6 in Store Migration Studio) using **`reviews-csv`** (`ReviewsCsvSourceAdapter`):

- **Zero-mapping platform auto-detection:** Automatically detects **Judge.me** (both 2026 17-column and legacy CSV schemas), **REVIEWS.io**, **Feefo**, **Trustpilot**, **Yotpo**, and **Merchello Reviews CSV** exports—matching products by `product_handle`/`slug`, `sku`/`product_sku`/`productsearchcode`, or `external_product_id`.
- **Verified buyer cross-matching & deduplication:** Preserves platform verified flags and automatically cross-matches reviewer emails against your imported Customers and Invoices to award `IsVerifiedBuyer = true`. Re-running an import deduplicates cleanly by `ExternalReviewId` (`metaobject_handle`, `review_id`, `id`) without duplicating reviews.
- **Photos, replies & privacy:** Imports merchant replies (`reply`, `reply_date`), re-hosts external review photo URLs (`picture_urls`, `photo_urls`, `images`) safely through SSRF validation, maps curation/moderation status (`curated`, `status`), and **explicitly ignores IP address columns** (`ip_address`, `ipaddress`, `ip`, `reviewer_ip`, `client_ip`) so raw reviewer IP PII is never persisted. See [Product Reviews & Ratings](./product-reviews.md).

!!! tip "AI-Assisted Catalog Imports via MCP & Umbraco.AI"
    Both the [Built-In MCP Server](../ai/mcp-server.md) and [`Umbraco.Community.Merchello.AI`](../ai/umbraco-ai.md) (`merchello_stage_product_import`) stage products into an uncommitted `DataSyncSession` so a human reviews diffs and clicks **Commit** (or **Revert**) inside **Import & Export**—AI never writes products directly to the database.

## DataSync REST API (`/umbraco/api/v1/data-sync`)

Controller: [`DataSyncApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/DataSyncApiController.cs) (protected by `SectionAccessMerchello` and granular catalog/order/customer/review write permissions).

| Group | Endpoints |
| --- | --- |
| **Overview & Adapters** | `GET /data-sync/overview`, `GET /data-sync/adapters`, `GET /data-sync/templates/{entityType}` |
| **Sessions & Pulls** | `POST /data-sync/sessions/upload` (multipart CSV, 60 MB max), `POST /data-sync/sessions/shopify-api` (`ShopifyGraphQlPullRequestDto`), `GET /data-sync/sessions/{sessionId}`, `PUT /data-sync/sessions/{sessionId}` |
| **Inline Grid & Fixes** | `GET /data-sync/sessions/{sessionId}/grid?filter=&search=&page=&pageSize=`, `PATCH /data-sync/sessions/{sessionId}/cells`, `POST /data-sync/sessions/{sessionId}/auto-fix/{autoFixCode}` |
| **Commit & Export** | `POST /data-sync/sessions/{sessionId}/commit`, `POST /data-sync/exports/start` (`StartDataSyncExportDto`) |
| **Runs, Artifacts & Revert** | `GET /data-sync/runs`, `GET /data-sync/runs/{runId}`, `GET /data-sync/runs/{runId}/issues`, `POST /data-sync/runs/{runId}/cancel`, `POST /data-sync/runs/{runId}/revert`, `GET /data-sync/runs/{runId}/artifacts/{artifactKind}` |
| **Mapping Presets** | `GET /data-sync/presets?entityType=`, `POST /data-sync/presets`, `DELETE /data-sync/presets/{presetId}` |
| **Account Activation** | `GET /customers/account-activation/summary`, `POST /customers/account-activation/send`, `POST /customers/{id:guid}/send-account-activation` *(on `CustomersApiController`)* |

### Real-Time Progress via SignalR (`MerchelloDataSyncHub`)

Connect to `/umbraco/merchello/dataSyncHub` (authenticated Backoffice session, scoped to the active store), call `SubscribeRun(runId)` (and `UnsubscribeRun(runId)` on dispose), and listen for `"DataSyncProgress"` (`DataSyncProgressUpdate`) messages.

## Programmatic Usage (`IDataSyncService`)

```csharp
var overview = await dataSyncService.GetOverviewAsync(cancellationToken);

// Pull products directly from Shopify Admin GraphQL API into a staged session
var sessionResult = await dataSyncService.CreateSessionFromShopifyApiAsync(
    new ShopifyGraphQlPullRequestDto
    {
        StoreDomain = "my-brand.myshopify.com",
        AccessToken = shopifyAdminToken,
        EntityType = DataSyncEntityType.Products,
        IncludeArchived = false,
        MaxItems = 500
    },
    requestedByUserId: currentUserId,
    requestedByUserName: currentUserName,
    ct: cancellationToken);

if (sessionResult.Success && sessionResult.ResultObject is { } session)
{
    var runResult = await dataSyncService.CommitSessionAsync(
        session.Id, currentUserId, currentUserName, cancellationToken);
}
```

## Security & Configuration (`Merchello:DataSync`)

- **SSRF Protection:** Both `ShopifyAdminApiSourceAdapter` and product/review media image re-hosting validate external URLs with `UrlSecurityValidator.TryValidatePublicHttpUrl` (no loopback, private RFC 1918 ranges, `.local`/`.internal`, or `3xx` redirects).
- **Retention & Workers:** `DataSyncWorkerJob` processes queued runs with `HostedServiceRuntimeGate`, and `DataSyncCleanupJob` purges expired sessions and files automatically. Export, error report and redirect files are kept for `ArtifactRetentionDays` (30 by default); the run itself stays in **Run History** for `RunRetentionDays`.
- **Interrupted runs:** One import runs at a time; the next one shows *Waiting for another import to finish.* If a server stops during an import, the run is marked **Failed** at once when the site stops normally, or after `StaleRunTimeoutMinutes` (10 by default) when the server crashed. The next import then starts by itself. An interrupted run is never restarted automatically. Its message says how many items were processed. Those changes are saved: import the file again to add the rest, or revert the run to remove what it created. After a crash, the last few seconds of work may be missing from the numbers and from the revert. A server that was only paused checks before each batch whether its run was ended meanwhile, and then stops.
- **Mapping presets** keep column names only, never values from the file.
- **Erased customers:** Erasing or deleting a customer also deletes the DataSync files that hold them. An import that starts at the same moment checks its file first. Reverting an import does not delete files. See [GDPR & Privacy](../customers/gdpr-and-privacy.md#import-and-export-files).

??? info "Legacy `ProductSync` Compatibility (`/umbraco/api/v1/product-sync/*`)"
    Merchello's v1.x product-only `ProductSyncApiController` (`/umbraco/api/v1/product-sync/*`) and `IProductSyncService` remain available for backwards compatibility with existing automation scripts, but all new integrations, UI workflows, multi-entity migrations, Shopify API pulls, and rollback support use **Universal DataSync** (`/umbraco/api/v1/data-sync/*` and `IDataSyncService`).

## Related Guides

- [Creating Custom DataSync Source Adapters](../extending/creating-import-source-adapters.md)
- [Products Overview & Publishing](products-overview.md) · [Inventory & Stock](inventory-and-stock.md) · [Product Reviews & Ratings](product-reviews.md)
- [Built-In MCP Server](../ai/mcp-server.md) · [Background Jobs](../background-jobs/background-jobs.md)
