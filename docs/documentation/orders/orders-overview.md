---
description: Understand Merchello's Invoice, Order, and Shipment hierarchy, order status transitions, and invoice source tracking.
---

# Orders and Invoices Overview

Merchello models commerce transactions as a three-level hierarchy: **Invoices** (financial contract) contain **Orders** (per-warehouse fulfilment units), and Orders contain **Shipments** (packages). A single checkout produces one invoice and one order per warehouse group.

Domain models: [`Invoice.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/Invoice.cs), [`Order.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/Order.cs), [`OrderStatus.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/OrderStatus.cs). Full service catalog: [services-and-apis.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md).

```mermaid
flowchart LR
    Inv["Invoice (INV-0116)<br/>Financial Contract & Locked FX Rate"]
    Inv --> O1["Order 1 (US East Coast)<br/>Line Items + Shipments"]
    Inv --> O2["Order 2 (UK Fulfillment Center)<br/>Line Items + Shipments"]
    Inv --> Pay["Payments & Refunds<br/>Idempotent Ledger"]
```

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/orders</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Orders List](../assets/screenshots/backoffice-orders-list.png){ loading=lazy }

<figcaption><strong>Orders Overview:</strong> Daily KPIs, outstanding/overdue totals, payment &amp; fulfilment badges, and multi-currency equivalents.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/orders/inv-0116</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Multi-Warehouse Order Detail](../assets/screenshots/backoffice-order-detail.png){ loading=lazy }

<figcaption><strong>Multi-Warehouse Order Detail:</strong> Per-warehouse fulfilment panels, locked Frankfurter exchange rate, customer details, and edit/cancel actions.</figcaption>
</figure>
</div>

## Invoices

| Property | Description |
| --- | --- |
| `Id`, `InvoiceNumber` | Unique ID and human-readable number (e.g., `"INV-0001"`) |
| `CustomerId`, `BasketId` | Buyer ID and originating basket ID (`null` for manual orders) |
| `BillingAddress`, `ShippingAddress` | Snapshot addresses on the invoice |
| `Channel`, `PurchaseOrder` | Sales channel (default `"Online Store"`) and optional customer PO reference |
| `SubTotal`, `Discount`, `AdjustedSubTotal`, `Tax`, `Total` | Monetary totals in presentment (`CurrencyCode`) currency |
| `CurrencyCode`, `CurrencySymbol` | Presentment currency (ISO 4217) and symbol |
| `DueDate` | Payment due date for account customers (`null` = due immediately) |
| `Source` | Origin metadata (`InvoiceSource`) |

### Multi-Currency Fields (Invariant)

Exchange rates are **locked at invoice creation** and never refreshed on edit or payment. See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

- `StoreCurrencyCode` — snapshot of the store's base currency.
- `PricingExchangeRate` — locked **presentment-to-store** rate (e.g., `1.25` when `1 GBP = 1.25 USD`). Invoice creation converts store → presentment via `storeAmount / PricingExchangeRate`; reporting converts via `presentmentAmount * PricingExchangeRate`. (Storefront display uses `StorefrontDisplayContext.ExchangeRate`, which is store-to-presentment.)
- `PricingExchangeRateSource`, `PricingExchangeRateTimestampUtc` — rate provenance and lock time.
- `SubTotalInStoreCurrency`, `DiscountInStoreCurrency`, `TaxInStoreCurrency`, `TotalInStoreCurrency` — store-currency equivalents for reporting.

!!! warning
    Never charge customers from storefront display amounts. Charging flows always use invoice presentment totals derived via the locked `PricingExchangeRate`.

## Orders and Statuses

Each `Order` captures `Id`, `InvoiceId`, `WarehouseId`, `ShippingOptionId` (`Guid.Empty` for dynamic carriers), `ShippingProviderKey`, `ShippingServiceCode`, `ShippingServiceName`, `ShippingServiceCategory`, `ShippingCost` (and `ShippingCostInStoreCurrency`), `QuotedShippingCost`, `QuotedAt`, `DeliveryDateSurcharge`, and `Status`.

| `OrderStatus` | Value | Meaning |
| --- | ---: | --- |
| `Pending` | 0 | Created, awaiting processing |
| `AwaitingStock` | 10 | Stock reserved; awaiting inventory (backorder) |
| `ReadyToFulfill` | 20 | Stock available, ready for warehouse picking |
| `Processing` | 30 | Picking and packing in progress |
| `PartiallyShipped` | 40 | Some items shipped |
| `Shipped` | 50 | All items shipped |
| `Completed` | 60 | Delivered to customer |
| `Cancelled` | 70 | Cancelled |
| `OnHold` | 80 | Paused (payment issue, fraud/manual review) |
| `FulfilmentFailed` | 90 | 3PL submission failed after max retries |

Status transitions update automatically from shipment activity (see [Shipments](../shipping/shipments.md)) or via `IInvoiceService.UpdateOrderStatusAsync()`.

## Line Items

| Property | Description |
| --- | --- |
| `Sku`, `Name`, `ProductId` | Identifiers (`ProductId` is `null` for custom/manual items) |
| `LineItemType` | `Product`, `Custom`, `Shipping`, `Discount`, `Addon` |
| `Quantity`, `Amount`, `Cost`, `OriginalAmount` | Unit count, price, COGS, and pre-adjustment price (each has `*InStoreCurrency`) |
| `IsTaxable`, `TaxRate`, `TaxGroupId` | Taxability, applied percentage, and `ProductRoot.TaxGroupId` for provider mapping |
| `DependantLineItemSku`, `ExtendedData` | Links add-ons to parent SKU; stores variant/custom metadata |

## Invoice Source Tracking

[`Invoice.Source`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/InvoiceSource.cs) tracks order origin for analytics and auditing. Preserve it in every invoice-creating flow (see [architecture.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/architecture.md)).

| Property | Description |
| --- | --- |
| `Type` | Well-known [`Constants.InvoiceSources`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs) values: `"web"`, `"ucp"`, `"api"`, `"pos"`, `"draft"` (legacy alias `"manual"`), `"mobile"`, `"import"`, `"other"` |
| `DisplayName` | Human-readable label (e.g., `"Online Store"`, `"Point of Sale"`) |
| `SourceId`, `SourceName` | Source instance ID and label (agent ID, API key ID, POS terminal) |
| `ProtocolVersion`, `ProfileUri` | External protocol metadata (e.g., UCP version and agent profile URL) |
| `SessionId` | Originating basket, UCP session, or POS transaction ID |
| `Metadata`, `RecordedAtUtc` | Extra `Dictionary<string, object>` and UTC capture timestamp |

Use `Constants.InvoiceSources` constants rather than raw strings; prefer `Draft` over legacy alias `Manual`.

## Querying, Cancelling, and Soft Deleting

Use [`IInvoiceService.QueryInvoices()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Interfaces/IInvoiceService.cs) for paged queries:

