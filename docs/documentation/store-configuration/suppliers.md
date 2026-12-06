---
description: Configure Merchello suppliers (vendors) to group warehouses, apply fulfilment defaults, enable Supplier Direct drop-ship delivery, or drive vendor-based order grouping.
---

# Suppliers

Suppliers (vendors) represent companies that own one or more [warehouses](./warehouses.md). They are optional for single-vendor stores and primarily used for drop-ship / Supplier Direct fulfilment and multi-vendor setups.

!!! note "Simple Mode vs Advanced Mode"
    The **Suppliers** tree item is visible in **Advanced Mode**. In **Simple Mode** (the default for fresh installs), Merchello manages a single default warehouse automatically and hides Suppliers and 3PL Fulfilment Providers to keep the backoffice streamlined. Switch to Advanced Mode anytime under **Merchello > Settings** (see [Store Settings & Modes](./store-settings.md#simple-mode-vs-advanced-mode-setup-wizard)).

## Model & Backoffice Configuration

Source: [Supplier.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Suppliers/Models/Supplier.cs); admin DTOs in [SupplierDetailDto.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Dtos/SupplierDetailDto.cs), `CreateSupplierDto`, and `UpdateSupplierDto`.

| Field | Purpose |
| --- | --- |
| `Name`, `Code` | Supplier display name and reference code (e.g. `MERCH-UK`). |
| `ContactName`, `ContactEmail`, `ContactPhone` | Primary supplier contact details. |
| `Address` | Business/contact address (not used as shipping origin — warehouses own ship-from addresses). |
| `Warehouses` | Warehouses owned by this supplier (`Warehouse.SupplierId`). |
| `DefaultFulfilmentProviderConfigurationId` | Default fulfilment provider for the supplier's warehouses (overridable per warehouse). |
| `SupplierDirectProfile` (DTO) | Delivery profile for Supplier Direct (`Email`, `Ftp`, or `Sftp`, plus optional CSV formatting). |

## Vendor-Based Order Grouping

Out of the box, Merchello ships `DefaultOrderGroupingStrategy` (`"default-warehouse"`), which groups basket items by warehouse. To split baskets by vendor/supplier instead, implement a custom `IOrderGroupingStrategy` (grouping by `Warehouse.SupplierId` or `ProductRoot.ExtendedData["VendorId"]`) and activate it in `appsettings.json`:

```json
{
  "Merchello": {
    "OrderGroupingStrategy": "vendor-grouping"
  }
}
```

If no registered strategy matches the configured key or type name, `OrderGroupingStrategyResolver` logs a warning and falls back to `"default-warehouse"`. See [Order Grouping](../shipping/order-grouping.md) and [Custom Order Grouping](../extending/custom-order-grouping.md).

## Supplier Direct Fulfilment

When configured with the built-in `"supplier-direct"` fulfilment provider, Merchello transmits purchase orders directly to the supplier via **Email**, **FTP**, or **SFTP** (with optional CSV generation) and automatically creates a preparing shipment on submission (tracking numbers are entered manually — Supplier Direct does not poll or receive webhooks).

Supplier Direct supports two submission trigger modes (`SupplierDirectSubmissionTrigger`):

- **`OnPaid`** — submits automatically from the payment-created flow once the invoice is paid.
- **`ExplicitRelease`** — held until staff explicitly release the paid order via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release` (paid-gated, Supplier Direct only).

See [Fulfilment Overview](../fulfilment/fulfilment-overview.md) and [Supplier Direct](../fulfilment/supplier-direct.md) for full setup details.

## Next Steps

- [Store Settings & Modes](./store-settings.md) — switching between Simple and Advanced Mode
- [Warehouses](./warehouses.md) — linking warehouses to suppliers and fulfilment overrides
- [Supplier Direct](../fulfilment/supplier-direct.md) — configuring Email, FTP/SFTP, and CSV profiles
- [Order Grouping](../shipping/order-grouping.md) — default warehouse grouping and custom strategies
