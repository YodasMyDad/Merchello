---
description: Authoritative Merchello appsettings.json infrastructure configuration reference, starter recipes, and separation from Backoffice Store Settings.
---

# Configuration Reference

Merchello uses a **single-owner configuration model** so every setting lives in **one** place:

| Layer | Where Configured | What Belongs Here |
| --- | --- | --- |
| **Store & Merchant Settings** | **Backoffice (`Merchello → Store Settings` & Setup Wizard)** (`MerchelloStore`) | Store identity, base currency, default shipping country, `DisplayPricesIncTax`, `PricesIncludeTax`, `ShippingPricesIncludeTax`, `EnableCrossBorderDynamicVat`, `ShowStockLevels`, `LowStockThreshold`, `InvoiceNumberPrefix`, `InvoiceNumberTemplate`, `OrderRoundingMode`, `DiscountSelectionMode`, `TaxCalculationSource`, `MeasurementSystem`, `FreezeBasketPrices` / `PriceFreezeDurationMinutes`, Store Mode (`Simple`/`Advanced`), policies & legal (`Policies & Legal`), checkout branding/terms & field toggles (`GuestCheckoutPolicy`, `RequireMarketingDoubleOptIn`, `CompanyFieldMode`, address-two/order-notes/delivery-instructions/gift-options/gift-card visibility under `Checkout → Appearance` and `Checkout → Flow & Recovery`), Returns & RMA + Return Reasons (`Returns & RMA`), Product Reviews (`Product Reviews`), Back-in-Stock Waitlist (`Store & Currency`), Custom Order Statuses (`Order Statuses`), Document Templates (`Document Templates`), email sender & theme (`Email Branding & Theme`), abandoned checkout & invoice reminder schedules, UCP store toggles (`Universal Commerce (UCP)`), MCP store toggles/quotas (`AI & MCP`), while **Config Sync** lives under **Developer → Config Sync**. |
| **Infrastructure & Deployment** | **`appsettings.json` / Environment Variables / Key Vault** (`"Merchello"`) | Headless routing toggles (`EnableCheckout`, `EnableProductRendering`), `InstallSeedData`, secrets (`DownloadTokenSecret`, `OrderStatusTokenSecret`), rounding/strategy overrides, view locations, session/expiration timeouts, RBAC rollout mode, compliance audit trail, reverse-proxy forwarded headers (`ReverseProxy`), storefront cookies, cache/worker/DataSync tuning, protocol TLS/base URL/agent allowlists, MCP host kill-switch/caps, and optional companion package options (`Automate`, `uSync`, plus `Merchello.Search` in code). |

!!! tip "Zero `appsettings.json` required to start"
    Fresh installs work with no `"Merchello"` section at all. Before Backoffice settings are saved for the first time, Merchello bootstraps initial values from matching legacy `appsettings.json` keys; afterward, Backoffice is authoritative and startup diagnostics + **Store Configuration & Go-Live Readiness** health check warn on lingering merchant keys.

