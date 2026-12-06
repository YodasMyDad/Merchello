# Store Settings

Store settings control base currency, tax-inclusive display, stock visibility, and store identity. Settings exist in two layers:

1. **`appsettings.json` (`Merchello`):** binds to [MerchelloSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Models/MerchelloSettings.cs). Owns structural settings like `StoreCurrencyCode` and `DefaultShippingCountry`.
2. **Backoffice Store Configuration (`MerchelloStore`):** edited on the **Merchello** root workspace and stored in the database via `IMerchelloStoreSettingsService`. Takes precedence at runtime over `appsettings.json` for store identity, display flags, checkout branding/terms, abandoned checkout timings, invoice reminders, email sender/theme, policies, and UCP toggles.

## Core Storefront Settings

| Setting | `MerchelloSettings` Default | `MerchelloStore` (DB) Default | Controls |
| --- | --- | --- | --- |
| `StoreCurrencyCode` | `"USD"` | *(appsettings only)* | ISO 4217 base currency for all stored prices and baskets. |
| `DisplayPricesIncTax` | `false` | `true` | Displays storefront prices including applicable tax; DB prices stay net. |
| `ShowStockLevels` | `false` | `true` | Shows exact counts (`true`) or status only (`false`). |
| `LowStockThreshold` | `10` | `5` | Stock `<= threshold` (and `> 0`) is flagged as Low Stock. |
| `InvoiceNumberPrefix` | `"INV-"` | `"INV-"` | Prefix applied to generated invoice numbers. |

> **Warning:** Changing `StoreCurrencyCode` after products and orders exist is not supported — all stored prices are denominated in this base currency.

## Store Mode (`Simple` vs `Advanced`) & Setup Wizard

Merchello supports two backoffice operating modes persisted on `MerchelloStore.StoreMode`:

| Mode | Target Store | Backoffice Behaviour |
| --- | --- | --- |
| **`Simple`** | Single-warehouse stores | Guided first-run Setup Wizard, streamlined **Shipping** workspace (`Merchello.SimpleShipping.Workspace`), and simplified `"Shipping"` order group labels. Hides Warehouses, Suppliers, and 3PL Fulfilment Providers from the tree. |
| **`Advanced`** | Multi-warehouse, supplier, or 3PL stores | Full access to **Warehouses**, **Suppliers**, **Fulfilment Providers** (ShipBob / Supplier Direct), priority routing, and per-warehouse shipping groups. |

- **Fresh installs** start in `Simple` mode with `SetupCompleted = false` and present the Setup Wizard.
- **Upgraded v1.x stores** that already have products, multiple warehouses, or suppliers are automatically detected and preserved in `StoreMode.Advanced` (`SetupCompleted = true`) so existing Warehouses, Suppliers, and Fulfilment configuration remain visible.
- **Switching modes:** Merchants can toggle between Simple and Advanced mode anytime in **Merchello → Settings** (or programmatically via `IMerchelloStoreSettingsService.SwitchStoreModeAsync()`).

## Reading Settings in Code

### Recommended for Storefront Views: `IStorefrontContextService`

Most views should call `GetDisplayContextAsync()`, which returns `StorefrontDisplayContext` (11 fields: display currency, exchange rate, `StoreCurrencyCode`, `DisplayPricesIncTax`, customer tax location, `IsShippingTaxable`, `ShippingTaxRate`, and `ShippingTaxMode`):

```csharp
var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
```

### Runtime Settings (DB Overlaid on `appsettings.json`): `IMerchelloStoreSettingsService`

Use [IMerchelloStoreSettingsService](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Settings/Services/Interfaces/IMerchelloStoreSettingsService.cs) when reading settings that can be overridden in the backoffice:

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

Use `GetStoreConfigurationAsync(ct)` / `SaveStoreConfigurationAsync(dto, ct)` when reading or updating the backoffice configuration DTO directly (saving invalidates the `merchello:store-settings` cache tag).

### Static `appsettings.json` Only: `IOptions<MerchelloSettings>`

```csharp
public class ProductController(IOptions<MerchelloSettings> options) : Controller
{
    private readonly MerchelloSettings _settings = options.Value;
    // _settings.StoreCurrencyCode, _settings.CurrencySymbol, _settings.DefaultShippingCountry
}
```

## Next Steps

- [Storefront Context](../storefront/storefront-context.md) — display context, currency, and tax flags for views
- [Configuration Reference](../getting-started/configuration-reference.md) — all 14 `appsettings.json` sections
- [Countries and Regions](./countries-and-regions.md) — locality catalog for shipping and tax
