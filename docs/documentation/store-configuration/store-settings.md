---
description: Configure Merchello store identity, currency lock, gross/net tax display, policies, branding, native Umbraco Store Settings subtree (6 child workspaces), Simple Mode vs Advanced Mode, and the first-run Setup Wizard.
---

# Store Settings & Modes

All merchant-facing store settings live in **Merchello → Configuration → Store Settings** (persisted in `MerchelloStore` and read via `IMerchelloStoreSettingsService`). Infrastructure and deployment settings (headless flags, `InstallSeedData`, `DownloadTokenSecret`, cache/worker tuning) stay in [`appsettings.json`](../getting-started/configuration-reference.md).

!!! info "Multi-Store Scope: Store Settings Always Edits the Active Store"
    Under **Configuration**, **Stores** manages your storefront directory (creating stores, domains/roots, catalog & warehouse restrictions, staff access, and provider overrides), while **Store Settings** always configures the **single store currently selected** in the sidebar **Active Store** switcher (shown in the workspace headline and Save button, with an inline quick-switcher). If **All Stores** is selected in the sidebar, Store Settings prompts you to choose a specific store first so you never overwrite the wrong store. System-wide **Search** providers live separately under **Merchello → Configuration → Providers → Search**, and **Config Sync** lives under **Merchello → Configuration → Developer → Config Sync**. See [Multi-Store Overview & Backoffice Setup](../global-commerce/multi-store.md).

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Store Settings and Mode Switcher](../assets/screenshots/backoffice-store-settings.png){ loading=lazy }

<figcaption><strong>Store Configuration:</strong> Switch between Simple Mode and Advanced Mode, lock base currency, set default shipping country, and navigate all 6 dedicated Store Settings workspaces from the Overview Hub or sidebar subtree.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/overview</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Overview Dashboard and Setup Wizard](../assets/screenshots/backoffice-overview.png){ loading=lazy }

<figcaption><strong>Overview &amp; Setup Wizard:</strong> Guided Getting Started checklist, Setup Wizard launcher, and live monthly store KPIs.</figcaption>
</figure>
</div>

## Backoffice Settings Subtree (6 Workspaces) & Defaults

Every merchant setting shares a **single canonical default** across DB, backoffice UI, and runtime services. Clicking **Store Settings** opens an **Overview Hub** with live status summaries, while expanding **Store Settings ▸** in the sidebar reveals **6 dedicated child workspaces** (at most 2 native Umbraco tabs each; `src/Merchello/Client/src/settings/types/settings-area.types.ts`):

1. **General & Policies:** `Store & Currency` | `Policies & Legal`
2. **Orders & Documents:** `Order Statuses` *(instant-save)* | `Document Templates` *(instant-save)*
3. **Checkout:** `Appearance` *(Branding & Live Preview)* | `Flow & Recovery` *(Checkout Fields, Terms & Abandoned Cart)*
4. **Returns & Reviews:** `Returns & RMA` | `Product Reviews`
5. **Email Branding:** *(single view — Sender Defaults, Logo, Footer, Social Links & MJML Theme)*
6. **Integrations:** `Universal Commerce (UCP)` | `AI & MCP`

!!! note "Search Providers and Config Sync have dedicated homes"
    **Search** (`DatabaseSearchProvider` / `LuceneSearchProvider` / `UmbracoSearchProvider`) is system-wide and lives under **Merchello → Configuration → Providers → Search**, while **Config Sync** lives under **Merchello → Configuration → Developer → Config Sync** (legacy `?tab=search` and `?tab=config-sync` bookmarks redirect automatically). See [Headless Catalog & Search](../products/product-search.md) and [Config Sync, uSync & Deploy](../extending/config-sync-and-devops.md).

### 1. General & Policies — Store & Currency