## Common `appsettings.json` Recipes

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
        "Checkout": { "UnpaidInvoiceExpirationHours": 24 }
      }
    }
    ```

    Supply `Merchello__DownloadTokenSecret` via environment variables, Key Vault, or User Secrets rather than committing secrets.

=== "Headless SPA"

    ```json
    {
      "Merchello": {
        "EnableCheckout": false,
        "EnableProductRendering": false,
        "InstallSeedData": false,
        "Cookies": { "SameSite": "None" }
      }
    }
    ```

    Omit `"Cookies": { "SameSite": "None" }` behind a same-origin reverse proxy. Set **Website URL** in **Store Settings → General & Policies → Store & Currency** and see [Headless & SPA Guide](./headless-spa-guide.md).

## Top-Level Infrastructure (`Merchello`)

Bound to [MerchelloSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/MerchelloSettings.cs) in [MerchelloBuilderExtensions.Configuration.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Configuration.cs). Configuring any array setting replaces C# defaults cleanly rather than appending.

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnableCheckout` | `bool` | `true` | Enables `/checkout/*` and `/checkout/reset-password` route hijacking (`/api/merchello/checkout/*` stays active when `false`). |
| `EnableProductRendering` | `bool` | `true` | Enables virtual product routing via `ProductContentFinder`. |
| `InstallSeedData` | `bool` | `false` | Exposes **Install Sample Data** in backoffice (dev only; essential DataTypes always install). |
| `DefaultRounding` | `MidpointRounding` | `AwayFromZero` | Monetary rounding (`AwayFromZero` vs `ToEven`). |
| `OrderGroupingStrategy` | `string?` | `null` | Custom strategy key (e.g. `"vendor-grouping"`) or type name; `null` uses `"default-warehouse"`. |
| `ShippingAutoSelectStrategy` | `string` | `"cheapest"` | Auto-select on checkout init: `"cheapest"`, `"fastest"`, or `"cheapest-then-fastest"`. |
| `CarrierQuoteTimeoutSeconds` | `int` | `10` | How long checkout waits for one live-rate carrier, or for its delivery date check (1 to 30 seconds). A carrier that does not answer in time is left out, and the other options are shown. |
| `MaxProductOptions` / `MaxOptionValuesPerOption` | `int` | `5` / `20` | Option and option-value caps per product. |
| `ProductDescriptionDataTypeKey` | `Guid?` | `null` | TipTap DataType GUID for product descriptions (auto-created when `null`). |
| `DefaultMemberGroup` / `DefaultMemberTypeAlias` | `string` | `"MerchelloCustomer"` / `"Member"` | Member group (auto-created if missing) and type alias for checkout account creation. |
| `DownloadTokenSecret` | `string` | `""` | **Required for digital products:** HMAC-SHA256 secret (min 32 chars; fails closed if unset/short). |
| `OrderStatusTokenSecret` | `string` | `""` | Optional HMAC secret (min 32 chars if set) for signing persistent guest order status URLs (`/checkout/order-status/{token}`). When omitted, Merchello auto-generates and persists a store-scoped signing key in the database so links survive restarts and clusters. |
| `DefaultDownloadLinkExpiryDays` / `DefaultMaxDownloadsPerLink` | `int` | `30` / `0` | Default download link expiry (`0` = never) and download cap (`0` = unlimited). |
| `OptionTypeAliases` | `string[]` | `["colour","size","material","pattern"]` | Attribute categories for product options. |
| `OptionUiAliases` | `string[]` | `["dropdown","colour","image","checkbox","radiobutton"]` | Storefront UI rendering modes for product options. |
| `ProductViewLocations` | `string[]` | `["~/Views/Products/"]` | Search paths for product Razor views (`ViewAlias = "Gallery"` → `~/Views/Products/Gallery.cshtml`). |

## Authorization, Audit Trail, Reverse Proxy & Storefront Cookies

### `Merchello:Authorization` (`MerchelloAuthorizationOptions`)

| Setting | Default | Description |
| --- | --- | --- |
| `EnforcementMode` | `"Enforce"` | `"Enforce"` (`403`), `"AuditOnly"` (logs warnings, allows), or `"LegacySectionOnly"` (`Merchello.Section` only; note M2M API keys always enforce their granted scopes). See [Permissions & Roles](../store-configuration/permissions-and-rbac.md). |
| `AdministratorsBypassGranularPermissions` | `true` | Grants Umbraco **Administrators** with `Merchello.Section` all 22 verbs and unlimited refund cap. |

### `Merchello:AuditTrail` (`AuditTrailOptions`)

| Setting | Default | Description |
| --- | --- | --- |
| `Enabled` | `true` | Enables automatic domain-wide [Compliance Audit Trail](../store-configuration/audit-trail.md) recording. |
| `RetentionDays` | `2555` | Days (~7 years for SOX/tax retention) before `AuditTrailCleanupJob` purges old rows (`<= 0` disables automatic purging). |
| `IncludeIpAddress` / `IncludeUserAgent` | `true` / `true` | Controls recording request IP address and User-Agent metadata on newly created audit entries. |
| `SensitiveFields` | 17 defaults (`["Password", "CardNumber", "CVV", "SecurityCode", "Secret", "ApiKey", "KeyHash", "KeySalt", "PinHash", "PrivateKey", "AccessToken", "RefreshToken", "Token", "Nonce", "AuthHeader", "ConnectionString", "Credential"]`) | Case-insensitive field names whose old/new values are replaced with `"[REDACTED]"` before saving (replaces defaults cleanly when configured). |
| `ExcludedActions` / `ExcludedEntityTypes` | `[]` / `[]` | Optional `AuditAction` values or case-insensitive entity types to exclude from automatic logging. |

### `Merchello:ReverseProxy` (`ReverseProxySettings`)

Opt-in ASP.NET Core forwarded-header middleware so rate limiting, audit logging, and store resolution observe real client IPs behind Nginx, Cloudflare, Azure Front Door, or container ingress without trusting spoofed headers from untrusted callers:

