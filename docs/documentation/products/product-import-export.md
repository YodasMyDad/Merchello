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
6. **Download artifacts or revert:** Under **Run History**, inspect per-row `DataSyncIssue` logs, download error/export artifacts, or click **Revert Run** (`POST /data-sync/runs/{runId}/revert`) to undo a committed import. This removes the records that the import created and restores stock figures. It does **not** restore existing products, customers, reviews or rates that the import changed. What has been used since then stays, and the result says how many records and why:
    - products that are on an order or a draft order, have a review, or have customers who wait for stock. Set them to **Draft** or **Archived** to stop selling them.
    - customers with orders, an account or other history, and customers who were merged with one that the import did not create.

The preview (step 4) runs the same code as the import. Under **Check before you import** it says which rates will not be used and what else needs your attention. Read it before you commit.

**Clearing and removing needs your confirmation.** A file can clear values with blank cells. In the full mode it can also remove variants, pictures and shipping rates that it does not list. Step 4 then counts the values per column and the records per kind, with one box, for example **Clear 12 values and remove 3 variants**.

- **If you do not tick the box**, the import runs and leaves all of this as it is. The result says how many were left.
- **If you tick it**, the result and **Run History** say how many values were cleared, in which columns, and what was removed. **Revert cannot restore them.**
- **Your confirmation is only for the list you saw.** If something in that list changed in the meantime, for example because someone edited the product, the import does not start and step 4 shows the new list.
- **Only what you checked is imported.** If a colleague or an AI assistant changes the columns, options or cells while you have the import open, it does not start. The page then shows the import as it is now, so that you can check it again.
- **You confirm each import separately.** Imports that are started by the API or were staged before an upgrade clear and remove nothing unless they send the confirmation.

### What an Import Changes

An import compares each cell with what an export would write today. A cell that is the same changes nothing, so **exporting and importing the same file changes nothing**, for every entity.

| Cell in the file | Create new & update existing (default) | Patch non-empty fields only |
| --- | --- | --- |
| Column is not in the file | No change | No change |
| Blank cell | **Clears the value after you confirm it** in step 4 | No change |
| Same as the current value | No change | No change |
| Different value | Updated | Updated |

