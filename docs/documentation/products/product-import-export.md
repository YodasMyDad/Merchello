---
title: DataSync — Import, Export & Shopify Migration
description: Migrate products, warehouse inventory, customers, and historical orders from Shopify (CSV or Admin GraphQL API) or custom CSVs with pre-flight validation, inline repair, reusable mapping presets, SignalR progress, and 1-click rollback.
---

# DataSync: Import, Export &amp; Shopify Migration

<p class="merch-lead">
  Merchello's <strong>Universal DataSync</strong> engine (<strong>Merchello &rarr; Catalog &amp; Marketing &rarr; Import &amp; Export</strong>) moves <strong>Products</strong>, <strong>Warehouse Inventory</strong>, <strong>Customers</strong>, <strong>Historical Orders</strong>, and <strong>Shipping Profiles &amp; Rates</strong> from Shopify or any CSV source—complete with automatic column detection, inline cell repair, auto-fixes, reusable mapping presets, dry-run diff previews, live SignalR progress, and 1-click run rollback.
</p>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-product-import-export</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Store Migration Studio and DataSync Workbench](../assets/screenshots/backoffice-mcp-datasync-workbench.png){ loading=lazy }

<figcaption><strong>Store Migration Studio:</strong> Guided 4-step migration workflow (Products &amp; Media &rarr; Warehouse Inventory &rarr; Customers &amp; Addresses &rarr; Historical Orders) alongside the Import Workbench, Export, and Run History views.</figcaption>
</figure>

## Guided Store Migration Order

When migrating a full store (for example from Shopify), import entities in dependency order so relationships link 100% cleanly:

```mermaid
flowchart LR
    S1["1. Products &amp; Media<br/>(Products, Variants, Options, Images)"] --> S2["2. Warehouse Inventory<br/>(Per-Warehouse Stock, HS Codes)"]
    S2 --> S3["3. Customers &amp; Addresses<br/>(Profiles, Tags, Saved Addresses)"]
    S3 --> S4["4. Historical Orders<br/>(Invoices, Orders, Line Items)"]
    S4 --> S5["5. Shipping Profiles &amp; Rates<br/>(Zones, Flat/Price/Weight Tiers, Regions)"]
```

## Built-In Source Adapters (4)

`ExtensionManager` discovers all `IImportSourceAdapter` implementations automatically. Four adapters ship built in, each supporting all five `DataSyncEntityType` values (`Products = 0`, `Inventory = 1`, `Customers = 2`, `Orders = 3`, `Shipping = 4`):

| Adapter Alias | Display Name | API Pull | Export | Best For |
| --- | --- | :---: | :---: | --- |
| `shopify-admin-api` | **Shopify Admin GraphQL API** (`2025-10`) | Yes | No | Pulling live catalog (with full nested cursor pagination for `>100` variants, `>30` media, `>10` collections), warehouse inventory (`>10` locations), customers, orders (`>100` line items, multi-fulfillment/multi-tracking parcels, historical `presentmentMoney` vs `shopMoney` FX rates), and `deliveryProfiles` shipping zones/rates (`read_shipping` scope) directly from a Shopify store (`ShopifyAdminApiSourceAdapter`, SSRF-validated public HTTPS) |
| `shopify-csv` | **Shopify CSV (2025/2026 Native)** | No | Yes | Standard Shopify CSV exports/imports |
| `merchello-extended-csv` | **Merchello Extended CSV** | No | Yes | Round-tripping Merchello add-ons (`Merchello:AddonOptionsJson`), option UI mappings (`Merchello:OptionTypeMapJson`), and `Merchello:RootExtendedDataJson` |
| `generic-csv` | **Generic / Custom CSV** | No | No | Arbitrary ERP, PIM, or supplier spreadsheets with custom column mapping and reusable presets |

Need to ingest WooCommerce, Magento, BigCommerce, or a custom ERP feed? See **[Creating Custom DataSync Source Adapters](../extending/creating-import-source-adapters.md)**.

## Backoffice Workflow (Import Workbench)

