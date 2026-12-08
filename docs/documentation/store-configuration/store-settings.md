---
description: Configure Merchello store identity, currency lock, display settings, policies, branding, Simple Mode vs Advanced Mode, and the first-run Setup Wizard.
---

# Store Settings & Modes

All merchant-facing store settings live in **one place**: **Merchello > Configuration & Developer > Store Settings** in the Umbraco backoffice (persisted in the database via `IMerchelloStoreSettingsService` and initially configured through the guided Setup Wizard). Infrastructure and deployment settings (headless flags, `InstallSeedData`, `DownloadTokenSecret`, cache/worker tuning) live separately in [`appsettings.json`](../getting-started/configuration-reference.md).

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Store Settings and Mode Switcher](../assets/screenshots/backoffice-store-settings.png){ loading=lazy }

<figcaption><strong>Store Configuration:</strong> Switch between Simple Mode and Enterprise Mode, lock base currency, set default shipping country, and edit checkout/email/policy tabs.</figcaption>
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

## Backoffice Settings Tabs & Defaults

Every merchant setting shares a **single canonical default** across the database, backoffice UI, and runtime services:

### Store Tab

| Setting | Default | Controls |
| --- | --- | --- |
| `StoreMode` | `Simple` | Backoffice operating mode (`Simple` single-location vs `Advanced` multi-warehouse/3PL). |
| `StoreCurrencyCode` | `"USD"` | ISO 4217 base currency for all stored prices and baskets. Locked automatically once the first invoice exists. |
| `DefaultShippingCountry` | `null` (`"US"` fallback) | Default destination country used before a customer chooses one (configured by Setup Wizard). |
| `InvoiceNumberPrefix` | `"INV-"` | Prefix applied to generated invoice numbers. |
| `Name`, `Email`, `Phone`, `Logo`, `Address` | Empty / `null` | Store identity shown in checkout, emails, PDFs, and statements. |
| `WebsiteUrl` | `null` | Canonical storefront URL used for emails, download links, and UCP manifests. Leave blank to resolve from the active HTTP request at runtime. |
| `DisplayPricesIncTax` | `false` | Displays storefront prices including applicable tax; DB prices always remain net. Setup Wizard sets this automatically from your store's regional preset (e.g. `true` for UK/EU/AU/NZ, `false` for US/CA). |
| `ShowStockLevels` | `false` | Shows exact stock counts (`true`) or availability status only (`false`). |
| `LowStockThreshold` | `5` | Stock `<= threshold` (and `> 0`) is flagged as Low Stock across product listings, stock alerts, and low-stock notifications when no per-warehouse `ReorderPoint` is set. |
| **Invoice Reminders** | `7d` before due, `7d` interval, `3` max, `24h` check | Automated payment reminder schedule for unpaid invoices with due dates. |

### Policies, Checkout, Email, UCP & AI / MCP Tabs

- **Policies:** Public **Terms & Conditions URL** and **Privacy Policy URL** (linked in the checkout footer and UCP sessions) plus rich-text **Terms Content** and **Privacy Content** rendered in checkout side-pane modals.
- **Checkout:** Header banner/color, logo alignment/width, brand colors, heading/body fonts, `BillingPhoneRequired` (`true`), confirmation redirect URL, custom script URL, **Order Terms** checkbox (`ShowCheckbox: false`, `CheckboxRequired: false` by default), and **Abandoned Checkout** timings (`1h` threshold, `30d` expiry, `15m` check, `1h`/`24h`/`48h` delays, `3` max emails).
- **Email:** `DefaultFromAddress`, `DefaultFromName` (formatted as `"Display Name" <address>` when set; blank sender falls back to Store Email then `null` for Umbraco SMTP `From`), and MJML email theme colors/font.
- **UCP:** `PublicBaseUrl`, `AllowedAgents` (`["*"]`), `WebhookTimeoutSeconds` (`30`), capability toggles (`Checkout`/`Order` on; `Cart`/`IdentityLinking`/`CatalogSearch`/`CatalogLookup` off), extension toggles (`Discount`/`Fulfillment` on; `BuyerConsent`/`Ap2Mandates` off), and the interactive UCP Flow Tester.
- **AI & MCP:** Controls Merchello's built-in OAuth 2.1 MCP server (`/merchello/mcp`): `Enabled` (`false` by default), `AllowWriteProposals` (`false` by default), optional `PublicBaseUrl` override for reverse proxies or dev tunnels, `DailyToolCallQuota` (`2000`), `DefaultRateLimitPerMinute` (`60`), live **Test MCP Connection** diagnostics, **Connected AI Apps** revocation, **Scoped API Keys**, and the **AI Action Proposals** review queue. See [Built-In MCP Server](../ai/mcp-server.md).