| Setting | Default | Controls |
| --- | --- | --- |
| `StoreMode` | `Simple` | `Simple` (single-location) vs `Advanced` (multi-warehouse/3PL). |
| `StoreCurrencyCode` | `"USD"` | ISO 4217 base currency for stored prices and baskets. Locked once the first invoice exists. |
| `DefaultShippingCountry` | `null` (`"US"` fallback) | Default destination country before customer selection. |
| `InvoiceNumberPrefix` / `InvoiceNumberTemplate` | `"INV-"` / `null` | Prefix or customizable format template (e.g. `INV-{Year}-{Month}-{Seq:D4}`; also `{Prefix}`, `{Day}`, `{StoreKey}`) for generated invoice numbers. |
| `Name`, `Email`, `Phone`, `Logo`, `Address` | Empty / `null` | Store identity for checkout, emails, PDFs, and statements. |
| `TaxRegistrationNumber` / `DocumentFooterNotes` | `null` | Optional VAT / GST / tax registration number (max 100 chars) and multi-line footer notes (max 1000 chars) printed on PDF invoices, packing slips, pick lists, and draft order quotes. |
| `WebsiteUrl` | `null` | Canonical storefront URL for emails, download links, and UCP manifests (falls back to active HTTP host when blank). |
| `MeasurementSystem` | `Metric` (`0`) | Store weight/dimension display units: `Metric` (`0`, kg/cm) or `Imperial` (`10`, lb/in). |
| `OrderRoundingMode` | `Default` (`0`) | Controls currency rounding granularity during calculation: `Default` (`0`), `Unit` (`10`), `Line` (`20`), or `Total` (`30`). |
| `TaxCalculationSource` | `Destination` (`0`) | Resolves tax jurisdiction from `Destination` (`0`, shipping/billing address) or `Origin` (`10`, store/warehouse origin). |
| `DisplayPricesIncTax` | `false` | Displays storefront prices including applicable tax. Setup Wizard configures regional defaults (e.g. `true` for UK/EU/AU/NZ, `false` for US/CA). |
| `PricesIncludeTax` / `ShippingPricesIncludeTax` | `false` | Catalog/shipping pricing mode: stored DB prices are **net** by default, or **tax-inclusive (gross)** when `PricesIncludeTax = true` (VAT backed out at calculation with a live Gross/Net calculator preview). |
| `EnableCrossBorderDynamicVat` / `HomeTaxCountryCode` | `false` / `null` | For gross catalogs selling across VAT borders: strips embedded home-country VAT (using `HomeTaxCountryCode` or `DefaultShippingCountry`) and re-applies the destination country's VAT rate (EU OSS/IOSS). |
| `FreezeBasketPrices` / `PriceFreezeDurationMinutes` | `false` / `1440` | Locks item unit prices (`FrozenUnitPrice` / `PriceFrozenAtUtc`) in a shopper's basket for the configured duration (`1440` min = 24 hours; `<= 0` freezes indefinitely while frozen) via `IPriceFreezerService` so catalog edits or flash-sale changes don't surprise shoppers mid-checkout. |
| `ShowStockLevels` | `false` | Shows exact stock counts (`true`) or availability status only (`false`). When it is off, the count is not in the API or in messages to shoppers either. |
| `LowStockThreshold` | `5` | Flags tracked stock `<= threshold` (and `> 0`) as Low Stock when no per-warehouse `ReorderPoint` is set. |
| **Back-in-Stock Waitlist** (`MerchelloStoreBackInStockSettings`) | `Enabled: true`, `MinimumAvailableStock: 1`, `NotificationBatchSize: 100`, `MaxNotificationsPerRun: 500`, `ExpireAfterDays: 90` | Controls "Notify Me" waitlist sign-ups, minimum restock threshold, per-product and per-run email batch caps, and automatic expiry (`0` = never expire). |
| **Invoice Reminders** | `7d` before due, `7d` interval, `3` max, `24h` check | Automated payment reminder schedule for unpaid invoices with due dates. |

!!! note "Headless Catalog API Key Enforcement (`HeadlessCatalogRequireApiKey`)"
    `MerchelloStore.HeadlessCatalogRequireApiKey` (`false` by default) is persisted per store on `MerchelloStore` and managed via Config Sync (`uSync` / `Deploy` / JSON Config Sync) or the Settings API (there is no Store Settings UI toggle). When `true`, requests to `/api/merchello/storefront/catalog/*` require a `catalog:read` key in `X-Merchello-Api-Key`.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-settings-general/edit/general/view/store</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Live Gross Pricing and B2B Tax-Exempt Preview in Store Settings](../assets/screenshots/backoffice-gross-pricing.png){ loading=lazy }