1. Open **Merchello &rarr; Catalog &amp; Marketing &rarr; Import &amp; Export** and choose **Store Migration**, **Import Workbench**, **Export**, or **Run History**.
2. **Start a session:** Upload a CSV file (up to 60 MB), download a clean template CSV for any entity, or enter your Shopify store domain and Admin API token to pull live records directly via GraphQL.
3. **Map &amp; validate:** DataSync auto-detects source format and entity type, proposes column mappings, and lets you save reusable **`DataSyncMappingPreset`** profiles (`Save Mapping Preset`) for recurring supplier feeds.
4. **Inspect &amp; repair inline:** Browse the paginated dry-run grid (`All`, `Errors`, `Warnings`), edit individual cells directly in the browser, or apply 1-click **Auto-Fixes** before committing a single row to the database.
5. **Commit with real-time progress:** Committing queues an asynchronous `DataSyncRun` (`Queued` &rarr; `Running` &rarr; `Completed` / `CompletedWithErrors` / `Failed` / `Cancelled` / `Reverted`) with live progress streamed over SignalR (`MerchelloDataSyncHub`).
6. **Download artifacts or revert:** Under **Run History**, inspect per-row `DataSyncIssue` logs, download error/export artifacts, or click **Revert Run** (`POST /data-sync/runs/{runId}/revert`) to roll back a committed import cleanly.

### Staged Migration Cutovers &amp; Order Re-Sync

When migrating from a live store (such as Shopify) over several days, you can safely re-export and re-import your latest **Products**, **Inventory**, **Customers**, and **Historical Orders** CSVs (or pull via Shopify Admin GraphQL) right before DNS cutover:

- **Duplicate-safe across all 4 entities:** Products match by handle/SKU without regenerating variant IDs (preserving `ProductStatus` `Active`/`Draft`/`Archived`, importing Markets `Price / *` & `Compare At Price / *` columns directly into `PriceListEntry` rows with automatic Market `PriceList` creation and rollback support, and importing multi-variant non-shipping products cleanly with a warning), Inventory updates stock and packed dimensions in place while preserving existing package weights and secondary boxes, Customers merge by email, and Orders match by resolved `InvoiceNumber`.
- **Multi-fulfillment &amp; historical FX accuracy:** Orders preserve multi-parcel / multi-tracking fulfillments (`Merchello:FulfillmentsJson`, multi-row tracking, or delimited tracking numbers) into distinct `Shipment` records and lock historical FX rates (`Exchange Rate`, `Shop Currency`, `Shop Total` from Shopify `presentmentMoney` vs `shopMoney`) instead of overwriting past orders with today's live exchange rate.
- **Forward-only Order lifecycle sync:** With **Update Mode** set to **Create new &amp; update existing** (default) or **Patch non-empty fields only**, re-importing previously imported orders advances `Order.Status` monotonically (`Pending` &rarr; `ReadyToFulfill` &rarr; `PartiallyShipped` &rarr; `Completed` / `Cancelled`), appends newly arrived `Shipment` records or upgrades `Shipped` &rarr; `Delivered` with tracking backfill/updates, and appends delta payments/refunds using the invoice's locked exchange rate.
- **Custom statuses &amp; live orders protected:** Unchanged orders are skipped cleanly (`ItemsSkipped`), `CustomOrderStatusId` is preserved whenever core `Order.Status` does not advance (and cleared only when core status transitions), older exports never regress statuses or line items, and native non-imported Merchello checkout orders (`Source.Type != "import"`) are never modified. Choose **Create new only (skip existing)** if you only want to add brand-new orders.

### Post-Migration: Customer Account Activation

Because Shopify and legacy platforms never export customer password hashes, Store Migration Studio includes a built-in **Post-Migration: Customer Account Activation** workflow (also available in **Merchello &rarr; Customers**):

- **Cryptographically signed single-use claim links:** Send invitations in controlled waves (all eligible unlinked customers up to 500 per wave, a specific Customer Segment, selected rows, or a single customer) using the built-in `customer.account_activation` MJML starter email template.
- **Safe order-history linking:** Invited shoppers visit `/account/activate?token=...` (or store-prefixed `/{storePrefix}/account/activate?token=...`), choose a password, and are linked to their imported `Customer` record and full order history automatically—without weakening unverified-signup protections (`ICustomerService.HasCustomerHistoryAsync`). Placeholders (`@imported.local`), anonymized customers, and already-linked accounts are skipped automatically.

### Importing &amp; Exporting Shipping Profiles &amp; Rates

Because Shopify Admin has no native Shipping CSV export button, DataSync supports **both** direct **Shopify Admin GraphQL API** pulls (`deliveryProfiles`, requiring the `read_shipping` scope) and a canonical **Shipping CSV** template/export:

