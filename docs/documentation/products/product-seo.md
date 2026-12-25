---
description: Manage virtual product XML sitemaps (/sitemap-products.xml), product URL change history flags, and explicit 301/302 redirects across single- and multi-store Umbraco sites.
---

# Product SEO: Sitemap, URL Change History & Redirects

Because Merchello renders product pages virtually via `ProductContentFinder` rather than as Umbraco content nodes, Umbraco's built-in Redirect URL Management and content-tree sitemaps cannot see product URLs. Merchello fills both gaps natively while keeping merchants in full control of redirects.

## Virtual Product XML Sitemap

Merchello dynamically serves a standards-compliant XML sitemap for all published products at:

- **Default store:** `/sitemap-products.xml`
- **Path-prefixed multi-store storefronts:** `/{storePrefix}/sitemap-products.xml` (for example, `/uk/sitemap-products.xml` or `/eu/de/sitemap-products.xml`)

You can inspect live coverage metrics, copy the canonical URL, or open the XML directly from **Merchello → Catalog & Marketing → Products → URL Redirects & Sitemap**.

### What Is Included & Excluded

| Product State | Included in Sitemap? |
| --- | --- |
| `Active` within publish window, `NoIndex = false`, non-empty `RootUrl`, at least one variant | **Yes** |
| `Draft` or `Archived` | Excluded |
| `Hide from Search Engines` (`NoIndex = true`) | Excluded |
| Future `PublishAtUtc` or past `UnpublishAtUtc` | Excluded |
| Missing/blank `RootUrl` or outside a restricted store's assigned catalog | Excluded |

### Sitemap Features

- **50,000-URL Sitemap Index Pagination:** When a store exceeds 50,000 product URLs (including localized URLs), `/sitemap-products.xml` automatically emits a `<sitemapindex>` referencing `/sitemap-products-1.xml`, `/sitemap-products-2.xml`, and so on. Out-of-range page numbers return `404 Not Found`.
- **Multi-Language `hreflang` Alternates:** Products with translated URL slugs emit `<xhtml:link rel="alternate" hreflang="..." href="..." />` plus `hreflang="x-default"` across every language variant. Non-ASCII localized slugs (for example `/da/blå-jakke`) are RFC 3986 percent-encoded automatically.
- **Caching & Bot Protection:** Responses emit `Cache-Control: public, max-age=300`, `Last-Modified`, and deterministic `ETag` headers with `HEAD`, `If-Modified-Since`, and `304 Not Modified` support, backed by per-store cache invalidation on product save/delete/schedule transitions and a `120 req/min/IP` rate limit.

!!! tip "Submitting to Search Engines"
    Reference your product sitemap in `robots.txt` alongside your Umbraco content sitemap:

    ```text
    Sitemap: https://yourstore.com/sitemap.xml
    Sitemap: https://yourstore.com/sitemap-products.xml
    ```

---

## Product URL Change Flags & History (Zero Automatic 301s)

Merchello **never silently creates automatic 301 redirects** when you save a product. Automatic permanent redirects can accidentally cache typos in visitors' browsers, create unwanted redirect clutter from draft/staging edits, or conflict with CDN/Cloudflare/IIS/Skybrud redirect layers.

Instead, whenever a product's **Product URL** (`RootUrl`), a **Translated URL Slug**, or a **Variant URL** changes on save:

1. Merchello records an immutable **URL Change History** entry (`Previous URL` → `New URL`, type, language, timestamp, and staff user) with status **Pending**.
2. A visible flag appears in three places:
   - An amber warning badge on the product's **SEO** tab and a **Product URL change flagged** banner above the history table.
   - A warning popover icon on the product's row in the **Products** list (for both physical and digital products).
   - The store-wide **Merchello → Catalog & Marketing → Products → URL Redirects & Sitemap → URL Change History** queue.

For every flagged change, you explicitly choose how to handle it:

| Action | Result |
| --- | --- |
| **Activate 301** / **Activate 302** | Creates an active cached redirect pointing directly to the product's **current live URL** (even if the slug was edited multiple times) and marks the history entry **Redirect Active**. |
| **Dismiss** / **Dismiss all** | Clears the warning flag without creating any redirect (ideal for typo fixes, unpublished drafts, or external CDN handling). You can still activate a redirect later from the history row if needed. |
| **Export CSV** | Downloads a UTF-8 formula-safe CSV of recorded URL changes to hand off to Cloudflare, Nginx, IIS, or Skybrud Redirects. |

---

## Managing Active 301 / 302 Redirects

Manage all active redirects for a product on its **SEO** tab, or manage all redirects across the active store under **Merchello → Catalog & Marketing → Products → URL Redirects & Sitemap → Active Redirects**.

### Routing Precedence & Safety Guarantees