<figcaption><strong>Built-In Live Tax Preview:</strong> Verify exact net back-out, VAT breakdown, and B2B tax-exempt VAT stripping directly on the Store &amp; Currency tab before saving.</figcaption>
</figure>

### 2–6. Additional Store Settings Workspaces

| Workspace | Tab | Key Controls |
| --- | --- | --- |
| **General & Policies** | **Policies & Legal** | Public **Terms & Conditions**, **Privacy Policy**, **Refund Policy**, and **Shipping Policy** URLs (checkout footer & UCP sessions) plus rich-text **Terms**, **Privacy**, **Refund Policy**, and **Shipping Policy** content rendered in checkout modals (`{terms:...}`, `{privacy:...}`, `{refund:...}`, `{shipping-policy:...}`) and built-in `/checkout/refund-policy` & `/checkout/shipping-policy` pages when rich-text content is configured with no custom external URL. |
| **Orders & Documents** | **Order Statuses** *(instant-save)* | Manage custom merchant order sub-statuses (`CustomOrderStatus`) mapped onto core lifecycle states with colors, badges, and sort order. Changes save immediately without a Save footer. See [Custom Order Statuses & Document Templates](../orders/custom-statuses-and-documents.md). |
| **Orders & Documents** | **Document Templates** *(instant-save)* | Manage print/PDF/CSV/XML document templates (`DocumentTemplate`) for invoices, packing slips, and custom exports. Changes save immediately. See [Custom Order Statuses & Document Templates](../orders/custom-statuses-and-documents.md). |
| **Checkout** | **Appearance** | Header banner/color, logo alignment/width, brand colors, and fonts paired with a sticky side-by-side **Live Checkout Preview**. |
| **Checkout** | **Flow & Recovery** | `BillingPhoneRequired` (`true`), **Guest Checkout Policy** (`AllowGuest` default / `RequireAccount` / `GuestOnly` — `GuestOnly` hides account prompts, blocks checkout sign-in/creation/vaulting, and decouples standard orders from existing Umbraco Member sessions; digital & subscription orders still require an account), **Company Field** (`Optional` default / `Hidden` / `Required`), **Address Line 2** (`ShowAddressTwoField: true`), **Marketing Opt-In** visibility (`ShowMarketingOptIn: true`), pre-check default (`DefaultMarketingOptIn: false`), optional `RequireMarketingDoubleOptIn` (`false` — GDPR double opt-in confirmation email), **Hide Gift Card Input When Unused** (`HideGiftCardInputWhenUnused: false`), **Order Notes** (`ShowOrderNotes: false`), **Delivery Instructions** (`ShowDeliveryInstructions: false`), **Gift Options & Gift Message** (`ShowGiftOptions: false`; auto-hides prices on packing slips), confirmation redirect URL, custom script URL *(Umbraco Administrator only)*, **Order Terms** (`ShowCheckbox: false`, `CheckboxRequired: false`), and **Abandoned Checkout** timings (`1h` threshold, `30d` expiry, `15m` check, `1h`/`24h`/`48h` delays, `3` max emails). |
| **Returns & Reviews** | **Returns & RMA** | Configures `MerchelloStoreReturnsSettings` (`EnableCustomerSelfServiceReturns: true`, `ReturnWindowDays: 30`, `RequireShippedForSelfService: true`, `DefaultRestockingFeePercentage: 0`, `AllowRefundResolution: true`, `AllowStoreCreditResolution: true`, `AllowExchangeResolution: true`, `AutoRestockResellableByDefault: true`, `ReturnAddressOverride: null`) **and** instant-save **Return Reasons** management (legacy `?tab=return-reasons` deep-links resolve directly to this tab). See [Returns & Exchanges (RMA)](../orders/returns-and-rma.md). |
| **Returns & Reviews** | **Product Reviews** | Enable/disable product reviews (`Enabled: true`), auto-approval (`AutoApproveVerified: true`, `AutoApproveUnverified: false`), guest/verified submission rules (`AllowGuestReviews: true`, `RequireVerifiedToReview: false`), **Default Review Sort Order** (`DefaultSort`: `MostRecent` default, `HighestRated`, `LowestRated`, `MostHelpful` — applied by `<merchello-product-reviews>` whenever no `sort` attribute is set), customer photo uploads (`AllowPhotoUploads: true`, `MaxPhotosPerReview: 4`, `MaxPhotoSizeMb: 5`), and post-purchase review invitations (`EnableReviewInvitations: false`, `InvitationTrigger: ShipmentCreated`, `InvitationDelayDays: 7`, `SendReminderEmail: true`, `ReminderDelayDays: 7`, `RequireMarketingConsent: false`). See [Product Reviews & Ratings](../products/product-reviews.md). |
| **Email Branding** | *(Single View)* | Sender defaults (`DefaultFromAddress`, `DefaultFromName` as `"Display Name" <address>` falling back to Store Email then Umbraco SMTP `From`, and `DefaultReplyToAddress`), branding (`HeaderLogoMediaKey` falling back to Store Logo, `HeaderBackgroundColor`, `LogoMaxWidth: 150` px in `40–400` px range, `DefaultFooterText`, up to 10 `SocialLinks`), MJML theme colors/font (`PrimaryColor`, `TextColor`, `SecondaryTextColor`, `BackgroundColor`, `ContentBackgroundColor`, `FontFamily`), and live Umbraco SMTP readiness status. See [Email System](../email/email-overview.md). |
| **Integrations** | **Universal Commerce (UCP)** | `PublicBaseUrl`, `AllowedAgents` (`["*"]`), `WebhookTimeoutSeconds` (`30`), capability toggles (`Checkout`/`Order` on; `Cart`/`CatalogSearch`/`CatalogLookup` off), extension toggles (`Discount`/`Fulfillment` on; `BuyerConsent`/`Ap2Mandates` off), and interactive UCP Flow Tester. |
| **Integrations** | **AI & MCP** | Built-in OAuth 2.1 MCP server (`/merchello/mcp`): `Enabled` (`false`), `AllowWriteProposals` (`false`), optional `PublicBaseUrl`, `DailyToolCallQuota` (`2000`), `DefaultRateLimitPerMinute` (`60`), **Test MCP Connection**, **Connected AI Apps**, **Scoped API Keys**, and **AI Action Proposals** review queue. See [Built-In MCP Server](../ai/mcp-server.md). |