- **1:1 rate &amp; tier translation:** Imports flat country/state rates (`ShippingCosts`), Rest of World (`*`), price-conditioned rates (`ShippingPriceTiers` with inclusive-to-exclusive boundary conversion so there is zero 1p/1c gap), weight-conditioned rates (`ShippingWeightTiers` with automatic `0.00` base cost), quantity tiers (`ShippingQuantityTiers`), and region exclusions (`ExcludedRegions`).
- **Smart state splitting &amp; service regions:** Countries in a single zone import cleanly as whole-country rates, while countries split across multiple zones (e.g. Contiguous US vs AK/HI) automatically expand into state/province rows. Enabling **Sync warehouse service regions** keeps each warehouse's `ServiceRegions` aligned with imported destinations.
- **Carrier-calculated rates &amp; safe updates:** Live carrier-calculated rates (`DeliveryParticipant`) are flagged with a warning rather than silently dropped so you can enable Merchello's native dynamic carriers (`FedEx`, `UPS`, `DHL`, `EasyPost`, `Shipmondo`). Updating existing options preserves existing postcode rules and delivery-date schedules, invalidates `ShippingQuotes` cache automatically, and **Revert Run** safely removes newly created options/warehouses that aren't referenced by live orders.

!!! tip "AI-Assisted Catalog Imports via MCP &amp; Umbraco.AI"
    Both the [Built-In MCP Server](../ai/mcp-server.md) and [`Umbraco.Community.Merchello.AI`](../ai/umbraco-ai.md) (`merchello_stage_product_import`) stage products into an uncommitted `DataSyncSession` so a human reviews diffs and clicks **Commit** (or **Revert**) inside **Import &amp; Export**—AI never writes products directly to the database.

## DataSync REST API (`/umbraco/api/v1/data-sync`)

Controller: [`DataSyncApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/DataSyncApiController.cs) (protected by `SectionAccessMerchello` and granular catalog/order/customer write permissions).

| Group | Endpoints |
| --- | --- |
| **Overview &amp; Adapters** | `GET /data-sync/overview`, `GET /data-sync/adapters`, `GET /data-sync/templates/{entityType}` |
| **Sessions &amp; Pulls** | `POST /data-sync/sessions/upload` (multipart CSV, 60 MB max), `POST /data-sync/sessions/shopify-api` (`ShopifyGraphQlPullRequestDto`), `GET /data-sync/sessions/{sessionId}`, `PUT /data-sync/sessions/{sessionId}` |
| **Inline Grid &amp; Fixes** | `GET /data-sync/sessions/{sessionId}/grid?filter=&search=&page=&pageSize=`, `PATCH /data-sync/sessions/{sessionId}/cells`, `POST /data-sync/sessions/{sessionId}/auto-fix/{autoFixCode}` |
| **Commit &amp; Export** | `POST /data-sync/sessions/{sessionId}/commit`, `POST /data-sync/exports/start` (`StartDataSyncExportDto`) |
| **Runs, Artifacts &amp; Revert** | `GET /data-sync/runs`, `GET /data-sync/runs/{runId}`, `GET /data-sync/runs/{runId}/issues`, `POST /data-sync/runs/{runId}/cancel`, `POST /data-sync/runs/{runId}/revert`, `GET /data-sync/runs/{runId}/artifacts/{artifactKind}` |
| **Mapping Presets** | `GET /data-sync/presets?entityType=`, `POST /data-sync/presets`, `DELETE /data-sync/presets/{presetId}` |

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

## Security &amp; Configuration (`Merchello:DataSync`)

- **SSRF Protection:** Both `ShopifyAdminApiSourceAdapter` and product media image re-hosting validate external URLs with `UrlSecurityValidator.TryValidatePublicHttpUrl` (no loopback, private RFC 1918 ranges, `.local`/`.internal`, or `3xx` redirects).
- **Retention &amp; Workers:** `DataSyncWorkerJob` processes queued runs with `HostedServiceRuntimeGate`, and `DataSyncCleanupJob` purges expired temporary session files automatically.

??? info "Legacy `ProductSync` Compatibility (`/umbraco/api/v1/product-sync/*`)"
    Merchello's v1.x product-only `ProductSyncApiController` (`/umbraco/api/v1/product-sync/*`) and `IProductSyncService` remain available for backwards compatibility with existing automation scripts, but all new integrations, UI workflows, multi-entity migrations, Shopify API pulls, and rollback support use **Universal DataSync** (`/umbraco/api/v1/data-sync/*` and `IDataSyncService`).

## Related Guides

- [Creating Custom DataSync Source Adapters](../extending/creating-import-source-adapters.md)
- [Products Overview &amp; Publishing](products-overview.md) &middot; [Inventory &amp; Stock](inventory-and-stock.md)
- [Built-In MCP Server](../ai/mcp-server.md) &middot; [Background Jobs](../background-jobs/background-jobs.md)