!!! note "Configuration hygiene diagnostics"
    Once you save Backoffice Store Settings, Merchello's startup diagnostics (`LogStoreConfigurationDiagnosticsHandler`) and the built-in **Store Configuration & Go-Live Readiness** health check (`store-configuration-readiness` under **Merchello > Health Checks**) warn if redundant merchant keys still linger in `appsettings.json`.

!!! warning "Currency lock after your first order"
    All product prices and baskets are stored in `StoreCurrencyCode`. Once at least one invoice exists (`IsCurrencyLocked = true`), Merchello rejects currency changes to protect accounting and reporting integrity. Choose your base currency before taking orders.

## Simple Mode vs Advanced Mode & Setup Wizard

Merchello adapts its backoffice UI to the complexity of your fulfilment model via `MerchelloStore.StoreMode`:

| Aspect | Simple Mode (Default for New Stores) | Advanced Mode |
| --- | --- | --- |
| **Best for** | Single-location stores fulfilling orders from one shop, studio, or warehouse | Multi-warehouse retailers, drop-ship stores, B2B/multi-vendor catalogs, or 3PL fulfilment |
| **Backoffice sidebar** | **Logistics** shows the streamlined **Shipping** workspace (`Merchello.SimpleShipping.Workspace`); hides **Warehouses**, **Suppliers**, and **Fulfilment Providers** | **Logistics** shows **Warehouses** and **Suppliers**, plus **Fulfilment Providers** (ShipBob, Supplier Direct) under **Providers** |
| **Warehouse handling** | One managed default warehouse (`DefaultWarehouseId`) maintained automatically behind the scenes | Unlimited warehouses with priority order, per-warehouse stock, service regions, and carrier markups |
| **Checkout shipping labels** | Clean `"Shipping"` group label | Per-warehouse order groups and multi-origin split shipping |

### First-Run Setup Wizard

- **Fresh installs** start in **Simple Mode** (`SetupCompleted = false`) and present a guided 5-step Setup Wizard on first entry to the **Merchello** section so merchants can configure store identity, country, currency, regional tax defaults, and initial shipping options in minutes — or click **Set up with AI** to jump directly to **Store Settings → AI & MCP** and run the guided onboarding interview with Claude, ChatGPT, or an IDE assistant. When `Merchello:InstallSeedData` is `true` (as in the Starter Site), Step 5 also offers an optional **Install sample store data** toggle to seed demo products, collections, customers, and sample orders automatically.
- **Upgraded v1.x stores** that already have products, multiple warehouses, or suppliers are automatically detected by `MerchelloStoreSettingsService` and kept in **Advanced Mode** (`SetupCompleted = true`) so existing **Warehouses**, **Suppliers**, and **Fulfilment Providers** remain visible without interruption.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/overview</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello 5-Step Setup Wizard](../assets/screenshots/backoffice-setup-wizard.png){ loading=lazy }

<figcaption><strong>5-Step Setup Wizard:</strong> Choose Simple Store or Multi-Warehouse / Enterprise mode on first launch and configure store currency, tax, shipping, and optional sample data in minutes.</figcaption>
</figure>

### When to Switch to Advanced Mode

