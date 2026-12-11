# Merchello.ActionExamples

Reference Razor Class Library (RCL) demonstrating custom Backoffice actions (`IMerchelloAction`) across all 7 `ActionCategory` values. Reference this project from an Umbraco site and all **15** actions auto-discover via `ExtensionManager` with zero manual registration.

Full authoring guide: [Merchello Actions System](https://YodasMyDad.github.io/Merchello/advanced/actions-system/).

## Build

```powershell
# 1. Build Lit + Vite bundle (outputs wwwroot/merchello-action-examples.js)
Push-Location src/Merchello.ActionExamples/Client; npm ci; npm run build; Pop-Location # or npm run watch

# 2. Build the RCL
dotnet build src/Merchello.ActionExamples/Merchello.ActionExamples.csproj
```

- **Manifest:** `Client/public/App_Plugins/Merchello.ActionExamples/umbraco-package.json` (copied to `wwwroot/` on build).
- **RCL module URL:** Because `Merchello.ActionExamples.csproj` sets `<StaticWebAssetBasePath>/</StaticWebAssetBasePath>`, use `/merchello-action-examples.js` for `SidebarJsModule` dynamic `import()`.

## Included Actions (15) & Sidebar Panels (7)

Each of the 7 categories ships a `Sidebar` action (`*DialogOpenAction`) and a `Download` CSV action (`*CsvDownloadAction`), plus `OrderServerSideAuditAction` (`ServerSide`, `RequiredPermission = MerchelloPermissions.Orders.Write`, invocable from Backoffice and Umbraco Automate).

All 7 Lit panels in `Client/src/panels/` (exported via `Client/src/index.ts`) extend `UmbElementMixin(LitElement)`, import Lit from `@umbraco-cms/backoffice/external/lit`, and authenticate via `UMB_AUTH_CONTEXT`:

| Category | Actions (`Actions/`) | Panel Tag & File (`Client/src/panels/`) | Backoffice API |
| --- | --- | --- | --- |
| `Customer` | `CustomerDialogOpenAction` (`Sidebar`), `CustomerCsvDownloadAction` (`Download`) | `<merchello-customer-panel>` (`customer-panel.element.ts`) | `GET /umbraco/api/v1/customers/{customerId}` |
| `Invoice` | `InvoiceDialogOpenAction` (`Sidebar`), `InvoiceCsvDownloadAction` (`Download`) | `<merchello-invoice-panel>` (`invoice-panel.element.ts`) | `GET /umbraco/api/v1/orders/{invoiceId}` |
| `Order` | `OrderDialogOpenAction` (`Sidebar`), `OrderCsvDownloadAction` (`Download`), `OrderServerSideAuditAction` (`ServerSide`) | `<merchello-order-panel>` (`order-panel.element.ts`) | `GET /umbraco/api/v1/orders/{invoiceId}` |
| `Product` | `ProductDialogOpenAction` (`Sidebar`), `ProductCsvDownloadAction` (`Download`) | `<merchello-product-panel>` (`product-panel.element.ts`) | `GET /umbraco/api/v1/products/{productRootId}` (+ `/settings`) |
| `ProductRoot` | `ProductRootDialogOpenAction` (`Sidebar`), `ProductRootCsvDownloadAction` (`Download`) | `<merchello-product-root-panel>` (`product-root-panel.element.ts`) | `GET /umbraco/api/v1/products/{productRootId}` (+ `/settings`) |
| `Supplier` | `SupplierDialogOpenAction` (`Sidebar`), `SupplierCsvDownloadAction` (`Download`) | `<merchello-supplier-panel>` (`supplier-panel.element.ts`) | `GET /umbraco/api/v1/suppliers/{supplierId}` |
| `Warehouse` | `WarehouseDialogOpenAction` (`Sidebar`), `WarehouseCsvDownloadAction` (`Download`) | `<merchello-warehouse-panel>` (`warehouse-panel.element.ts`) | `GET /umbraco/api/v1/warehouses/{warehouseId}` |
