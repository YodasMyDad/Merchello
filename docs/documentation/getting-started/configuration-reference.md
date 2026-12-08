---
description: Merchello configuration guide with a clear separation between Backoffice Store Settings and appsettings.json infrastructure configuration, starter recipes, and full technical reference.
---

# Configuration Reference

Merchello uses a **single-owner configuration model** so every setting lives in **one** clear place with zero conflicting defaults:

| Layer | Where You Configure It | What Belongs Here |
| --- | --- | --- |
| **Store & Merchant Settings** | **Umbraco Backoffice (`Merchello > Settings` & Setup Wizard)** (persisted in `MerchelloStore`) | Store identity (name, email, phone, logo, website URL, address), base currency, default shipping country, `DisplayPricesIncTax`, `ShowStockLevels`, `LowStockThreshold`, invoice prefix, Store Mode (`Simple` / `Advanced`), policies & legal URLs, checkout branding/terms, email sender & theme, abandoned checkout & invoice reminder schedules, UCP store toggles, and Built-In MCP server toggles/quotas. |
| **Infrastructure & Deployment Settings** | **`appsettings.json` / Environment Variables / Key Vault** (bound under `"Merchello"`) | Headless routing toggles (`EnableCheckout`, `EnableProductRendering`), `InstallSeedData`, secrets (`DownloadTokenSecret`), rounding & extensibility strategies, view locations, checkout session/expiration timeouts, cache/retry/worker tuning, protocol TLS/version settings, and MCP host kill-switch/TTL/velocity caps. |

!!! tip "Zero `appsettings.json` required to start"
    Fresh installs work out of the box with no `"Merchello"` section in `appsettings.json` at all. Complete the guided Setup Wizard on first entry to **Merchello** (or configure **Merchello > Settings** directly), and add `appsettings.json` keys only when customizing infrastructure behavior or providing secrets.

!!! info "Upgrading or pre-seeding via `appsettings.json`"
    Before a store is saved in Backoffice for the first time, Merchello cleanly bootstraps initial values from any matching legacy keys in `appsettings.json` using the exact same defaults as `MerchelloStore`. Once store settings exist in the database, Backoffice is authoritative, and both startup logs and the built-in **Store Configuration & Go-Live Readiness** health check warn you if redundant merchant keys remain in `appsettings.json`.

## Common `appsettings.json` Recipes

Layer only the infrastructure settings your environment needs:

=== "Development"

    ```json
    {
      "Merchello": {
        "InstallSeedData": true,
        "DownloadTokenSecret": "dev-only-secret-change-in-production-min-32-chars"
      }
    }
    ```

=== "Production Store"

    ```json
    {
      "Merchello": {
        "InstallSeedData": false,
        "DownloadTokenSecret": "",
        "Checkout": {
          "UnpaidInvoiceExpirationHours": 24
        }
      }
    }
    ```

    !!! tip "Keep secrets out of `appsettings.json`"
        Provide `Merchello__DownloadTokenSecret` via environment variables, Azure Key Vault, or User Secrets rather than committing secrets to source control. Configure store identity, currency, colors, and policies in **Merchello > Settings**.

=== "Headless SPA"

    ```json
    {
      "Merchello": {
        "EnableCheckout": false,
        "EnableProductRendering": false,
        "InstallSeedData": false,
        "Cookies": {
          "SameSite": "None"
        }
      }
    }
    ```

    !!! tip "Full Headless Setup"
        Omit `"Cookies": { "SameSite": "None" }` when serving your SPA and `/api/merchello/*` behind a same-origin reverse proxy. Configure your storefront **Website URL** in **Merchello > Settings > Store** and see the [Headless & SPA Guide](./headless-spa-guide.md) for CORS, Umbraco Delivery API, and payment setup.

## Top-Level Infrastructure Settings

