---
description: Configure Merchello store identity, currency lock, runtime display settings, Simple Mode vs Advanced Mode, and the first-run Setup Wizard.
---

# Store Settings & Modes

Store settings control your base currency, tax-inclusive price display, stock visibility, store identity, and backoffice operating mode. Settings live in two layers:

1. **`appsettings.json` (`Merchello`):** Binds to [MerchelloSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/MerchelloSettings.cs) and owns structural options like `EnableCheckout`, `EnableProductRendering`, `InstallSeedData`, and `DownloadTokenSecret`, plus initial fallback values for currency and shipping country.
2. **Backoffice Store Configuration (`MerchelloStore`):** Edited under **Merchello > Settings** (the Merchello root workspace) and persisted in the database via `IMerchelloStoreSettingsService`. Database values **take precedence at runtime** over `appsettings.json` for store identity, currency/country, storefront display flags, checkout branding/terms, abandoned checkout timings, invoice reminders, email sender/theme, policies, and UCP toggles.

## Core Storefront Settings

| Setting | `appsettings.json` Default | `MerchelloStore` (DB) Default | Controls |
| --- | --- | --- | --- |
| `StoreCurrencyCode` | `"USD"` | *(inherits appsettings until saved)* | ISO 4217 base currency for all stored prices and baskets. Locked automatically once the first invoice exists. |
| `DefaultShippingCountry` | `null` (`"US"` fallback) | *(inherits appsettings until saved)* | Default shipping country before a customer chooses one. |
| `DisplayPricesIncTax` | `false` | **`true`** | Displays storefront prices including applicable tax; DB prices always remain net. |
| `ShowStockLevels` | `false` | **`true`** | Shows exact stock counts (`true`) or availability status only (`false`). |
| `LowStockThreshold` | `10` | **`5`** | Stock `<= threshold` (and `> 0`) is flagged as Low Stock. |
| `InvoiceNumberPrefix` | `"INV-"` | `"INV-"` | Prefix applied to generated invoice numbers. |

!!! warning "Currency lock after your first order"
    All product prices and baskets are stored in `StoreCurrencyCode`. Once at least one invoice exists (`IsCurrencyLocked = true`), Merchello rejects currency changes to protect accounting and reporting integrity. Choose your base currency before taking orders.

## Simple Mode vs Advanced Mode & Setup Wizard

Merchello adapts its backoffice UI to the complexity of your fulfilment model via `MerchelloStore.StoreMode`:

| Aspect | Simple Mode (Default for New Stores) | Advanced Mode |
| --- | --- | --- |
| **Best for** | Single-location stores fulfilling orders from one shop, studio, or warehouse | Multi-warehouse retailers, drop-ship stores, B2B/multi-vendor catalogs, or 3PL fulfilment |
| **Backoffice tree** | Streamlined **Shipping** workspace (`Merchello.SimpleShipping.Workspace`); hides **Warehouses**, **Suppliers**, and **Fulfilment Providers** | Full tree with **Warehouses**, **Suppliers**, and **Fulfilment Providers** (ShipBob, Supplier Direct) |
| **Warehouse handling** | One managed default warehouse (`DefaultWarehouseId`) maintained automatically behind the scenes | Unlimited warehouses with priority order, per-warehouse stock, service regions, and carrier markups |
| **Checkout shipping labels** | Clean `"Shipping"` group label | Per-warehouse order groups and multi-origin split shipping |

### First-Run Setup Wizard

- **Fresh installs** start in **Simple Mode** (`SetupCompleted = false`) and present a guided Setup Wizard on first entry to the **Merchello** section so merchants can configure store identity, currency, default shipping country, tax, and initial shipping options in minutes.
- **Upgraded v1.x stores** that already have products, multiple warehouses, or suppliers are automatically detected by `MerchelloStoreSettingsService` and kept in **Advanced Mode** (`SetupCompleted = true`) so existing **Warehouses**, **Suppliers**, and **Fulfilment Providers** remain visible without interruption.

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

### Runtime Settings (DB Overlaid on `appsettings.json`): `IMerchelloStoreSettingsService`

Use [IMerchelloStoreSettingsService](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Settings/Services/Interfaces/IMerchelloStoreSettingsService.cs) whenever you read settings that merchants can edit in the backoffice:

```csharp
public class MyService(IMerchelloStoreSettingsService storeSettings)
{
    public async Task DoSomethingAsync(CancellationToken ct)
    {
        var runtime = await storeSettings.GetRuntimeSettingsAsync(ct);
        var storeName = runtime.Merchello.Store.Name;
        var invoicePrefix = runtime.Merchello.InvoiceNumberPrefix;
        var primaryColor = runtime.Checkout.PrimaryColor;
    }
}
```

Use `GetStoreConfigurationAsync(ct)` / `SaveStoreConfigurationAsync(dto, ct)` to read or update the backoffice configuration DTO directly (saving invalidates the `merchello:store-settings` cache tag).

### Static `appsettings.json` Only: `IOptions<MerchelloSettings>`

Use `IOptions<MerchelloSettings>` only for startup/structural configuration that is not stored in `MerchelloStore` (such as `EnableCheckout`, `ProductViewLocations`, or `DownloadTokenSecret`):

```csharp
public class DownloadHelper(IOptions<MerchelloSettings> options)
{
    private readonly MerchelloSettings _settings = options.Value;
    // _settings.DownloadTokenSecret, _settings.ProductViewLocations
}
```

## Next Steps

- [Backoffice UI Overview](../backoffice/backoffice-overview.md) — tour of the Merchello section, workspaces, and pickers
- [Storefront Context](../storefront/storefront-context.md) — display context, currency, and tax flags for views
- [Configuration Reference](../getting-started/configuration-reference.md) — all 14 `appsettings.json` sections and recipes
- [Countries and Regions](./countries-and-regions.md) — locality catalog for shipping and tax
- [Warehouses](./warehouses.md) & [Suppliers](./suppliers.md) — multi-location stock and fulfilment setup
