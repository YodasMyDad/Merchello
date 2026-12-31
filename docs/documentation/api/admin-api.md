---
description: Authenticate to the Merchello Admin API with Scoped M2M Admin API Keys (mk_live_*) or Umbraco API User OAuth Bearer tokens, understand pagination and error formats, and browse all /umbraco/api/v1 route areas.
---

# Admin API Overview

The Admin API powers the Merchello backoffice UI and exposes full store management under `/umbraco/api/v1`. Use it when building ERP/PIM sync pipelines, B2B self-service portals, automated catalog/CSV workflows, or custom reporting dashboards.

!!! tip "Explore live schemas in Swagger UI"
    Most site builders do not need to hand-craft DTOs. Use the interactive Swagger UI documented in [OpenAPI / Swagger Documentation](openapi-swagger.md) to inspect exact request/response schemas, test endpoints live, or generate typed clients.

---

## Authentication

All Admin API controllers inherit from `MerchelloApiControllerBase` (`[BackOfficeRoute("api/v{version:apiVersion}")]`, `[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]`, `[MapToApi("merchello")]`) and declare `[ApiVersion("1.0")]`. Every action additionally declares a granular capability policy (`MerchelloAuthorizationPolicies.*`, backed by Umbraco User Group `Merchello.*` permission verbs; see [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)).

- Supports **Scoped M2M Admin API Keys (`mk_live_*`)** (no Umbraco Backoffice user session or OAuth token exchange required) as well as **Umbraco Management API authentication** (OpenIddict OAuth 2.0 Bearer tokens or an authenticated backoffice user session). On **Umbraco 19 (Merchello `4.x`)**, `MerchelloAuthorizationPolicies` accepts both OpenIddict Bearer tokens and Umbraco 19's cookie-based backoffice authentication scheme (`Constants.Security.BackOfficeAuthenticationType`); because cookie auth carries no antiforgery token, all backoffice `GET` actions are strictly read-only and never mutate state.
- Returns **`400 Bad Request`** if a request combines `X-Merchello-Api-Key` with a separate non-`mk_` `Authorization: Bearer` token (ambiguous dual credentials), **`401 Unauthorized`** when no valid key/token/session is present, **`429 Too Many Requests`** (with `Retry-After`) when an API key exceeds its per-minute rate limit or an IP exceeds `30` invalid API-key attempts per minute, and **`403 Forbidden`** when the caller lacks access to **Merchello** (`Merchello.Section`), lacks the required `Merchello.*` capability verb, targets a disallowed store, or exceeds their configured store-currency refund cap.

### Option 1: Scoped M2M Admin API Keys (`mk_live_*`)

For ERP, PIM, middleware, Zapier/Make, and headless backend integrations, create a dedicated **Scoped M2M Admin API Key** directly in **Merchello → Configuration → Developer → API Keys** (`Merchello.Settings.Read` to view keys and permissions; `Merchello.Settings.Write` to create, update, rotate, revoke, or delete keys):

<figure class="merch-shot" markdown>
  <div class="merch-shot__chrome"><span class="merch-shot__dots"><span></span><span></span><span></span></span><span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-api-keys</span><span class="merch-shot__zoom-hint">Click to zoom</span></div>

  ![Backoffice M2M Admin API Keys Workspace](../assets/screenshots/backoffice-api-keys.png)

  <figcaption><strong>Scoped M2M Admin API Keys</strong> — Issue least-privilege <code>mk_live_*</code> keys with store scope, per-minute rate limits, expiration, and CIDR allowlists.</figcaption>
</figure>

1. Open **Merchello → Configuration → Developer → API Keys** and click **Create API Key**.
2. Choose a **Store Scope** (pin to a single store or allow **All Stores** if permitted), select only the minimum **Merchello RBAC permissions** required, and optionally configure a **Rate Limit** (`1–10,000` req/min, default `120`), **Expiration**, and **IPv4/IPv6 CIDR Allowlist**.
3. Copy the plaintext `mk_live_*` key from the one-time secret banner — Merchello stores only a per-key salted HMAC-SHA256 hash and cannot retrieve the secret again (rotate anytime to issue a replacement key).
4. Pass the key on any `/umbraco/api/v1/*` request via **`X-Merchello-Api-Key`** or **`Authorization: Bearer mk_live_...`**:

```bash
curl -X GET "https://yourdomain.com/umbraco/api/v1/orders?page=1&pageSize=25" \
  -H "X-Merchello-Api-Key: mk_live_YOUR_SECRET_KEY" \
  -H "Accept: application/json"
```