| Setting | Default | Description |
| --- | --- | --- |
| `Enabled` | `false` | When `true`, registers `UseForwardedHeaders()` in `PreRouting` ahead of Merchello rate limiting and store resolution. |
| `ForwardLimit` | `1` | Maximum number of proxy hops to process from `X-Forwarded-For` (`int?`). |
| `KnownProxies` / `KnownNetworks` | `[]` / `[]` | Explicit trusted reverse-proxy IP addresses (e.g. `"127.0.0.1"`, `"10.0.0.5"`) and CIDR networks (e.g. `"10.0.0.0/8"`, `"172.16.0.0/12"`). |
| `ClearDefaultKnownProxies` | `false` | Clears ASP.NET Core's default loopback-only `KnownProxies` and `KnownIPNetworks` before adding configured entries. Only set `true` when trusted proxy IPs/networks are explicitly enumerated or ingress prevents bypass. |
| `ForwardHost` | `false` | Forwards `X-Forwarded-Host` alongside `X-Forwarded-For` and `X-Forwarded-Proto`. |

### `Merchello:Cookies` (`StorefrontCookieSettings`)

| Setting | Default | Description |
| --- | --- | --- |
| `SameSite` | `null` | Overrides `SameSite` across `MerchBasketId`, `MerchOwnBasketId`, `Merchello.SetAsideBaskets`, `MerchAgentCheckout`, `Merchello.ShippingCountry`, `Merchello.ShippingRegion`, `Merchello.Currency`, `Merchello.ConfirmationToken`, `merchello_gad`, and ASP.NET Core session cookie (`"None"` enforces `Secure = true`). |
| `Domain` / `Path` | `null` / `"/"` | Optional shared subdomain cookie domain (e.g. `".example.com"`) and path. |

## Checkout, Abandoned Cart, Cache & Exchange Rates

| Section & Setting | Default | Description |
| --- | --- | --- |
| `Checkout:SessionSlidingTimeoutMinutes` / `SessionAbsoluteTimeoutMinutes` | `30` / `240` | Sliding inactivity cap (aligns `SessionOptions.IdleTimeout`) and hard session cap (`0` disables). |
| `Checkout:LogSessionExpirations` | `true` | Logs warnings on session expiration. |
| `Checkout:UnpaidInvoiceExpirationHours` / `UnpaidInvoiceExpirationIntervalMinutes` | `24` / `15` | Auto-cancels unconfirmed unpaid checkout ghost invoices and releases stock (`0` disables) / sweep interval. |
| `Checkout:AnonymousBasketRetentionDays` / `BasketCleanupIntervalHours` | `30` / `6` | Purges stale guest baskets without active checkouts/unpaid invoices (`0` disables) / sweep interval. |
| `AbandonedCheckout:RecoveryUrlBase` | `"/checkout/recover"` | Base URL path for cart recovery links (timings live in Backoffice **Store Settings → Checkout → Flow & Recovery**). |
| `Cache:DefaultTtlSeconds` | `300` | Default `ICacheService` TTL (`CacheOptions`). |
| `ExchangeRates:CacheTtlMinutes` / `RefreshIntervalMinutes` | `60` / `60` | FX cache TTL and `ExchangeRateRefreshJob` polling interval (`ExchangeRateOptions`). |

## Email, Webhooks, Fulfilment & Upsells

| Section & Setting | Default | Description |
| --- | --- | --- |
| `Email:TemplateViewLocations` | `["/Views/Emails/{0}.cshtml","/App_Plugins/Merchello/Views/Emails/{0}.cshtml"]` | Razor email template search paths (host `/Views/Emails/` takes precedence). |
| `Email:MaxRetries` / `RetryDelaysSeconds` | `3` / `[60, 300, 900]` | Delivery retry count and backoff delays. |
| `Email:DeliveryRetentionDays` / `AttachmentRetentionHours` | `30` / `72` | Delivery log retention and temp attachment cleanup age. |
| `Email:MaxAttachmentSizeBytes` / `MaxTotalAttachmentSizeBytes` | `10485760` (10 MB) / `26214400` (25 MB) | Per-attachment and combined size caps. |
| `Email:AttachmentStoragePath` | `"App_Data/Email_Attachments"` | Relative temp storage folder for queued attachments. |
| `Webhooks:MaxRetries` / `RetryDelaysSeconds` | `5` / `[60, 300, 900, 3600, 14400]` | Outbound retry count and exponential backoff. |
| `Webhooks:DeliveryIntervalSeconds` / `DefaultTimeoutSeconds` | `10` / `30` | `OutboundDeliveryJob` interval and HTTP timeout. |
| `Webhooks:MaxPayloadSizeBytes` / `DeliveryLogRetentionDays` / `CircuitBreakerFailureThreshold` | `1000000` (1 MB) / `30` / `10` | Max payload size (oversized abandoned), log retention, and consecutive failures before auto-disabling a dead subscription (`<= 0` disables). |
| `Fulfilment:PollingIntervalMinutes` / `MaxRetryAttempts` | `15` / `5` | 3PL status polling interval and max submission retries. |
| `Fulfilment:RetryDelaysMinutes` | `[5, 15, 30, 60, 120]` | Backoff intervals between 3PL retries. |
| `Fulfilment:SyncLogRetentionDays` / `WebhookLogRetentionDays` | `30` / `7` | Fulfilment sync and webhook log retention. |
| `Fulfilment:SupplierDirect:Enabled` | `true` | Enables built-in `"supplier-direct"` provider registration. |
| `Upsells:MaxSuggestionsPerLocation` / `CacheDurationSeconds` | `3` / `300` | Max upsells per location and active rule cache TTL. |
| `Upsells:EventRetentionDays` | `90` | Retention for `UpsellEvent` analytics rows. |
| `Upsells:EnablePostPurchase` / `PostPurchaseFulfillmentHoldMinutes` | `true` / `5` | Post-purchase offers toggle and fulfilment hold window. |

