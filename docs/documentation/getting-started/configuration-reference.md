---
description: Complete Merchello appsettings.json configuration reference — starter recipes for Development, Production, and Headless SPA, backoffice override precedence, and all 14 settings sections.
---

# Configuration Reference

Merchello binds 14 `appsettings.json` configuration sections under `"Merchello"` in [MerchelloBuilderExtensions.Configuration.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Configuration.cs). See the [starter site appsettings.json](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/appsettings.json) for a full working file.

## Common Configuration Recipes

Start with the snippet that matches your environment and layer additional sections below only when you need to change a default.

=== "Development"

    ```json
    {
      "Merchello": {
        "InstallSeedData": true,
        "StoreCurrencyCode": "USD",
        "DefaultShippingCountry": "US",
        "DownloadTokenSecret": "dev-only-secret-change-in-production-min-32-chars"
      }
    }
    ```

=== "Production Store"

    ```json
    {
      "Merchello": {
        "InstallSeedData": false,
        "StoreCurrencyCode": "GBP",
        "DefaultShippingCountry": "GB",
        "DownloadTokenSecret": "",
        "Store": {
          "WebsiteUrl": "https://shop.example.com"
        },
        "Checkout": {
          "PrimaryColor": "#111827",
          "AccentColor": "#2563EB",
          "UnpaidInvoiceExpirationHours": 24
        }
      }
    }
    ```

    !!! tip "Keep secrets out of `appsettings.json`"
        Provide `Merchello__DownloadTokenSecret` via environment variables, Azure Key Vault, or User Secrets rather than committing secrets to source control.

=== "Headless SPA"

    ```json
    {
      "Merchello": {
        "EnableCheckout": false,
        "EnableProductRendering": false,
        "InstallSeedData": false,
        "StoreCurrencyCode": "USD",
        "DefaultShippingCountry": "US",
        "Store": {
          "WebsiteUrl": "https://shop.example.com"
        },
        "Cookies": {
          "SameSite": "None"
        }
      }
    }
    ```

    !!! tip "Full Headless Setup"
        Omit `"Cookies": { "SameSite": "None" }` when serving your SPA and `/api/merchello/*` behind a same-origin reverse proxy. See the [Headless & SPA Guide](./headless-spa-guide.md) for CORS, Umbraco Delivery API, and payment setup.

## Backoffice Store Settings Override Precedence

Many merchant-facing settings can be edited directly in the Umbraco backoffice (**Merchello > Settings**). At runtime, `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()` resolves database-persisted `MerchelloStore` values **on top of** `appsettings.json` (falling back to `appsettings.json` for fields not stored in the DB or left blank, such as `StoreCurrencyCode` and `DefaultShippingCountry` prior to saving).

!!! warning "Watch out for different `MerchelloStore` DB defaults"
    When `MerchelloStore` initializes its default row in the database, three storefront display defaults differ from the raw `MerchelloSettings` C# class defaults:

    | Setting | `appsettings.json` (`MerchelloSettings`) Default | Backoffice (`MerchelloStore`) Runtime Default |
    | --- | --- | --- |
    | `DisplayPricesIncTax` | `false` | **`true`** |
    | `ShowStockLevels` | `false` | **`true`** |
    | `LowStockThreshold` | `10` | **`5`** |
    | `InvoiceNumberPrefix` | `"INV-"` | `"INV-"` |

    If you want tax-exclusive prices (`false`), hidden stock counts (`false`), or a custom threshold, update them in the Setup Wizard or **Merchello > Settings** (not only in `appsettings.json`). See [Store Settings & Modes](../store-configuration/store-settings.md) for the full list of DB-overridable fields.

## Top-Level Settings