```bash
# Equivalent Bearer header format
curl -X GET "https://yourdomain.com/umbraco/api/v1/products?page=1&pageSize=25" \
  -H "Authorization: Bearer mk_live_YOUR_SECRET_KEY" \
  -H "Accept: application/json"
```

**Built-in M2M API Key Security Guardrails:**

- **Strict least-privilege RBAC:** A key's granted `Merchello.*` scopes are always enforced (even if `Merchello:Authorization:EnforcementMode` is set to `LegacySectionOnly`). Creators cannot grant permissions or stores they do not hold themselves.
- **Gift cards:** Changing cards needs `Merchello.GiftCards.Manage`, and reading a full code needs `Merchello.GiftCards.ViewCodes`. The audit trail records every code a key reads, with the name of the key.
- **No automated refunds:** `Merchello.Payments.Refund` cannot be assigned to M2M API keys because refunds enforce per-user store-currency caps and require a human Backoffice session.
- **No self-management:** API keys receive `403 Forbidden` on `/umbraco/api/v1/api-keys*` — keys can only be viewed (`Merchello.Settings.Read`), created, updated, rotated, revoked, or deleted (`Merchello.Settings.Write`) by an authenticated Umbraco Backoffice user.
- **No ambiguous dual credentials:** Sending `X-Merchello-Api-Key` together with a non-`mk_` `Authorization: Bearer` token is rejected immediately with `400 Bad Request`.
- **Invalid-key brute-force throttling:** Failed API key authentication attempts are throttled at **`30` attempts / min / IP** (`429 Too Many Requests` + `Retry-After`, bucket `commerce-api-key-auth-fail:{ip}`) before hitting the database.
- **Store pinning:** A key pinned to a specific store automatically scopes all requests to that store and rejects conflicting `X-Merchello-Store` headers with `403 Forbidden`.
- **Rate-limit headers & audit attribution:** Every authenticated API key response includes `X-RateLimit-Limit` and `X-RateLimit-Remaining` headers (returning `429 Too Many Requests` + `Retry-After` when exceeded), and all mutations are attributed in the [Compliance Audit Trail](../store-configuration/audit-trail.md) as `Source = "API"` (`API Key: <Name> (<Prefix>)`).

### Option 2: Authenticating with an Umbraco API User

For server-to-server automation (ERP, PIM, scheduled jobs, B2B backends), authenticate with an Umbraco API User using OAuth 2.0 `client_credentials`:

1. **Grant section access and granular permissions on a User Group:** In the Umbraco Backoffice, go to **Users > User Groups** and edit (or create) a group that has the **Merchello** section (`Merchello.Section`) enabled along with only the specific **Merchello permissions** (`Merchello.Catalog.*`, `Merchello.Orders.*`, `Merchello.Customers.*`, etc.) your integration requires.
2. **Create an API User:** Go to **Users > Create > API User**, assign it to that User Group, and create a new **Client Secret**. Copy both the **Client ID** and **Client Secret** (the secret is shown only once).
3. **Request an access token:** Exchange your credentials at Umbraco's backoffice token endpoint:

```bash
curl -X POST "https://yourdomain.com/umbraco/management/api/v1/security/back-office/token" \
  -H "Content-Type: application/x-www-form-urlencoded" \
  -d "grant_type=client_credentials" \
  -d "client_id=YOUR_API_USER_CLIENT_ID" \
  -d "client_secret=YOUR_API_USER_CLIENT_SECRET"
```

Response (`200 OK`):

```json
{
  "access_token": "eyJhbGciOiJSUzI1NiIs...",
  "token_type": "Bearer",
  "expires_in": 3600
}
```

4. **Call any Merchello Admin API endpoint with the Bearer token:**

```bash
curl -X GET "https://yourdomain.com/umbraco/api/v1/orders?page=1&pageSize=25" \
  -H "Authorization: Bearer eyJhbGciOiJSUzI1NiIs..." \
  -H "Accept: application/json"
```

!!! warning "Protect API User Credentials"
    Never embed API User `client_secret` values in browser JavaScript or mobile apps. Keep OAuth token exchange strictly on trusted backend servers and rotate secrets periodically.

### Changing Store Settings and Assignments

Use `PATCH` to change single values. Everything you do not name stays as it is.