## Product Feeds, ProductSync, DataSync & Google Categories

| Section & Setting | Default | Description |
| --- | --- | --- |
| `ProductFeeds:AutoRefreshEnabled` / `RefreshIntervalHours` | `true` / `3` | Scheduled Google Shopping & OpenAI feed rebuilds (`ProductFeedSettings`). |
| `ProductFeeds:ArtifactStoragePath` | `"App_Data/ProductFeeds"` | Atomic feed artifact directory (`xml`, `jsonl`, `json`, `csv`, `tsv`). |
| `ProductFeeds:GoogleAutoDiscountPublicKeyUrl` | `"https://www.gstatic.com/shopping/merchant/auto_discount/signing_key.json"` | Google ES256 public key URL for PV2 auto-discount JWTs. |
| `ProductSync:WorkerIntervalSeconds` / `StaleRunTimeoutMinutes` | `10` / `10` | Legacy Shopify CSV worker interval, and minutes without a sign of life after which a running import or export counts as interrupted (minimum `5`), as for `DataSync` (`ProductSyncSettings`). |
| `ProductSync:RunRetentionDays` / `ArtifactRetentionDays` | `90` / `30` | Legacy sync run and CSV artifact retention. |
| `ProductSync:MaxCsvBytes` / `MaxValidationIssuesReturned` | `15728640` (15 MB) / `1000` | Legacy CSV byte cap and max returned validation issues. |
| `ProductSync:ImageDownloadTimeoutSeconds` / `MaxImageRedirects` / `MaxImageBytes` | `30` / `5` / `20971520` (20 MB) | Legacy remote image import limits. |
| `ProductSync:ArtifactStoragePath` / `MediaImportRootFolderName` | `"App_Data/ProductSync"` / `"Products"` | Legacy CSV artifact path and Umbraco Media folder. |
| `DataSync:WorkerIntervalSeconds` / `StaleRunTimeoutMinutes` | `10` / `10` | Universal `DataSyncSettings` worker fallback interval, and minutes without a sign of life after which a running import or export counts as interrupted (minimum `5`). A running one reports every 15 seconds, so this does not limit how long it may take. |
| `DataSync:SessionRetentionHours` / `RunRetentionDays` / `ArtifactRetentionDays` | `48` / `90` / `30` | Hours to keep sessions and uploaded files, days to keep the run history, and days to keep export, error report and redirect files. |
| `DataSync:MaxCsvBytes` / `MaxValidationIssuesReturned` | `52428800` (50 MB) / `2000` | DataSync CSV byte cap and max validation issues returned. |
| `DataSync:ImageDownloadTimeoutSeconds` / `MaxImageRedirects` / `MaxImageBytes` | `30` / `5` / `20971520` (20 MB) | DataSync remote image download limits. |
| `DataSync:ArtifactStoragePath` / `MediaImportRootFolderName` | `"App_Data/DataSync"` / `"Products"` | DataSync artifact directory and Umbraco Media root folder. |
| `DataSync:ShopifyApiVersion` | `"2025-10"` | Target Shopify Admin API version for `ShopifyAdminApiSourceAdapter`. |
| `GoogleShoppingCategories:CacheHours` / `TaxonomyUrls` | `24` / `{}` | Taxonomy cache TTL and ISO country → `.txt` URL map (`GoogleShoppingCategorySettings`). An address must answer within 15 seconds and without a redirect. |