- **Never cleared by a blank cell:** names (also a customer's first and last name), prices, SKUs, stock and stock tracking.
- **A blank cell never moves, copies or renames a record.** When an ID, state, rate type, street or picture position is blank, Merchello finds the record by the other cells. When it cannot tell which record the row means, the row is skipped with a message.
- **To clear a value on purpose**, keep its column, leave the cell blank, import with **Create new & update existing**, and tick the box in step 4.
- **To keep values you typed in Merchello** when you re-import a Shopify file with blank columns (for example `SEO Title`), leave the box unticked. To clear only some columns, delete the other blank columns from the file first.
- **Lists** (tags, collections, product and review pictures): new entries are added. Entries that the file does not list are only removed in the full mode, after you tick the box. A picture that cannot be downloaded never removes the old ones.
- **Addresses:** an address that fits none of the customer's addresses is added, also when only its second line is different. It never replaces an existing one. A blank street, city, postcode or country leaves the customer's address as it is. An address that is not complete is not added to an existing customer.
- **Create new only (skip existing)** leaves existing records alone. Inventory has no new records to create, so inventory imports always update.

**Numbers.** `12.50`, `12,50`, `1,250.00` and `1.250,00` are all read correctly. One value can be read two ways: a single comma with exactly three digits after it (`1,250`) is read as one thousand two hundred and fifty. A single dot is always a decimal point (`1.250` is one and a quarter), as in Merchello and Shopify exports. The preview shows a warning with the value that will be used. A number that cannot be read is an error on that row and is never read as 0.

**Codes that a spreadsheet changed.** Spreadsheets shorten long barcodes (`5.01235E+12`) and remove the `0` at the start of a postal code or HS code. The preview shows a warning for a barcode, HS code or postal code that cannot be right. The import still takes it over as it is.

**Text that starts with `=`, `+`, `-` or `@`.** Exports put an apostrophe in front so that a spreadsheet does not run it as a formula. The import takes it off again and keeps an apostrophe that you typed yourself.

**ID columns.** Exports have columns such as `Merchello Product ID` and `Merchello Variant ID`. Leave them as they are: they find the right record when two share a handle or SKU, or when you edit a SKU. They are optional, and files without them still work. To make a copy of a product, copy its rows and give them a new handle. Without the ID columns, a row that fits two products, or a shipping rate that fits two options or warehouses with the same name, is skipped with a message instead of changing one of them.

**When two records fit.** A row that fits two records equally well is an error, never a guess. This covers warehouses, shipments, tax groups, product types, collections, price lists and reviews with the same name or content. Give them different names, or map the location in the import options. Names that differ only in capitals count as the same name.

**Order lines whose SKU or title fits several products** are imported without a link to a product, with a warning, because linking the wrong one would spoil its sales figures.

**One review per customer and product.** A row that would give a customer a second review of the same product is skipped with a warning. Rows of a new review with the same ID make one review: the first row counts, and the others fill in what it leaves blank.

**Rows that repeat a value.** Some cells are about the whole record and are in each of its rows, such as the delivery days in the tiers of a shipping option. Change them in all of its rows. When the rows of a customer, review, variant or existing shipping option have different values, the value stays as it is, with a warning that names the rows and the column. Blank cells do not count. Two rows of a Merchello export with different stock for the same variant and warehouse are both an error. In a file from another system, the last of them is used, with a warning in the preview. A row without a figure, such as a Shopify location with `not stocked`, never replaces the figure of another row.

**Importing a file again.** A second import of the same file gives the same result as the first one, also when you edited it.

**Shopify column names.** DataSync reads the names in [Shopify's current product file](https://help.shopify.com/en/manual/products/import-export/using-csv) (`URL handle`, `SKU`, `Price`, `Barcodes`, `Weight value (grams)`) and the older ones (`Handle`, `Variant SKU`, `Variant Price`, `Variant Barcode`, `Variant Grams`). When `Barcodes` lists several, a variant keeps its barcode if it is in the list, and otherwise gets the first one.

### Prices and Timed Sales

- `Variant Price` and `Variant Compare At Price` hold the prices **in force when the file is exported**. A new `Variant Price` changes the price in force and keeps the dates of a timed sale.
- A sale with a start or end date also has `Sale Price`, `Sale Start (UTC)` and `Sale End (UTC)`. Edit these to change or move the sale. Blank all three in the full mode, and confirm in step 4, to end it.
- A blank compare-at price ends the current sale in the full mode after you confirm it. `0` ends it without a confirmation. A compare-at price that is not higher than the price means no sale.
- **When the columns disagree:** in a row with a `Sale Price` and a compare-at price, `Variant Price` is the price of the running sale, so change both. If they are different, `Variant Price` is used, with a warning. Without a compare-at price, `Variant Price` is the regular price when it is different from `Sale Price`.
- **Prices with or without tax:** choose under **Product Prices in CSV** what the file has. Merchello converts the prices to what your store uses (see [Gross pricing](../tax/tax-overview.md)):

    | Import option | Store with prices that include tax | Store with prices that exclude tax |
    | --- | --- | --- |
    | Store prices as they are in the file (default) | Stored as they are | Stored as they are |
    | Prices in the file include tax | Stored as they are | The tax is taken off |
    | Prices in the file exclude tax | The tax is added | Stored as they are |

    The conversion uses the rate you enter, or else the default rate of the product's tax group. A product that is not taxable keeps the price in the file. Step 4 shows some prices of the file next to the prices in the store. The import of an export needs no conversion, so leave the default there.
- **Tax group:** `Variant Tax Code` is the name of a tax group. `Variant Taxable` = `false` on all variants makes the product tax free. `true` next to a tax group of 0 % changes nothing, with a warning: change the tax code.
- A sale price that is not lower than the regular price is not saved, and the row gets a warning with both prices.
- A market price that is not lower than that market's compare-at price is saved, and the compare-at price is kept. The row gets a warning, because shoppers then see no reduction. Enter `0` to remove the compare-at price.

### Stock and Tracking

| Column | Meaning |
| --- | --- |
| Products: `Variant Inventory Qty` | Units **on hand** in the store's warehouses, including units reserved for open orders |
| Inventory: `On hand (current)`, `On hand (new)` | Units **on hand** in that warehouse, including reserved units |
| Inventory: `Available (not editable)` | On hand minus reserved. If you edit it, Merchello adds the reserved units back before it saves |
| `Merchello On Hand At Export` | The on-hand figure when the file was made. Do not edit it |

- **Sales are never undone.** An unedited figure changes nothing, even if units were sold after the export. Sales made while the import runs are kept.
- **An edited figure is refused when stock has moved** since the export, and the message shows both figures. Export again. To save your figure anyway, blank `Merchello On Hand At Export` for that row, and also the stock figure that you did not edit.
- **`On hand` and `Available` must agree.** If you edit only one of them, that one is used. If it is not clear which one you edited, the row is refused and the message says so. For files without `Merchello On Hand At Export`, a second import finds the first one in the import history. When that history was cleaned up, do not import such a file again: export a new one.
- **Figures that are too large** to be stored are an error on that row.
- **Several warehouses:** an edited `Variant Inventory Qty` is not shared out by guesswork. Use an **Inventory** import.
- **Which warehouse:** in an inventory file, `Merchello Warehouse ID` decides, and otherwise `Location`. A row that names no known warehouse is an error, and so is a row whose location and ID name two different warehouses. The default warehouse is only used when you choose it in the import options, or when the file has no warehouse column and the store has one warehouse.
- **Tracking and quantity are separate.** A tracker without a quantity keeps the stock. A blank `Variant Inventory Tracker` keeps tracking as it is; write `none` to turn it off. For a **new** product a blank tracker means "not tracked", as in Shopify. In an inventory file, use the `Tracked` column (`true` or `false`).

### Products: Options, Variants and Pictures

- **`Status` and `Published`:** the export writes `Published` = `false` for a draft or archived product. To sell such a product again, change `Status` to `active` and `Published` to `true`. With only `Status` changed, it becomes active but nobody can buy it, and a warning says so.
- Options and values are never removed by an import. A corrected name or value renames the existing one, and a new value adds the variants in the file.
- A **new product** gets every combination of its option values, but only the combinations that have a row in the file are put on sale.
- A **new option** is only added in the full mode. The SKU of a row decides which combination an existing variant goes on as, and the variant keeps its ID, stock, price list entries and settings. Every other row is a new variant with the figures of its own row; without a stock figure it starts with 0. An existing variant without a row goes on as a combination that has no row either. When every combination has a row with another SKU, there is no place for it: it is removed after you tick the box, and never while stock is reserved.
- Deleting rows from a Merchello export changes nothing. When a **third-party** file with option columns leaves out existing variants, the full mode makes them unavailable after you tick the box.
- To remove a picture with a Merchello export, blank its `Image Src`, keep its `Image Position`, and tick the box. A blank `Image Position` leaves the picture where it is.
- **Merchello Extended CSV** also has the add-on options (`Merchello:AddonOptionsJson`), the option types (`Merchello:OptionTypeMapJson`) and the extended data (`Merchello:RootExtendedDataJson`) of each product. An import adds what is new in these cells and changes what is different. It never removes an add-on option, a value or a key that the cell leaves out: do that in the backoffice. A cell that is not valid JSON is an error, and that part of the product stays as it is.
- **Extended files of version 2.14.2 or earlier** hold a guessed type for each option and the same default type for each add-on of a product sync export. The import does not use these, so a text add-on stays a text add-on. It also does not use the `Status` of a product sync file from those versions unless you edit it, because that column was the state of a variant.
- **The cost of a bundle** is calculated from its components. An edited `Cost per item` of such a bundle is not used, with a warning.
- Weights in `Variant Grams` are always in grams. As in Shopify, `Variant Weight Unit` only says how the weight is shown.

### Orders: Status and Payments

- **Shipped is not completed.** `Fulfillment Status` is `fulfilled` for shipped and for completed orders, so exports also have `Merchello:OrderStatus`. An edited shipped order stays shipped, and its shipments are not marked as delivered. To complete an order with a Merchello export, change `Merchello:OrderStatus` to `Completed`. In a Shopify file, `fulfilled` still means completed.
- **Statuses only move forward.** A new order gets the status in `Merchello:OrderStatus`: an order on hold stays on hold and needs somebody to release it. An existing order can only move to partially shipped, shipped or completed. A Merchello export never does this while the fulfilment of the order has failed. Otherwise the order keeps its status, with a warning.
- **Orders on hold** depend on where the order came from, not on the columns of the file:
    - An order that was made in your shop keeps its hold with every file. No import releases or cancels it.
    - An order that you imported from another store, such as Shopify, follows that store. When a file from that store says that the order was shipped or cancelled, the hold ends. The import result and the order's timeline say so.
    - A Merchello export never ends a hold, also when columns were added or removed. The same goes for a file that does not show that it is from the order's store: it needs a `Paid at` or `Fulfilled at` column, and an `Id` that is not another order's.
    - When the file says that a held order was shipped or cancelled and the hold is kept, a warning names the order. Release or cancel it in the backoffice.
- **Tracking:** `Tracking Number`, `Tracking Company` and `Tracking URL` show the first shipment of the order, and an edited cell changes that shipment. For the others, edit `Merchello:FulfillmentsJson`. If you edit the same detail in both places and they are different, the order is skipped with an error. **Patch non-empty fields only** fills in what is empty and never replaces tracking details, and the row says so with a warning.
- **Do not edit `Merchello:TrackingAtExport`.** It holds the tracking details at the time of the export, so that an import can tell which cell you edited. Files of earlier versions do not have it: there the tracking columns win over the JSON column, with a warning when it is not clear which one you edited.
- **An order number that two orders have** is an error. Choose the store that the file belongs to.
- **Only money in the file is recorded.** `Merchello:AmountPaid` holds what was paid. An import never adds a payment because of a status alone when the order already has payments.
- **Exports of earlier versions** do not have `Merchello:OrderStatus` and `Merchello:AmountPaid`. A partially paid order that is new in the store is then imported without a payment, and a partially refunded one as paid in full, both with a warning and a staff note. Export the orders again to keep the real amounts. The files of version 2.14.2 also do not say if a paid order was on hold: as a new order it becomes Ready to Fulfill with a warning, so check it before you send it.
- **Shopify orders with a refund and an `Outstanding Balance`:** Shopify does not say if the refund is part of the balance. The import records the total minus the balance as paid, and warns you to check it.
- **An amount that cannot be read** in `Merchello:AmountPaid` is an error on that order. It is never read as "nothing paid".
- **An old file can move an order forward again.** If you set a shipped order back to an earlier status in the backoffice and then import a file from before that, the order becomes shipped again. Export again first.
- **Several shipments:** a parcel is matched by its ID, its tracking number, its items, and then its tracking URL, which several parcels can share. When it is not clear which shipment a row changes, the order is skipped with an error.

### Orders: Tax

An imported order keeps the amounts and the tax of the file, and also whether its prices include tax. The order page, documents, reports and refunds then show what the customer paid.

- **How Merchello knows:** the column `Taxes included` decides (`true` or `false`). Exports have it, and the Shopify API gives it too. Without it, Merchello works it out for each order: when subtotal, delivery and duties already add up to the total, the tax is part of the prices.
- **Your choice under "Order prices in the file"** applies to every order in the file and goes before the column. Use it only when step 4 counts orders in the wrong group.
- **Delivery** can differ from the products. Exports say so in `Shipping taxes included`.
- **The tax rate** is worked out from the amounts, because files do not have it. A rate of one of your tax groups that fits is used first. Lines with `Lineitem taxable` = `false` have no tax.
- **Orders that are already in the store** keep the tax they were imported with. Importing the file again does not change it.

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
- **Smart state splitting & service regions:** Countries in a single zone import cleanly as whole-country rates, while countries split across multiple zones (e.g. Contiguous US vs AK/HI) automatically expand into state/province rows. A rate import does not change where a warehouse ships. When a rate is for a place the warehouse does not serve, the preview says that it will not be used. Turn on **Sync warehouse service regions** (off by default) to add the imported destinations to the warehouse. It never limits a warehouse that ships worldwide, and it never adds "everywhere" to one that ships to chosen places.
- **Which rate a row means:** the export has the column `Merchello Rate ID`, so you can edit the state, the rate type or the limits of a rate. Leave it blank for a new rate. Files without the column match a rate by its type, place and limits. Rates, tiers and excluded regions of an option that the file does not list are only removed in the full mode, after you tick the box.
- **Blank limits:** in a **new** tier, a blank `Max` means "no upper limit". In a tier that exists, a blank limit changes nothing in the patch mode, and in the full mode the limit is only removed after you tick the box. A tier that would end before it starts keeps its limits, and the row is an error.
- **Which warehouse:** when a store has several warehouses, a row with a blank or unknown `Location` is skipped with an error, unless you choose a default warehouse or the row belongs to an option that exists.
- **Which option a row changes:** `Option Key` and `Merchello Rate ID` decide, and such a row needs no location. If it names another warehouse that exists, it is an error, because an import does not move options. In a Merchello export without the two IDs, a row changes an option only when its name, delivery days and warehouse fit exactly one. Otherwise the row is an error, and so are the other rows without IDs for that name. No second option is made. To add an option, give it a name that no option has. In a store with several warehouses, a file without a location needs a default warehouse in the import options.
- **Carrier-calculated rates & safe updates:** Live carrier-calculated rates (`DeliveryParticipant`) are flagged with a warning rather than silently dropped so you can enable Merchello's native dynamic carriers (`FedEx`, `UPS`, `DHL`, `EasyPost`, `Shipmondo`). Updating existing options preserves existing postcode rules and delivery-date schedules, invalidates `ShippingQuotes` cache automatically, and **Revert Run** safely removes newly created options/warehouses that aren't referenced by live orders.

### Product Reviews CSV Migration

Move historical ratings and UGC into Merchello's native reviews engine (Step 6 in Store Migration Studio) using **`reviews-csv`** (`ReviewsCsvSourceAdapter`):

- **Zero-mapping platform auto-detection:** Automatically detects **Judge.me** (both 2026 17-column and legacy CSV schemas), **REVIEWS.io**, **Feefo**, **Trustpilot**, **Yotpo**, and **Merchello Reviews CSV** exports—matching products by `product_handle`/`slug`, `sku`/`product_sku`/`productsearchcode`, or `external_product_id`.
- **Verified buyer cross-matching & deduplication:** Preserves platform verified flags and automatically cross-matches reviewer emails against your imported Customers and Invoices to award `IsVerifiedBuyer = true`. Re-running an import updates the same reviews and does not duplicate them. They are matched by `ExternalReviewId` (`metaobject_handle`, `review_id`, `id`), or by product, author email and text when the file has no ID. In a Merchello export the ID is the review's own ID, so edited reviews are updated.
- **Photos, replies & privacy:** Imports merchant replies (`reply`, `reply_date`), re-hosts external review photo URLs (`picture_urls`, `photo_urls`, `images`) safely through SSRF validation, maps curation/moderation status (`curated`, `status`; to publish a review that is marked as spam, change both, otherwise it stays spam with a warning), and **explicitly ignores IP address columns** (`ip_address`, `ipaddress`, `ip`, `reviewer_ip`, `client_ip`) so raw reviewer IP PII is never persisted. See [Product Reviews & Ratings](./product-reviews.md).

!!! tip "AI-Assisted Catalog Imports via MCP & Umbraco.AI"
    Both the [Built-In MCP Server](../ai/mcp-server.md) and [`Umbraco.Community.Merchello.AI`](../ai/umbraco-ai.md) (`merchello_stage_product_import`) stage products into an uncommitted `DataSyncSession` so a human reviews diffs and starts the import inside **Import & Export**—AI never writes products directly to the database. A field that the assistant leaves out stays as it is. If it asks to clear or remove something, its reply says what, and you confirm it in step 4.

## DataSync REST API (`/umbraco/api/v1/data-sync`)

Controller: [`DataSyncApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/DataSyncApiController.cs) (protected by `SectionAccessMerchello` and granular catalog/order/customer/review write permissions).

| Group | Endpoints |
| --- | --- |
| **Overview & Adapters** | `GET /data-sync/overview`, `GET /data-sync/adapters`, `GET /data-sync/templates/{entityType}` |
| **Sessions & Pulls** | `POST /data-sync/sessions/upload` (multipart CSV, 60 MB max), `POST /data-sync/sessions/shopify-api` (`ShopifyGraphQlPullRequestDto`), `GET /data-sync/sessions/{sessionId}`, `PUT /data-sync/sessions/{sessionId}` |
| **Inline Grid & Fixes** | `GET /data-sync/sessions/{sessionId}/grid?filter=&search=&page=&pageSize=`, `PATCH /data-sync/sessions/{sessionId}/cells`, `POST /data-sync/sessions/{sessionId}/auto-fix/{autoFixCode}` |
| **Commit & Export** | `POST /data-sync/sessions/{sessionId}/commit` (optional body, see below), `POST /data-sync/exports/start` (`StartDataSyncExportDto`) |
| **Runs, Artifacts & Revert** | `GET /data-sync/runs`, `GET /data-sync/runs/{runId}`, `GET /data-sync/runs/{runId}/issues`, `POST /data-sync/runs/{runId}/cancel`, `POST /data-sync/runs/{runId}/revert`, `GET /data-sync/runs/{runId}/artifacts/{artifactKind}` |
| **Mapping Presets** | `GET /data-sync/presets?entityType=`, `POST /data-sync/presets`, `DELETE /data-sync/presets/{presetId}` |
| **Account Activation** | `GET /customers/account-activation/summary`, `POST /customers/account-activation/send`, `POST /customers/{id:guid}/send-account-activation` *(on `CustomersApiController`)* |

**Confirming a commit.** Without a body, a commit clears and removes nothing. To confirm, read `dryRunPreview` of the session, show `valuesToClear` and `recordsToRemove` to a person, and send back the fingerprint of exactly that list:

```json
{ "clearBlankValues": true, "clearFingerprint": "<dryRunPreview.clearFingerprint>" }
```

`clearBlankValues` without the fingerprint is refused with `400`. When the list has changed since the preview, the commit is also refused, and the session has a new preview to show.

**Importing only what was checked.** Every session has a `fingerprint`, which changes when someone changes the kind of data, the source, the column mapping, the options or a cell. Send it as `sessionFingerprint` in the body of the commit. When the session has changed since then, the answer is `409` and nothing is imported: read the session again and show it. Without it, the session is imported as it is now.

**Changing a session.** `PUT /data-sync/sessions/{sessionId}` changes only what you send. Without `columnMappings` the present mapping stays, unless you change `entityType` or `sourceAdapterAlias`: then the columns are mapped again.

**Options for tax.** `taxPriceMode` (products) and `orderTaxMode` (orders) take the same values. `2` is the default: product prices are stored as they are, and the tax of each order is worked out. `1` says that the prices in the file include tax, and `0` that they exclude it. In `samplePricePreviews`, `storedNetPrice` is the price that the store will have; it includes tax when `storePricesIncludeTax` is `true`.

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
- **Interrupted runs:** One import runs at a time; the next one says what it waits for, for example *Waiting for another import to finish.* If a server stops during an import, the run is marked **Failed** at once when the site stops normally, or after `StaleRunTimeoutMinutes` (10 by default) when the server crashed. The next import then starts by itself. An interrupted run is never restarted automatically. Its message says how many items were processed. Those changes are saved: import the file again to add the rest, or revert the run to remove what it created. After a crash, the last few seconds of work may be missing from the numbers and from the revert. A server that was only paused checks before each batch whether its run was ended meanwhile, and then stops.
- **Reverting** never happens at the same time as an import, because it could overwrite what the import saves. A revert is refused while an import runs, and an import waits until a revert has finished. If the server stops during a revert, imports wait for about 10 minutes more, and you can start the revert again.
- **Cancelling** works from every server. The import stops before its next batch. What it saved until then stays, and you can revert it. If the server that ran the import is gone, the run ends as **Cancelled** after about 2 minutes.
- **Mapping presets** keep column names only, never values from the file.
- **Erased customers:** Erasing or deleting a customer also deletes the DataSync files that hold them. An import that starts at the same moment checks its file first. Reverting an import does not delete files. See [GDPR & Privacy](../customers/gdpr-and-privacy.md#import-and-export-files).

??? info "Legacy `ProductSync` Compatibility (`/umbraco/api/v1/product-sync/*`)"
    Merchello's v1.x product-only `ProductSyncApiController` (`/umbraco/api/v1/product-sync/*`) and `IProductSyncService` remain available for backwards compatibility with existing automation scripts, but all new integrations, UI workflows, multi-entity migrations, Shopify API pulls, and rollback support use **Universal DataSync** (`/umbraco/api/v1/data-sync/*` and `IDataSyncService`).

    Its imports and those of DataSync wait for each other, because both change products. An interrupted run is handled as described above, but it cannot be reverted.

    Its imports follow the same rules, with one difference: there is no step to confirm what is lost, so **nothing is ever cleared or removed**. A missing column, a blank cell and a picture that is not in the file change nothing. The run then has a `values_kept` warning that counts what was kept. To end a sale, write `0` as `Variant Compare At Price`; a blank cell leaves the product on sale. Variants that are not in the file stay on sale too, so switch them off in the backoffice. A new option for an existing product is an error, and an unknown tax code keeps the product's tax group. Its exports write the product's own `Status` (`active`, `draft` or `archived`), and `Published` is `TRUE` only for an active product with a variant that can be bought. A product without a URL is exported with a handle made from its name, so that importing the file changes that product and does not make a new one. If another product has the same handle or name, it is left out of the file with a `product_without_handle` warning: give it a URL and export again.

## Related Guides

- [Creating Custom DataSync Source Adapters](../extending/creating-import-source-adapters.md)
- [Products Overview & Publishing](products-overview.md) · [Inventory & Stock](inventory-and-stock.md) · [Product Reviews & Ratings](product-reviews.md)
- [Built-In MCP Server](../ai/mcp-server.md) · [Background Jobs](../background-jobs/background-jobs.md)