Bound from `"Merchello"` to [MerchelloSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/MerchelloSettings.cs) in [MerchelloBuilderExtensions.Configuration.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Configuration.cs):

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnableCheckout` | `bool` | `true` | Enables integrated checkout route hijacking (`/checkout/*`) and `/checkout/reset-password`. Set `false` for headless checkouts (`/api/merchello/checkout/*` stays active). |
| `EnableProductRendering` | `bool` | `true` | Enables virtual product routing via `ProductContentFinder`. Set `false` for headless installs. |
| `InstallSeedData` | `bool` | `false` | Exposes the **Install Sample Data** panel in the backoffice. Essential DataTypes always install. |
| `DefaultRounding` | `MidpointRounding` | `AwayFromZero` | Monetary rounding (`AwayFromZero` for commerce; `ToEven` for banker's rounding). |
| `OrderGroupingStrategy` | `string?` | `null` | Custom strategy key (e.g. `"vendor-grouping"`) or fully qualified type name. `null` uses `"default-warehouse"`. |
| `ShippingAutoSelectStrategy` | `string` | `"cheapest"` | Auto-selection during checkout init: `"cheapest"`, `"fastest"`, or `"cheapest-then-fastest"`. |
| `MaxProductOptions` | `int` | `5` | Maximum options per product (higher values cause exponential variant growth). |
| `MaxOptionValuesPerOption` | `int` | `20` | Maximum values per option. |
| `ProductDescriptionDataTypeKey` | `Guid?` | `null` | Umbraco DataType GUID for the product description TipTap editor; created automatically if `null`. |
| `DefaultMemberGroup` | `string` | `"MerchelloCustomer"` | Member group assigned to accounts created at checkout (auto-created if missing). |
| `DefaultMemberTypeAlias` | `string` | `"Member"` | Umbraco member type alias for checkout account creation. |
| `DownloadTokenSecret` | `string` | `""` | **Required for digital products:** HMAC-SHA256 secret for download tokens (min 32 chars; throws `InvalidOperationException` if unset when generating links). |
| `DefaultDownloadLinkExpiryDays` | `int` | `30` | Days until download links expire (`0` = never). Overridable per product. |
| `DefaultMaxDownloadsPerLink` | `int` | `0` | Max downloads per link (`0` = unlimited). Overridable per product. |

### Option Type, UI Aliases & Product View Locations

Explicitly configuring any of these arrays replaces the default list cleanly (no duplicate appending):

| Setting | Default | Description |
| --- | --- | --- |
| `OptionTypeAliases` | `["colour", "size", "material", "pattern"]` | Attribute categories available when configuring product options. |
| `OptionUiAliases` | `["dropdown", "colour", "image", "checkbox", "radiobutton"]` | Storefront UI rendering modes for product options. |
| `ProductViewLocations` | `["~/Views/Products/"]` | Virtual path prefixes scanned for product Razor views (e.g. `ViewAlias = "Gallery"` resolves to `~/Views/Products/Gallery.cshtml`). |

## Authorization & RBAC Settings

Bound from `"Merchello:Authorization"` to [MerchelloAuthorizationOptions.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Authorization/Models/MerchelloAuthorizationOptions.cs). See [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md) for all 18 Umbraco User Group permissions and store-currency refund caps:

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnforcementMode` | `MerchelloAuthorizationEnforcementMode` | `"Enforce"` | Granular RBAC rollout mode: `"Enforce"` (denies unauthorized calls with `403`), `"AuditOnly"` (logs missing permissions/caps while allowing requests), or `"LegacySectionOnly"` (checks `Merchello.Section` only). |
| `AdministratorsBypassGranularPermissions` | `bool` | `true` | When `true`, Umbraco **Administrators** with `Merchello.Section` access implicitly hold all Merchello permissions and an unlimited refund cap. |

## Storefront Cookie Settings

Bound from `"Merchello:Cookies"` to [StorefrontCookieSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/StorefrontCookieSettings.cs). Configure this section for split-origin headless SPAs whose frontend runs on a different origin from Umbraco:

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `SameSite` | `SameSiteMode?` | `null` | Overrides `SameSite` across all storefront & checkout cookies (`MerchBasketId`, `Merchello.ShippingCountry`, `Merchello.ShippingRegion`, `Merchello.Currency`, `Merchello.ConfirmationToken`, `merchello_gad`) and aligns ASP.NET Core `SessionOptions.Cookie`. When `null`, uses Merchello defaults (`Lax`, or `Strict` for `ConfirmationToken`). Setting `"None"` automatically enforces `Secure = true`. |
| `Domain` | `string?` | `null` | Optional cookie domain (e.g. `".example.com"`) shared across subdomains. Applied identically when deleting cookies. |
| `Path` | `string` | `"/"` | Cookie path applied to storefront, checkout, and session cookies. |

## Checkout Infrastructure Settings

Bound from `"Merchello:Checkout"` to [CheckoutSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/CheckoutSettings.cs). Branding colors, fonts, logo layout, phone requirements, custom script/redirect URLs, and order terms are managed in **Merchello > Settings > Checkout**:

| Setting | Default | Description |
| --- | --- | --- |
| `SessionSlidingTimeoutMinutes` | `30` | Inactivity timeout in minutes (`0` disables sliding expiration). Merchello automatically aligns ASP.NET Core `SessionOptions.IdleTimeout` to be at least this duration. |
| `SessionAbsoluteTimeoutMinutes` | `240` | Hard session lifetime cap in minutes (`0` disables absolute cap). |
| `LogSessionExpirations` | `true` | Log warnings when checkout sessions expire. |
| `UnpaidInvoiceExpirationHours` | `24` | Hours after which unpaid, unconfirmed checkout ghost invoices (zero payments, no PO, unpublished notifications) are auto-cancelled and reserved stock released (`0` disables). |
| `UnpaidInvoiceExpirationIntervalMinutes` | `15` | Interval in minutes between `UnpaidInvoiceExpirationJob` cleanup sweeps. |
| `AnonymousBasketRetentionDays` | `30` | Days after which inactive anonymous baskets (`CustomerId == null`) with no active abandoned checkout link or unpaid invoice are purged by `BasketCleanupJob` (`0` disables). |
| `BasketCleanupIntervalHours` | `6` | Interval in hours between `BasketCleanupJob` sweeps. |

## Abandoned Checkout Infrastructure

Bound from `"Merchello:AbandonedCheckout"` to [AbandonedCheckoutSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/AbandonedCheckoutSettings.cs). Thresholds, recovery expiry, email delays, and max recovery emails are managed in **Merchello > Settings > Checkout**:

| Setting | Default | Description |
| --- | --- | --- |
| `RecoveryUrlBase` | `"/checkout/recover"` | Base URL path for recovery links. |

## Cache & Exchange Rates

| Section & Setting | Default | Description |
| --- | --- | --- |
| `Cache:DefaultTtlSeconds` | `300` | Default cache entry TTL in seconds (`CacheOptions`). |
| `ExchangeRates:CacheTtlMinutes` | `60` | Exchange rate cache TTL (`ExchangeRateOptions`). |
| `ExchangeRates:RefreshIntervalMinutes` | `60` | `ExchangeRateRefreshJob` polling interval. |

## Email Infrastructure Settings

Bound from `"Merchello:Email"` to [EmailSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/EmailSettings.cs). Default sender address/name and MJML email theme colors/font are managed in **Merchello > Settings > Email**:

| Setting | Default | Description |
| --- | --- | --- |
| `TemplateViewLocations` | `["/Views/Emails/{0}.cshtml", "/App_Plugins/Merchello/Views/Emails/{0}.cshtml"]` | Razor email template search paths (`{0}` = template name). Host views under `/Views/Emails/` automatically take precedence over built-in templates. |
| `MaxRetries` | `3` | Max retry attempts for failed deliveries. |
| `RetryDelaysSeconds` | `[60, 300, 900]` | Retry backoff delays in seconds (1m, 5m, 15m). |
| `DeliveryRetentionDays` | `30` | Days to retain delivery logs. |
| `MaxAttachmentSizeBytes` / `MaxTotalAttachmentSizeBytes` | `10485760` / `26214400` | Per-attachment (10 MB) and combined (25 MB) size caps. |
| `AttachmentStoragePath` | `"App_Data/Email_Attachments"` | Relative temp folder for queued attachments. |
| `AttachmentRetentionHours` | `72` | Hours before orphaned attachment files are purged. |

## Webhook Settings

Bound from `"Merchello:Webhooks"` to [WebhookSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Models/WebhookSettings.cs):

| Setting | Default | Description |
| --- | --- | --- |
| `MaxRetries` | `5` | Maximum delivery retry attempts. |
| `RetryDelaysSeconds` | `[60, 300, 900, 3600, 14400]` | Exponential backoff delays (1m to 4h). |
| `DeliveryIntervalSeconds` | `10` | `OutboundDeliveryJob` polling interval. |
| `DefaultTimeoutSeconds` | `30` | Default HTTP request timeout. |
| `MaxPayloadSizeBytes` | `1000000` | Max payload size (1 MB); oversized payloads are abandoned. |
| `DeliveryLogRetentionDays` | `30` | Days to retain delivery logs. |

## Fulfilment Settings

Bound from `"Merchello:Fulfilment"` to [FulfilmentSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/FulfilmentSettings.cs):

| Setting | Default | Description |
| --- | --- | --- |
| `PollingIntervalMinutes` | `15` | 3PL status polling interval (`FulfilmentPollingJob`). |
| `MaxRetryAttempts` | `5` | Max retries for failed 3PL submissions. |
| `RetryDelaysMinutes` | `[5, 15, 30, 60, 120]` | Backoff intervals between retries. |
| `SyncLogRetentionDays` / `WebhookLogRetentionDays` | `30` / `7` | Retention periods for sync and webhook logs. |
| `SupplierDirect:Enabled` | `true` | Enables registration of the built-in `"supplier-direct"` provider. |

## Product Feeds, Sync & Google Categories

| Section & Setting | Default | Description |
| --- | --- | --- |
| `ProductFeeds:AutoRefreshEnabled` | `true` | Enables scheduled Google Shopping & OpenAI feed rebuilds (`ProductFeedSettings`). |
| `ProductFeeds:RefreshIntervalHours` | `3` | Hours between feed rebuilds. |
| `ProductFeeds:ArtifactStoragePath` | `"App_Data/ProductFeeds"` | Local directory where generated feed artifacts (`xml`, `jsonl`, `json`, `csv`, `tsv`) are persisted atomically. |
| `ProductFeeds:GoogleAutoDiscountPublicKeyUrl` | `"https://www.gstatic.com/shopping/merchant/auto_discount/signing_key.json"` | Google ES256 public key URL for verifying auto-discount JWTs. |
| `ProductSync:WorkerIntervalSeconds` | `10` | Polling interval for queued CSV runs (`ProductSyncSettings`). |
| `ProductSync:StaleRunTimeoutMinutes` | `60` | Minutes after which a stuck running CSV import/export job is marked failed so the queue can recover. |
| `ProductSync:RunRetentionDays` / `ArtifactRetentionDays` | `90` / `30` | Retention for sync runs and stored CSV artifacts. |
| `ProductSync:MaxCsvBytes` / `MaxValidationIssuesReturned` | `15728640` (15 MB) / `1000` | CSV size limit and max validation issues returned. |
| `ProductSync:ImageDownloadTimeoutSeconds` / `MaxImageRedirects` / `MaxImageBytes` | `30` / `5` / `20971520` (20 MB) | Remote image import limits. |
| `ProductSync:ArtifactStoragePath` / `MediaImportRootFolderName` | `"App_Data/ProductSync"` / `"Products"` | Local CSV storage path and Umbraco Media folder name. |
| `GoogleShoppingCategories:CacheHours` | `24` | Taxonomy cache duration (`GoogleShoppingCategorySettings`). |
| `GoogleShoppingCategories:TaxonomyUrls` | `{}` | Map of ISO country code → Google taxonomy `.txt` URL (e.g. `"US"`, `"GB"`, `"AU"`). |

## Upsell Settings

Bound from `"Merchello:Upsells"` to [UpsellSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Models/UpsellSettings.cs):

| Setting | Default | Description |
| --- | --- | --- |
| `MaxSuggestionsPerLocation` | `3` | Max upsell suggestions per display location. |
| `CacheDurationSeconds` | `300` | Active rule cache duration. |
| `EventRetentionDays` | `90` | Days to retain upsell analytics events. |
| `EnablePostPurchase` | `true` | Enables post-purchase offers (requires a vaulted payment provider). |
| `PostPurchaseFulfillmentHoldMinutes` | `5` | Window in minutes before post-purchase redirects to confirmation. |

## Protocol Infrastructure Settings (UCP)

Bound from `"Merchello:Protocols"` to [ProtocolSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/ProtocolSettings.cs) and [UcpSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/UcpSettings.cs). Public Base URL, Allowed Agents, Webhook Timeout, and Capability/Extension toggles are managed in **Merchello > Settings > UCP** (see [Universal Commerce Protocol](../ucp/ucp-overview.md)):

| Setting | Default | Description |
| --- | --- | --- |
| `ManifestCacheDurationMinutes` | `60` | Discovery manifest cache duration. |
| `RequireHttps` / `MinimumTlsVersion` | `true` / `"1.3"` | Transport security requirements. |
| `Ucp:Version` | `"2026-08-25"` | UCP protocol version (`ProtocolVersions.CurrentUcpVersion`). |
| `Ucp:SigningKeyRotationDays` | `90` | ES256 signing key rotation cadence. |

## Built-In MCP Server Infrastructure (`Merchello:Mcp`)

Bound from `"Merchello:Mcp"` to [McpOptions.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Mcp/Models/McpOptions.cs). Merchant-facing MCP toggles (`Enabled`, `AllowWriteProposals`, `PublicBaseUrl`, `DailyToolCallQuota`, `DefaultRateLimitPerMinute`, `AllowedScopes`) are managed in **Merchello > Settings > AI & MCP** (see [Built-In MCP Server](../ai/mcp-server.md)):

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `AllowEnable` | `bool` | `true` | Deployment-level kill-switch. Set to `false` to keep `/merchello/mcp`, `/merchello/oauth/*`, and proposal execution disabled regardless of Backoffice toggles. |
| `ProposalTtlMinutes` | `int` | `15` | Lifetime in minutes for pending AI action proposals before expiry. |
| `AuthorizeRequestTtlMinutes` | `int` | `5` | Lifetime in minutes for pending OAuth 2.1 consent requests (`?mcpAuthorize=...`). |
| `AuthCodeTtlSeconds` | `int` | `60` | Lifetime in seconds for single-use OAuth 2.1 authorization codes. |
| `AccessTokenTtlMinutes` | `int` | `60` | OAuth 2.1 access token (`mch_mcp_*`) lifetime in minutes. |
| `RefreshTokenTtlDays` | `int` | `30` | OAuth 2.1 refresh token (`mch_rt_*`) lifetime in days (rotated on each use). |
| `MaxPayloadBytes` | `int` | `524288` | Maximum MCP JSON-RPC request payload size in bytes (512 KB). |
| `MaxImportCsvBytes` | `int` | `5242880` | Maximum CSV payload size staged via `stage_product_import` (5 MB). |
| `MaxExecutionsPerHour` | `int` | `20` | Maximum guarded AI proposals executed per store per hour. |
| `MaxAffectedRecordsPerDay` | `int` | `500` | Maximum aggregate affected records across executed AI proposals per store per day. |

## Next Steps

- [Headless & SPA Guide](./headless-spa-guide.md): running Merchello headless with Next.js, Nuxt, React, Vue, or Vite
- [Store Settings & Modes](../store-configuration/store-settings.md): all backoffice-managed merchant settings, defaults, and Simple vs Advanced Mode
- [Built-In MCP Server](../ai/mcp-server.md): OAuth 2.1 MCP setup, scopes, 10 write guardrails, and zero-secret provider handoff
- [Go-Live Checklist](./go-live-checklist.md): production security, payment, shipping, tax, and health check verification
- [Seed Data](./seed-data.md): local development sample data
- [Background Jobs](../background-jobs/background-jobs.md): schedule, clustered node guards, and tuning for all 20 hosted workers