1. **Live content always wins:** `UrlRedirectContentFinder` runs **after** real Umbraco content pages, URL aliases (`ContentFinderByUrlAlias`), built-in checkout routes (`CheckoutContentFinder`), and live published products/variants (`ProductContentFinder`). An active Umbraco page, checkout route, or published product is never shadowed by a stale redirect.
2. **Automatic chain flattening:** Adding `B → C` automatically flattens an existing `A → B` rule to `A → C` (and adding `X → A` flattens immediately to `X → C`, including across culture fallback chains) so search engines never hit multi-hop redirect chains.
3. **Loop & open-redirect protection:** Self-redirects (`A → A`), circular loops (`A → B` + `B → A`), external URLs (`https://...`), protocol-relative paths (`//...`), directory traversal (`..`), and reserved system routes (`/umbraco`, `/checkout`, `/api`, `/merchello`, `/discount`, `/app_plugins`, `/.well-known`, `/sitemap-products*.xml`) are rejected.
4. **Culture, variant & store-prefix preservation:** Language-prefixed culture-scoped redirects (`/da/gammel-frakke`) match before language stripping, and redirects linked to a product automatically forward trailing variant segments (`/old-jacket/red-xl` → `/new-jacket/red-xl`). Multi-store path prefixes (`/uk/...`) and incoming query strings (`?utm_source=...`) are preserved cleanly.

### CSV Import & Export

Under **Active Redirects**, click **Export CSV** to download active rules or **Import CSV** to bulk-load redirects (max `2 MB`, up to `5,000` rows per file).

Expected CSV columns (case-insensitive; underscores, hyphens, and spaces are ignored):

```csv
sourcePath,targetPath,statusCode,culture
/old-wool-coat,/new-wool-coat,301,
/da/gammel-frakke,/da/ny-frakke,301,da-DK
/summer-promo,/seasonal-offers,302,
```

- **Accepted header aliases:**
  - **Source:** `sourcePath`, `source`, `from`, `oldurl`, `oldpath`, `previouspath`
  - **Target:** `targetPath`, `target`, `to`, `newurl`, `newpath`
  - **Status code:** `statusCode`, `status`, `code`, `httpstatus` *(defaults to `301` when omitted)*
  - **Culture:** `culture`, `language`, `locale`
- Toggle **Overwrite existing redirects** to update matching `(sourcePath, culture)` rules instead of skipping duplicates.
- Rows are saved in batches of 500, so that the shop can go on saving orders during a large import. If the import stops halfway, the message says how many rows were not processed. The batches before that are saved. Import the same file again to add the rest: rows that are already there are skipped, or updated when **Overwrite existing redirects** is on.
- In multi-store setups, redirects and effective URL-change resolution badges (`Pending` vs `Redirect Active`) are strictly isolated per store. Select a specific store in the Backoffice top bar before creating, activating, importing, editing, dismissing, or deleting redirects.

---

## Backoffice REST API (`ProductSeoApiController`)

Base path: `/umbraco/api/v1` (protected by `SectionAccessMerchello` plus `Catalog.Read` / `Catalog.Write`, scoped to the active store):

| Method | Route | Permission | Purpose |
| --- | --- | --- | --- |
| `GET` | `/products/seo/sitemap-summary` | `Catalog.Read` | Virtual product XML sitemap URL and coverage metrics |
| `GET` | `/products/{productRootId:guid}/url-history` | `Catalog.Read` | URL/slug change history for a single product root |
| `GET` | `/products/url-history` | `Catalog.Read` | Store-wide paginated URL change queue (`?resolution=&productRootId=&search=&page=&pageSize=`) |
| `GET` | `/products/url-history/export` | `Catalog.Read` | Export formula-safe UTF-8 CSV of recorded URL changes |
| `POST` | `/products/url-history/{historyId:guid}/dismiss` | `Catalog.Write` | Dismiss a single pending URL change flag without creating a redirect |
| `POST` | `/products/{productRootId:guid}/url-history/dismiss-all` | `Catalog.Write` | Dismiss all pending URL change flags for a product root |
| `POST` | `/products/url-history/{historyId:guid}/activate-redirect` | `Catalog.Write` | Activate a `301` or `302` redirect from a recorded history entry |
| `GET` | `/products/redirects` | `Catalog.Read` | Paginated active redirects (`?search=&productRootId=&culture=&statusCode=&isFromHistory=`) |
| `GET` | `/products/redirects/{id:guid}` | `Catalog.Read` | Get a single store-scoped redirect rule |
| `POST` | `/products/redirects` | `Catalog.Write` | Create a manual `301` or `302` redirect rule |
| `PUT` | `/products/redirects/{id:guid}` | `Catalog.Write` | Update an existing redirect rule |
| `DELETE` | `/products/redirects/{id:guid}` | `Catalog.Write` | Delete a redirect rule |
| `GET` | `/products/redirects/export` | `Catalog.Read` | Export active redirects as a formula-safe UTF-8 CSV |
| `POST` | `/products/redirects/import` | `Catalog.Write` | Bulk-import redirects from CSV (`?overwriteExisting=false`, max `2 MB`, up to `5,000` rows) |