| Endpoint | Body |
| --- | --- |
| `PATCH /settings/store-configuration` | `{ "changes": [{ "field": "store.pricesIncludeTax", "value": true, "expectedValue": false }] }` |
| `PATCH /stores/{id}` | `{ "changes": [{ "field": "displayName", "value": "UK" }], "addAllowedUserGroupKeys": [], "removeAllowedUserGroupKeys": [] }` |
| `PATCH /stores/{id}/domains` | `{ "changes": [{ "id": "...", "value": { "hostname": "uk.example.com", "isPrimary": true }, "expectedValue": { ... } }] }` (leave out `id` to add, `value` to remove) |
| `PATCH /stores/{id}/catalog` | `{ "restrictCatalogToAssignedProducts": true, "addProductRootIds": [], "removeProductRootIds": [] }` |
| `PATCH /stores/{id}/warehouses` | `{ "restrictWarehousesToAssigned": true, "addWarehouseIds": [], "removeWarehouseIds": [] }` |
| `PATCH /products/{id}/stores` | `{ "addStoreIds": [], "removeStoreIds": [] }` |
| `PATCH /products/{id}/selling-plans` | `{ "addSellingPlanGroupIds": [], "removeSellingPlanGroupIds": [] }` |

- `field` is the path of the value in the matching `GET` response.
- `expectedValue` is optional. When the current value is different, nothing is saved and the answer is **`409 Conflict`**, with the current values in `settingConflicts`.