## Protocols (UCP) & Built-In MCP Server

| Section & Setting | Default | Description |
| --- | --- | --- |
| `Protocols:ManifestCacheDurationMinutes` | `60` | UCP discovery manifest cache TTL (`ProtocolSettings`). |
| `Protocols:PublicBaseUrl` | `null` | Public base URL for absolute protocol endpoint and link generation (falls back to `Store.WebsiteUrl` when unset). |
| `Protocols:RequireHttps` / `MinimumTlsVersion` | `true` / `"1.3"` | Transport security enforcement. |
| `Protocols:Ucp:Version` / `SigningKeyRotationDays` | `"2026-08-25"` / `90` | UCP protocol version and ES256 key rotation cadence (`0` disables). |
| `Protocols:Ucp:AllowedAgents` | `["*"]` | Allowed UCP agent profile URIs (`"*"` allows all). Configuring an explicit empty array (`[]`) acts as **deny-all** rather than falling back to `["*"]`. |
| `Protocols:Ucp:WebhookTimeoutSeconds` | `30` | Outbound UCP webhook delivery timeout in seconds. |
| `Mcp:AllowEnable` | `true` | Host kill-switch (`McpOptions`): `false` disables `/merchello/mcp`, `/merchello/oauth/*`, and proposal execution regardless of Backoffice toggles. |
| `Mcp:AllowCopilotWriteProposals` | `false` | Opt-in host gate required for `Merchello.AI` Copilot tools to stage write proposals (`StageStoreSetup`, `StageProviderHandoff`, `StageProductImport`) even when MCP is disabled. |
| `Mcp:ProposalTtlMinutes` / `AuthorizeRequestTtlMinutes` / `AuthCodeTtlSeconds` | `15` / `5` / `60` | Lifetimes for pending proposals, OAuth consent requests, and PKCE codes. |
| `Mcp:AccessTokenTtlMinutes` / `RefreshTokenTtlDays` | `60` / `30` | OAuth `mch_mcp_*` access and rotating `mch_rt_*` refresh token lifetimes. |
| `Mcp:MaxPayloadBytes` / `MaxImportCsvBytes` | `524288` (512 KB) / `5242880` (5 MB) | JSON-RPC request and `stage_product_import` CSV size caps. |
| `Mcp:MaxExecutionsPerHour` / `MaxAffectedRecordsPerDay` | `20` / `500` | Per-store guarded AI proposal velocity limits. |

## Optional Companion Package Sections

| Section & Setting | Default | Description |
| --- | --- | --- |
| `Merchello:Automate:Enabled` | `true` | Bridges Merchello notifications into Umbraco Automate triggers (`MerchelloAutomateOptions`). |
| `Merchello:Automate:AllowFinancialMutations` | `false` | Host safety switch required to enable automated `capturePayment`, `voidAuthorization`, and `processRefund` actions. |
| `Merchello:Automate:MaxSearchResults` | `50` | Max items returned by search/list actions (clamped `1`–`100`). |
| `Merchello:uSync:Enabled` | `true` | Includes Merchello's store configuration in uSync's export, report and import (`MerchelloUSyncOptions`). |
| `Merchello:uSync:ImportAtStartup` | `false` | When `true`, uSync's own `ImportAtStartup` also imports Merchello's files. They then overwrite changes made in the Backoffice at every start. See [Config Sync](../extending/config-sync-and-devops.md). |
| `Merchello:uSync:FolderPath` | `"uSync/v17/Merchello"` (`2.x`) / `"uSync/v18/Merchello"` (`3.x`) / `"uSync/v19/Merchello"` (`4.x`) | Relative folder under content root for exported Merchello config files. |
| `Umbraco.Community.Merchello.Search` (`MerchelloSearchOptions` via `builder.AddMerchelloSearch(...)`) | `IndexAlias = "Merchello_Products"`, `AutoRegisterContentIndex = true` | Auto-registered via `MerchelloSearchComposer`; customize in `Program.cs` with `builder.AddMerchelloSearch(o => { ... })`. `IndexAlias` can also be overridden per deployment under **Merchello → Configuration → Providers → Search**. |

## Next Steps

- [Headless & SPA Guide](./headless-spa-guide.md) | [Store Settings & Modes](../store-configuration/store-settings.md)
- [Built-In MCP Server](../ai/mcp-server.md) | [Go-Live Checklist](./go-live-checklist.md) | [Seed Data](./seed-data.md)
- [Background Jobs](../background-jobs/background-jobs.md): schedules, clustered guards, and tuning for all 32 hosted workers