!!! note "Configuration hygiene diagnostics"
    After saving Backoffice Store Settings, startup diagnostics (`LogStoreConfigurationDiagnosticsHandler`) and the **Store Configuration & Go-Live Readiness** health check (`store-configuration-readiness` under **Merchello → Health Checks**) warn if redundant merchant keys still linger in `appsettings.json`.

!!! warning "Currency lock after your first order"
    All product prices and baskets are stored in `StoreCurrencyCode`. Once at least one invoice exists (`IsCurrencyLocked = true`), Merchello rejects currency changes to protect accounting and reporting integrity.

### Several People Editing at the Same Time

A save changes only the settings you edited. Settings a colleague saved in the meantime stay as they are, and you see them after your own save.

If you both change the **same** setting, the second save is refused: Merchello names the setting and its new value, keeps your edits on the page and saves nothing. Save again to use your value. A list, such as the social links, counts as one setting.

After a Merchello update, reload every Backoffice page that was open before you save. A page from before the update can still send all settings it loaded, and so undo a colleague's change.

## Simple Mode vs Advanced Mode & Setup Wizard

Merchello adapts its backoffice UI via `MerchelloStore.StoreMode`:

| Aspect | Simple Mode (Fresh-Install Default) | Advanced Mode |
| --- | --- | --- |
| **Best for** | Single-location shops or studios | Multi-warehouse retailers, drop-ship/B2B catalogs, or 3PL fulfilment |
| **Backoffice sidebar** | **Logistics** shows streamlined **Shipping** (`Merchello.SimpleShipping.Workspace`); hides **Warehouses**, **Suppliers**, and **Fulfilment** providers | **Logistics** shows **Warehouses** and **Suppliers**, plus **Fulfilment** providers (ShipBob, Supplier Direct) under **Configuration → Providers** |
| **Warehouse handling** | One managed default warehouse (`DefaultWarehouseId`) behind the scenes | Unlimited warehouses with priority order, per-warehouse stock, service regions, and carrier markups |
| **Click & Collect / Local Pickup** | Enable local pickup, set pickup instructions, and manage operating hours directly under **Merchello → Logistics → Shipping** for the single default location | Configure local pickup per warehouse under **Merchello → Logistics → Warehouses** for multi-location Click & Collect |
| **Checkout shipping labels** | Clean `"Shipping"` group label | Per-warehouse order groups and multi-origin split shipping |