!!! warning "`PUT` replaces the whole list"
    `PUT` on the same addresses saves exactly what you send. (Only for a product's stores, a user limited to some stores never changes the others.) What you leave out of a list is removed, and old values replace new ones, so it can undo a change that a colleague made after you loaded the data. Use `PATCH` wherever you can.

    For `PUT /settings/store-configuration` you can also send back the `version` from the `GET` response. If the settings changed since then, nothing is saved and the answer is `409 Conflict`. Load the settings again and repeat your change. Leave `version` out to replace all settings without this check.

!!! warning "`PUT /products/{id}/options` deletes what the list leaves out"
    The body is the complete list of options and values. An option or value that is not in it is deleted, **together with its variants and their stock**. There is no check for changes in between: when a colleague added a size after you loaded the product, sending your older list back deletes that size and its variants without a message. Always call `GET /products/{id}` just before, change that list, keep every `id`, and send it back at once. The Backoffice does the same.

### Multi-Store Scoping (`X-Merchello-Store`)

On multi-store installations, pass `X-Merchello-Store: {storeKey}` (or store `Guid`, or `?storeId=`) on Admin API calls to target a specific store:

- **Default behavior:** If omitted, requests resolve to the default store (or the user's first accessible store if the default store is restricted to another User Group).
- **Cross-store aggregate reads:** Pass `X-Merchello-Store: all` on supported list/reporting endpoints (such as `GET /orders`) when the caller has access to 2+ stores.
- **Strict isolation errors:** Targeting an unknown or archived store returns **`404 Not Found`**; targeting a store outside your User Group's `AllowedUserGroupKeys` returns **`403 Forbidden`**; saving `PUT /settings` with a mismatched `StoreKey` returns **`409 Conflict`**. See [Multi-Store Overview & Backoffice Setup](../global-commerce/multi-store.md).

---

## Pagination, Filtering & Error Conventions

- **Pagination query parameters:** List endpoints accept `page` (1-based, default `1`), `pageSize` (typically `25`–`50`, capped server-side), `sortBy`, `sortDirection` (`asc` / `desc`), and resource-specific filters (e.g., `searchTerm`, `status`, `fromDate`, `toDate`).
- **Paged response shape:** Returns `{ "items": [...], "page": 1, "pageSize": 25, "totalItems": 142, "totalPages": 6 }` (matching `PaginatedList<T>` / `*PageDto`).
- **Status codes & errors:**
  - `200 OK` / `201 Created` / `204 No Content`: successful query, creation, or deletion.
  - `400 Bad Request`: domain validation or `CrudResult<T>` failure (returns validation messages in the response body; see [CrudResult Pattern](../advanced/crud-result-pattern.md)).
  - `401 Unauthorized` / `403 Forbidden`: expired/missing Bearer token or missing `Merchello.Section` permission.
  - `404 Not Found`: target entity ID does not exist.
  - `409 Conflict`: the value was changed by somebody else, or the request targets another store than the active one.
- **Dates:** All dates are in UTC and end in `Z`, for example `2026-07-01T12:00:00Z`. A date that you send without a time zone counts as UTC. Due dates, expiry dates and billing periods are days: show them in UTC, or readers in another time zone see the day before or after.
- **Store currency reporting:** Financial metrics and exports return both presentment currency fields and `*InStoreCurrency` equivalents.

---

## API Areas

| Area | Route prefix(es) under `/umbraco/api/v1` | Capabilities |
| --- | --- | --- |
| **Orders, Drafts, Returns, Statuses & Shipments** | `/orders/*`, `/shipments/*`, `/draft-orders*`, `/returns*`, `/return-reasons*`, `/invoices/{invoiceId}/returns*`, `/custom-order-statuses*`, `/document-templates*` | Query, create manual/draft orders (`POST /draft-orders`, payment links, quote PDFs, convert/cancel), edit/preview invoices, apply discounts, cancel, add notes, batch-mark paid, export CSV rows (`POST /orders/export`, requires `Orders.Read` + `Customers.Export`), full Returns/RMA lifecycle & configurable return reasons (`ReturnsApiController`), custom order statuses (`PUT /orders/{orderId}/custom-status`), PDF/document templates, shipments, explicit-release fulfilment (`POST /orders/{orderId}/fulfillment/release`) |
| **Payments, Gift Cards & Subscriptions** | `/invoices/{id}/payments*`, `/payments/*`, `/payment-links*`, `/saved-payment-methods/*`, `/gift-cards*`, `/subscriptions*`, `/selling-plans*` | Payment status, manual payments, manual capture (`POST /payments/{id}/capture`), authorization void (`POST /payments/{id}/void`), refund preview & processing with per-group refund caps, the answer about a refund without a clear answer (`POST /payments/{id}/unconfirmed-refunds/{refundId}/resolve`), payment link lifecycle, vaulted methods, gift card issue/bulk/activate/suspend/cancel/reload/adjust/transactions full code (`POST /gift-cards/{id}/reveal-code`; all other responses have masked codes), search with the code in the body (`POST /gift-cards/search`) and bought cards that wait for staff (`/gift-cards/purchased/{invoiceId}`), subscription metrics/pause/resume/cancel/quantity/sync (`POST /subscriptions/{id}/sync`), and Subscribe & Save selling plan groups/plans (`SellingPlansApiController`) |
| **Multi-Store, Markets & Localization** | `/stores*`, `/products/{id}/stores`, `/markets*`, `/price-lists*`, `/localization/*` | Storefront CRUD, domain/catalog/warehouse assignments, per-store provider override inspection/removal, markets, fixed price lists & entries, multi-language translations (products, collections, filters, shipping options, emails) |
| **Products, Bundles, SEO, Reviews, Waitlist & Search** | `/products*`, `/products/{id}/bundle-components`, `/products/types*`, `/products/collections*`, `/products/seo/*`, `/products/url-history*`, `/products/redirects*`, `/filter-groups*`, `/filters*`, `/reviews*`, `/back-in-stock*`, `/search-providers*`, `/search/global` | Product root & variant CRUD, bundle components (`ProductBundleConfigDto`), options/add-ons, types, collections, filter groups, shipping exclusions, SEO sitemap summary, product URL history & 301/302 redirect import/export (`ProductSeoApiController`), product review moderation/replies/invitations (`ReviewsApiController`), Back-in-Stock Waitlist administration & manual notification processing (`BackInStockApiController`), pluggable search provider activation/settings/index rebuild & stats, and Backoffice global command-palette search (`BackofficeSearchApiController`) |
| **Product Feeds & Sync** | `/product-feeds*`, `/product-sync/*`, `/data-sync/*` | Multi-channel Google Shopping (XML + Promotions), OpenAI (JSONL/JSON/CSV/TSV), and social catalog feeds (Meta/Facebook & Instagram, TikTok Catalog, Pinterest Catalog in CSV/TSV/XML + `.gz`), validation, metadata, Shopify-format CSV import/export runs, and multi-entity data sync |
| **Customers, Privacy & Segments** | `/customers*`, `/customer-segments*` | Manual customer creation (`POST /customers`), zero-history delete (`DELETE /customers/{id}`), atomic customer merge (`/customers/merge/preview`, `/customers/merge`), GDPR privacy summary (`/privacy-summary`), DSAR JSON export (`/dsar-export`), Right-to-Erasure anonymization (`POST /customers/{id}/erase`), B2B tax exemptions, tags, statements, manual & automated segments |
| **Discounts & Upsells** | `/discounts*`, `/upsells*`, `/abandoned-checkouts*` | Discount rules/codes/metrics, pre- & post-purchase upsell rules/analytics, abandoned checkout inspection & recovery resend |
| **Shipping, Warehouses, Inventory & Tax** | `/warehouses*`, `/inventory*`, `/suppliers*`, `/shipping-options*`, `/shipping-costs*`, `/shipping-weight-tiers*`, `/shipping-price-tiers*`, `/shipping-quantity-tiers*`, `/shipping-postcode-rules*`, `/tax-groups*`, `/shipping-tax-overrides*` | Warehouses, warehouse & cross-warehouse inventory and immutable stock movement ledger (`/inventory`, `/inventory/movements`, `/warehouses/{id}/inventory`, `/stock/set`, `/stock/adjust`, `/warehouses/stock/transfer`), service regions, suppliers, flat-rate destination/weight/price/quantity tiers & postcode rules, tax groups/rates, regional shipping tax overrides |
| **Providers** | `/payment-providers*`, `/shipping-providers*`, `/tax-providers*`, `/fulfilment-providers*`, `/exchange-rate-providers*`, `/address-lookup-providers*`, `/search-providers*`, `/review-providers*` | Install, configure, toggle, test connections, inspect sync logs, and simulate payment/fulfilment webhooks across all provider types (including `ReviewProvidersApiController` for **Providers → Reviews** and `SearchProvidersApiController` for **Providers → Search**) |
| **Email & Webhooks** | `/emails*`, `/webhooks*` | Email template config, topics/tokens/attachments, preview & test send; outbound webhook subscriptions & deliveries (see [Webhook API](webhook-api.md)) |
| **Setup, Onboarding & Upgrade** | `/setup/*`, `/upgrade/*` | Initial Setup Wizard & Getting Started checklist (`SetupApiController`), plus v1 → v2 Upgrade Assistant auditing, user group access grants, `appsettings.json` import, legacy secret encryption, unpaid invoice handling, WorldPay/SFTP fixes, and secret generation (`UpgradeApiController`) |
| **Permissions, API Keys, Audit, Reporting & Settings** | `/permissions/current`, `/api-keys*`, `/audit*`, `/reporting/*`, `/settings*`, `/currencies*`, `/countries*` | Effective user permissions & refund cap introspection; human-Backoffice-only M2M Admin API key CRUD/rotate/revoke (`/api-keys*`); append-only store-scoped Compliance Audit Trail query, entity/user/correlation history & CSV/JSON/PDF export (`/audit*`); KPIs, multi-granularity time-series & COGS/profit breakdowns, best sellers, tax liability, product/SKU performance, dimensional sales, payment/FX reconciliation, inventory valuation & dead stock, customer LTV/cohorts, and streaming CSV/XLSX exports; store configuration & mode switching; supported currency catalog (`/currencies`) & country/region lookups |
| **Built-In MCP & AI Proposals** | `/mcp/*`, `/mcp/proposals/*` *(plus public `/merchello/mcp`, `/merchello/oauth/*`, `/.well-known/oauth-*/merchello/*`)* | Backoffice MCP connection self-test, OAuth app grant revocation, scoped API key lifecycle, OAuth consent approval/denial (`McpAdminApiController`), and Backoffice-only guarded AI proposal review, CAS execution, zero-secret provider handoff completion, and cancellation (`McpProposalsApiController`) |
| **Platform, Sync & Dev Tools** | `/config-sync/*`, `/actions*`, `/health-checks*`, `/ucp-test/*`, `/notifications`, `/seed-data/*`, `/ping` | Declarative config sync export/preview/import (`uSync`/`Deploy` parity), custom [Merchello Actions](../advanced/actions-system.md), store health checks, UCP flow test runner, notification/handler priority introspection, seed data install, connectivity ping |

---

## When to Use the Admin API

Use the [Storefront API](storefront-api.md) and [Checkout API](checkout-api.md) for shopper-facing experiences. Use the Admin API when building:

- Custom B2B portals managing orders, statements, or customers outside Umbraco
- Scheduled automation (bulk catalog updates, CSV exports, sync jobs)
- ERP / PIM / warehouse integrations
- Custom reporting dashboards

## Related Guides

- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Compliance Audit Trail](../store-configuration/audit-trail.md)
- [Built-In MCP Server](../ai/mcp-server.md)
- [GDPR, Privacy & Merging](../customers/gdpr-and-privacy.md)
- [OpenAPI / Swagger Documentation](openapi-swagger.md)
- [Webhook API](webhook-api.md)
- [Backoffice Overview](../backoffice/backoffice-overview.md)
- [Reporting and Analytics](../reporting/reporting-overview.md)