Bound from `"Merchello"` to [MerchelloSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/MerchelloSettings.cs):

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnableCheckout` | `bool` | `true` | Enables integrated checkout route hijacking (`/checkout/*`) and `/checkout/reset-password`. Set `false` for headless checkouts (`/api/merchello/checkout/*` stays active). |
| `EnableProductRendering` | `bool` | `true` | Enables virtual product routing via `ProductContentFinder`. Set `false` for headless installs. |
| `InstallSeedData` | `bool` | `false` | Exposes the **Install Sample Data** panel in the backoffice. Essential DataTypes always install. |
| `StoreCurrencyCode` | `string` | `"USD"` | ISO 4217 base currency code. All prices and baskets are stored in this currency (locked once orders exist). |
| `DefaultShippingCountry` | `string?` | `null` | ISO 3166-1 alpha-2 default shipping country (falls back to `"US"` when unset). |
| `DisplayPricesIncTax` | `bool` | `false` *(DB default: `true`)* | Displays storefront prices inclusive of tax; stored product prices remain net. Overridden by Backoffice Store Settings. |
| `ShowStockLevels` | `bool` | `false` *(DB default: `true`)* | Shows exact stock counts (`true`) or availability status only (`false`). Overridden by Backoffice Store Settings. |
| `InvoiceNumberPrefix` | `string` | `"INV-"` | Prefix for generated invoice numbers. Overridden by Backoffice Store Settings. |
| `DefaultRounding` | `MidpointRounding` | `AwayFromZero` | Monetary rounding (`AwayFromZero` for commerce; `ToEven` for banker's rounding). |
| `OrderGroupingStrategy` | `string?` | `null` | Custom strategy key (e.g. `"vendor-grouping"`) or fully qualified type name. `null` uses `"default-warehouse"`. |
| `ShippingAutoSelectStrategy` | `string` | `"cheapest"` | Auto-selection during checkout init: `"cheapest"`, `"fastest"`, or `"cheapest-then-fastest"`. |
| `LowStockThreshold` | `int` | `10` *(DB default: `5`)* | Stock at or below this value (`> 0`) is flagged as low stock. Overridden by Backoffice Store Settings. |
| `MaxProductOptions` | `int` | `5` | Maximum options per product (higher values cause exponential variant growth). |
| `MaxOptionValuesPerOption` | `int` | `20` | Maximum values per option. |
| `ProductDescriptionDataTypeKey` | `Guid?` | `null` | Umbraco DataType GUID for the product description TipTap editor; created automatically if `null`. |
| `DefaultMemberGroup` | `string` | `"MerchelloCustomer"` | Member group assigned to accounts created at checkout (auto-created if missing). |
| `DefaultMemberTypeAlias` | `string` | `"Member"` | Umbraco member type alias for checkout account creation. |
| `DownloadTokenSecret` | `string` | `""` | **Required for digital products:** HMAC-SHA256 secret for download tokens (min 32 chars; throws `InvalidOperationException` if unset when generating links). |
| `DefaultDownloadLinkExpiryDays` | `int` | `30` | Days until download links expire (`0` = never). Overridable per product. |
| `DefaultMaxDownloadsPerLink` | `int` | `0` | Max downloads per link (`0` = unlimited). Overridable per product. |

### Option Type and UI Aliases

| Setting | Default | Description |
| --- | --- | --- |
| `OptionTypeAliases` | `["colour", "size", "material", "pattern"]` | Attribute categories available when configuring product options. |
| `OptionUiAliases` | `["dropdown", "colour", "image", "checkbox", "radiobutton"]` | Storefront UI rendering modes for product options. |

### Product View Locations

| Setting | Default | Description |
| --- | --- | --- |
| `ProductViewLocations` | `["~/Views/Products/"]` | Virtual path prefixes scanned for product Razor views (e.g. `ViewAlias = "Gallery"` resolves to `~/Views/Products/Gallery.cshtml`). |

## Store Settings

Bound from `"Merchello:Store"` to [StoreSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/StoreSettings.cs). All fields default to `null` (editable in Backoffice Store Settings):

| Setting | Description |
| --- | --- |
| `Name` | Store/company name shown in checkout, emails, and invoices. |
| `Email` | Store contact email / default sender fallback. |
| `Phone` | Phone number shown in checkout and email footers. |
| `LogoUrl` | Store logo URL for checkout header and emails. |
| `WebsiteUrl` | Base URL for download and email links (falls back to current request host when unset). |
| `Address` | Physical address for invoices, statements, and email footers (supports `\n`). |
| `TermsUrl` / `PrivacyUrl` | URLs to terms and privacy policy pages. |

## Storefront Cookie Settings

Bound from `"Merchello:Cookies"` to [StorefrontCookieSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/StorefrontCookieSettings.cs). Configure this section for split-origin headless SPAs whose frontend runs on a different origin from Umbraco:

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `SameSite` | `SameSiteMode?` | `null` | Overrides `SameSite` across all storefront & checkout cookies (`MerchBasketId`, `Merchello.ShippingCountry`, `Merchello.ShippingRegion`, `Merchello.Currency`, `Merchello.ConfirmationToken`, `merchello_gad`) and aligns ASP.NET Core `SessionOptions.Cookie`. When `null`, uses Merchello defaults (`Lax`, or `Strict` for `ConfirmationToken`). Setting `"None"` automatically enforces `Secure = true`. |
| `Domain` | `string?` | `null` | Optional cookie domain (e.g. `".example.com"`) shared across subdomains. Applied identically when deleting cookies. |
| `Path` | `string` | `"/"` | Cookie path applied to storefront, checkout, and session cookies. |

## Checkout Settings

Bound from `"Merchello:Checkout"` to [CheckoutSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Models/CheckoutSettings.cs):

| Setting | Default | Description |
| --- | --- | --- |
| `HeaderBackgroundImageUrl` | `null` | Header banner image URL (1000x400px recommended). |
| `HeaderBackgroundColor` | `null` | Fallback header background color. |
| `LogoPosition` | `"Left"` | Header logo alignment (`LogoPosition`: `Left`, `Center`, `Right`). |
| `LogoMaxWidth` | `200` | Max logo width in pixels. |
| `PrimaryColor` / `AccentColor` | `"#000000"` / `"#0066FF"` | Brand button/link color and focus/highlight color. |
| `BackgroundColor` / `TextColor` / `ErrorColor` | `"#FFFFFF"` / `"#333333"` / `"#DC2626"` | Page background, body text, and validation error colors. |
| `HeadingFontFamily` / `BodyFontFamily` | `"system-ui"` / `"system-ui"` | Checkout heading and body typography. |
| `BillingPhoneRequired` (`RequirePhone`) | `true` | Require phone on billing address (`RequirePhone` is a legacy alias). |
| `ConfirmationRedirectUrl` | `null` | Optional post-order redirect URL (receives invoice ID and invoice number in query string). |
| `CustomScriptUrl` | `null` | Optional JS file loaded in checkout (can listen via `window.MerchelloCheckout.on(...)`). |
| `OrderTerms.ShowCheckbox` | `false` | Show agreement checkbox above the place-order button. |
| `OrderTerms.CheckboxText` | `null` | Label text; supports `{key:Label}` tokens opening side-pane modals. |
| `OrderTerms.CheckboxRequired` | `false` | Require checkbox to submit order. |
| `SessionSlidingTimeoutMinutes` | `30` | Inactivity timeout in minutes (`0` disables sliding expiration). |
| `SessionAbsoluteTimeoutMinutes` | `240` | Hard session lifetime cap in minutes (`0` disables absolute cap). |
| `LogSessionExpirations` | `true` | Log warnings when checkout sessions expire. |
| `UnpaidInvoiceExpirationHours` | `24` | Hours after which unpaid, unconfirmed checkout ghost invoices (zero payments, no PO, unpublished notifications) are auto-cancelled and reserved stock released (`0` disables). |
| `UnpaidInvoiceExpirationIntervalMinutes` | `15` | Interval in minutes between `UnpaidInvoiceExpirationJob` cleanup sweeps. |

## Abandoned Checkout Settings

Bound from `"Merchello:AbandonedCheckout"` (and legacy `"Merchello:Checkout:AbandonedCart"`) to [AbandonedCheckoutSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/AbandonedCheckoutSettings.cs):

| Setting | Default | Description |
| --- | --- | --- |
| `RecoveryUrlBase` | `"/checkout/recover"` | Base URL path for recovery links. |
| `AbandonmentThresholdHours` | `1.0` | Inactivity hours before marking abandoned. |
| `RecoveryExpiryDays` | `30` | Days until recovery tokens expire. |
| `CheckIntervalMinutes` | `15` | Detection job interval. |
| `FirstEmailDelayHours` / `ReminderEmailDelayHours` / `FinalEmailDelayHours` | `1` / `24` / `48` | Delays between abandonment and recovery emails. |
| `MaxRecoveryEmails` | `3` | Maximum recovery emails sent per abandoned checkout. |

## Invoice Reminder Settings

Bound from `"Merchello:Invoices:Reminders"` to [InvoiceReminderSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/InvoiceReminderSettings.cs):

| Setting | Default | Description |
| --- | --- | --- |
| `ReminderDaysBeforeDue` | `7` | Days before due date to send a payment reminder. |
| `OverdueReminderIntervalDays` | `7` | Days between overdue reminders. |
| `MaxOverdueReminders` | `3` | Maximum overdue reminders per invoice. |
| `CheckIntervalHours` | `24` | `InvoiceReminderJob` polling interval in hours. |

## Cache & Exchange Rates

| Section & Setting | Default | Description |
| --- | --- | --- |
| `Cache:DefaultTtlSeconds` | `300` | Default cache entry TTL in seconds (`CacheOptions`). |
| `ExchangeRates:CacheTtlMinutes` | `60` | Exchange rate cache TTL (`ExchangeRateOptions`). |
| `ExchangeRates:RefreshIntervalMinutes` | `60` | `ExchangeRateRefreshJob` polling interval. |

## Email Settings

Bound from `"Merchello:Email"` to [EmailSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/EmailSettings.cs):

| Setting | Default | Description |
| --- | --- | --- |
| `TemplateViewLocations` | `["/App_Plugins/Merchello/Views/Emails/{0}.cshtml", "/Views/Emails/{0}.cshtml"]` | Razor email template search paths (`{0}` = template name). |
| `DefaultFromAddress` / `DefaultFromName` | `null` / `null` | Fallback sender address/name (falls back to Umbraco SMTP when `null`). |
| `MaxRetries` | `3` | Max retry attempts for failed deliveries. |
| `RetryDelaysSeconds` | `[60, 300, 900]` | Retry backoff delays in seconds (1m, 5m, 15m). |
| `DeliveryRetentionDays` | `30` | Days to retain delivery logs. |
| `MaxAttachmentSizeBytes` / `MaxTotalAttachmentSizeBytes` | `10485760` / `26214400` | Per-attachment (10 MB) and combined (25 MB) size caps. |
| `AttachmentStoragePath` | `"App_Data/Email_Attachments"` | Relative temp folder for queued attachments. |
| `AttachmentRetentionHours` | `72` | Hours before orphaned attachment files are purged. |
| `Theme:PrimaryColor` / `TextColor` / `SecondaryTextColor` | `"#007bff"` / `"#333333"` / `"#666666"` | MJML email theme colors (`EmailThemeSettings`). |
| `Theme:BackgroundColor` / `ContentBackgroundColor` | `"#f4f4f4"` / `"#ffffff"` | MJML outer and content panel background colors. |
| `Theme:FontFamily` | `"'Helvetica Neue', Helvetica, Arial, sans-serif"` | MJML email font stack. |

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
| `ProductFeeds:AutoRefreshEnabled` | `true` | Enables scheduled XML feed rebuilds (`ProductFeedSettings`). |
| `ProductFeeds:RefreshIntervalHours` | `3` | Hours between feed rebuilds. |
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

## Protocol Settings (UCP)

Bound from `"Merchello:Protocols"` to [ProtocolSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/ProtocolSettings.cs) and [UcpSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/UcpSettings.cs). See [Universal Commerce Protocol](../ucp/ucp-overview.md) for details.

| Setting | Default | Description |
| --- | --- | --- |
| `PublicBaseUrl` | `null` | Absolute base URL for protocol endpoints (falls back to `Store:WebsiteUrl`). |
| `ManifestCacheDurationMinutes` | `60` | Discovery manifest cache duration. |
| `RequireHttps` / `MinimumTlsVersion` | `true` / `"1.3"` | Transport security requirements. |
| `Ucp:Version` | `"2026-08-25"` | UCP protocol version (`ProtocolVersions.CurrentUcpVersion`). |
| `Ucp:AllowedAgents` | `["*"]` | Allowed agent profile URIs (`"*"` = all). |
| `Ucp:SigningKeyRotationDays` / `WebhookTimeoutSeconds` | `90` / `30` | ES256 key rotation cadence and agent webhook timeout. |
| `Ucp:Capabilities` | `Checkout: true`, `Order: true`, `IdentityLinking`/`Cart`/`CatalogSearch`/`CatalogLookup`: `false` | Enabled UCP capabilities. |
| `Ucp:Extensions` | `Discount: true`, `Fulfillment: true`, `BuyerConsent`/`Ap2Mandates`: `false` | Enabled UCP extensions. |

## Next Steps

- [Headless & SPA Guide](./headless-spa-guide.md) — running Merchello headless with Next.js, Nuxt, React, Vue, or Vite
- [Go-Live Checklist](./go-live-checklist.md) — production security, payment, shipping, tax, and health check verification
- [Store Settings & Modes](../store-configuration/store-settings.md) — backoffice-persisted settings and Simple vs Advanced Mode
- [Seed Data](./seed-data.md) — local development sample data
- [Background Jobs](../background-jobs/background-jobs.md) — schedule and tuning for all 16 hosted workers