Switch from Simple Mode to **Advanced Mode** whenever you need any of the following:

- Holding inventory across **two or more warehouses** or regional hubs with priority fallback.
- Managing **drop-ship suppliers** or linking warehouses to distinct vendors.
- Connecting **3PL or Supplier Direct fulfilment** (ShipBob, Email/FTP/SFTP purchase orders).
- Splitting a single customer checkout across multiple origin warehouses.

### How Switching Modes Works

You can switch between Simple Mode and Advanced Mode anytime from **Merchello > Settings** (or programmatically via `IMerchelloStoreSettingsService.SwitchStoreModeAsync(targetMode, ct)`):

- **Simple → Advanced:** Immediately unhides **Warehouses**, **Suppliers**, and **Fulfilment Providers** in the backoffice tree (see [Backoffice UI Overview](../backoffice/backoffice-overview.md)). Your existing single location becomes your first warehouse with all products and shipping options preserved.
- **Advanced → Simple (≤ 1 warehouse rule):** Merchello only allows switching back to Simple Mode when **at most one warehouse** exists in the database. If you have two or more warehouses, consolidate or remove extra warehouses first; otherwise `SwitchStoreModeAsync` returns a validation error. When switching back with a single warehouse, Merchello automatically sets it as `DefaultWarehouseId` and links any unlinked physical products to it.

## Reading Settings in Code

### Recommended for Storefront Views: `IStorefrontContextService`

Most storefront views and controllers should call `GetDisplayContextAsync()`, which returns `StorefrontDisplayContext` (display currency, exchange rate, `StoreCurrencyCode`, `DisplayPricesIncTax`, customer tax location, `IsShippingTaxable`, `ShippingTaxRate`, and `ShippingTaxMode`):

```csharp
var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
```

### Runtime Store Settings: `IMerchelloStoreSettingsService`

Use [IMerchelloStoreSettingsService](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Settings/Services/Interfaces/IMerchelloStoreSettingsService.cs) whenever you read settings managed in **Merchello > Settings**:

```csharp
public class MyService(IMerchelloStoreSettingsService storeSettings)
{
    public async Task DoSomethingAsync(CancellationToken ct)
    {
        var runtime = await storeSettings.GetRuntimeSettingsAsync(ct);
        var storeName = runtime.Merchello.Store.Name;
        var invoicePrefix = runtime.Merchello.InvoiceNumberPrefix;
        var primaryColor = runtime.Checkout.PrimaryColor;
        var ucpEnabled = runtime.Protocols.Ucp.Capabilities.Checkout;
    }
}
```

Use `GetStoreConfigurationAsync(ct)` / `SaveStoreConfigurationAsync(dto, ct)` to read or update the backoffice configuration DTO directly (saving invalidates the `merchello:store-settings` cache tag).

### Infrastructure Settings Only: `IOptions<MerchelloSettings>`

Use `IOptions<MerchelloSettings>` only for startup/infrastructure configuration that is not stored in `MerchelloStore` (such as `EnableCheckout`, `ProductViewLocations`, or `DownloadTokenSecret`):

```csharp
public class DownloadHelper(IOptions<MerchelloSettings> options)
{
    private readonly MerchelloSettings _settings = options.Value;
    // _settings.DownloadTokenSecret, _settings.ProductViewLocations
}
```

## Next Steps

- [Backoffice UI Overview](../backoffice/backoffice-overview.md): tour of the Merchello section, workspaces, and pickers
- [Built-In MCP Server](../ai/mcp-server.md): enable AI diagnostics, guarded setup proposals, and zero-secret provider handoffs
- [Storefront Context](../storefront/storefront-context.md): display context, currency, and tax flags for views
- [Configuration Reference](../getting-started/configuration-reference.md): `appsettings.json` infrastructure settings and recipes
- [Countries and Regions](./countries-and-regions.md): locality catalog for shipping and tax
- [Warehouses](./warehouses.md) & [Suppliers](./suppliers.md): multi-location stock and fulfilment setup