### First-Run Setup Wizard

- **Fresh installs** start in **Simple Mode** (`SetupCompleted = false`) and open a guided 5-step Setup Wizard (identity, country, currency, tax defaults, initial shipping) — or click **Set up with AI** to jump to **Store Settings → Integrations → AI & MCP**. When `Merchello:InstallSeedData` is `true`, Step 5 adds an optional **Install sample store data** toggle.
- **Upgraded v1.x stores** with existing products, warehouses, or suppliers stay in **Advanced Mode** (`SetupCompleted = true`) automatically.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/overview</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello 5-Step Setup Wizard](../assets/screenshots/backoffice-setup-wizard.png){ loading=lazy }

<figcaption><strong>5-Step Setup Wizard:</strong> Choose Simple Store or Multi-Warehouse / Enterprise mode on first launch and configure store currency, tax, shipping, and optional sample data in minutes.</figcaption>
</figure>

### Switching Modes

Switch anytime in **Merchello → Configuration → Store Settings → General & Policies → Store & Currency** or via `IMerchelloStoreSettingsService.SwitchStoreModeAsync(targetMode, ct)`:

- **Simple → Advanced:** Immediately unhides **Warehouses**, **Suppliers**, and **Fulfilment Providers**; your single location becomes your first warehouse with all products and shipping options intact.
- **Advanced → Simple (≤ 1 warehouse rule):** Requires **at most one warehouse** in the database (otherwise returns a validation error). Sets that warehouse as `DefaultWarehouseId` and links any unlinked physical products to it.

## Reading Settings in Code

- **Storefront views (`IStorefrontContextService`):** Call `await storefrontContext.GetDisplayContextAsync(ct)` for `StorefrontDisplayContext` (display currency, FX rate, `StoreCurrencyCode`, `DisplayPricesIncTax`, `CatalogPricesIncludeTax`, customer tax location, `IsShippingTaxable`, `ShippingTaxRate`, `ShippingTaxMode`).
- **Merchant runtime settings (`IMerchelloStoreSettingsService`):** Always read backoffice-managed settings asynchronously via [IMerchelloStoreSettingsService](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Settings/Services/Interfaces/IMerchelloStoreSettingsService.cs) (to change settings, use `ChangeStoreConfigurationAsync` with only the settings you want to change; saving clears the caches on every server):

```csharp
var runtime = await storeSettings.GetRuntimeSettingsAsync(ct);
var storeName = runtime.Merchello.Store.Name;
var invoicePrefix = runtime.Merchello.InvoiceNumberPrefix;
var primaryColor = runtime.Checkout.PrimaryColor;
var ucpEnabled = runtime.Protocols.Ucp.Capabilities.Checkout;
```

!!! warning "When the settings cannot be read"
    If the database does not answer, Merchello tries again and then uses the last settings it read, so the store never continues with another currency or tax basis. If there are none, `GetRuntimeSettingsAsync` throws `StoreSettingsUnavailableException`. Let it surface: do not catch it to use `appsettings.json` values. In code that takes a payment, read the settings before you charge. In code that cannot be async, use `GetCachedOrReadRuntimeSettings()`. A new site whose settings do not exist yet uses the defaults.

`SaveStoreConfigurationAsync` replaces all settings. When the DTO carries a `Version` and the settings changed since you loaded it, the save fails with a conflict message. Set `Version` to `null` to overwrite anyway.

- **Infrastructure settings only (`IOptions<MerchelloSettings>`):** Use `IOptions<MerchelloSettings>` solely for startup/deployment values not persisted in `MerchelloStore` (e.g. `EnableCheckout`, `ProductViewLocations`, `DownloadTokenSecret`).

## Next Steps

- [Backoffice UI Overview](../backoffice/backoffice-overview.md) & [Multi-Store](../global-commerce/multi-store.md)
- [Built-In MCP Server](../ai/mcp-server.md) & [Configuration Reference](../getting-started/configuration-reference.md)
- [Countries and Regions](./countries-and-regions.md) & [Warehouses & Suppliers](./warehouses.md)