```csharp
var result = await invoiceService.QueryInvoices(new InvoiceQueryParameters
{
    CurrentPage = 1,
    AmountPerPage = 25,
    CustomerId = customerId,
    SourceType = Constants.InvoiceSources.Web,
    PaymentStatusFilter = InvoicePaymentStatusFilter.Unpaid,
    Search = "INV-0042"
}, ct);
```

Supported `InvoiceQueryParameters`: `CustomerId`, `Channel`, `SourceType`, `DateFrom`/`DateTo`, `Search` (invoice number, billing/shipping name, postcode, email), `PaymentStatusFilter`, `FulfillmentStatusFilter`, `CancellationStatusFilter` (default `All`), `IncludeDeleted` (default `false`), `OrderBy` (default `DateDesc`), `NoTracking` (default `true`).

- **Cancellation:** call `IInvoiceService.CancelInvoiceAsync()` (or `CancelOrderAsync()` per order)—never mutate `IsCancelled` directly. Services release reserved stock, transition unfulfilled orders, log audit notes, and populate `IsCancelled`, `DateCancelled`, `CancellationReason`, and `CancelledBy`.
- **Soft deletion:** call `IInvoiceService.SoftDeleteInvoicesAsync()` to set `IsDeleted = true` and `DateDeleted`. Deleted invoices are excluded unless `IncludeDeleted = true`.

## Next Steps

- [Invoice Editing](invoice-editing.md) — modifying invoices post-creation
- [Manual Orders](manual-orders.md) — creating backoffice draft orders
- [Customer Statements](statements.md) — B2B account balances and PDF statements
- [Payment System Overview](../payments/payment-system-overview.md) and [Refunds](../payments/refunds.md)
- [Shipments](../shipping/shipments.md) — warehouse fulfilment
