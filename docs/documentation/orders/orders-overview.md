---
description: Understand Merchello's Invoice, Order, and Shipment hierarchy, order status transitions, and invoice source tracking.
---

# Orders and Invoices Overview

Merchello models transactions in three levels: **Invoices** (financial contract) contain **Orders** (per-warehouse fulfilment units), and Orders contain **Shipments** (packages). A single checkout creates one invoice and one order per warehouse group.

Domain models: [`Invoice.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/Invoice.cs) · [`Order.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/Order.cs) · [`OrderStatus.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/OrderStatus.cs).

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

## Invoices & Multi-Currency Fields

| Property | Description |
|----------|-------------|
| `Id`, `InvoiceNumber`, `StoreId` | Unique ID, human-readable number (e.g. `"INV-0001"`), and optional Multi-Store scope (`null` for older orders of the first store) |
| `CustomerId`, `BasketId` | Buyer ID and originating basket ID (`null` for manual orders) |
| `BillingAddress`, `ShippingAddress` | Snapshot addresses on the invoice |
| `Channel`, `PurchaseOrder`, `DueDate` | Sales channel (default `"Online Store"`), optional PO reference, and account due date (`null` = due immediately) |
| `PricesIncludeTax`, `MarketId`, `Culture` | Gross-pricing snapshot flag (`true` when at least one line has a price with tax; each line keeps its own setting), active Market ID at checkout (when using Markets/Price Lists), and locale culture code (e.g. `"en-GB"`, `"de-DE"`) for emails and localized PDFs |
| `Tags`, `IsArchived`, `ArchivedAtUtc` | Free-form order tags (`TagsJson`, exact tag filtering + autocomplete) and archive state (`Active` / `Archived` / `All` on Orders List) |
| `CustomerNote`, `DeliveryInstructions`, `IsGift`, `GiftMessage` | Optional checkout order note, delivery instructions, and gift-mode flags (flows to emails, packing slips with automatic price hiding when `IsGift == true`, and 3PL payloads; scrubbed on GDPR erasure) |
| `UtmSource`, `UtmMedium`, `UtmCampaign`, `UtmTerm`, `UtmContent`, `ClickId`, `ReferringSite`, `LandingPage` | Marketing attribution captured on storefront arrival via signed store-scoped cookie (`Merchello.Attribution`, last-non-direct-touch semantics) onto `Basket` and copied to `Invoice` at checkout. Displayed in Backoffice Order Detail (**Marketing Attribution** card), aggregated in Analytics (**Sales breakdown** by Source / Medium, Campaign, UTM Source, and Referrer), included in GDPR DSAR exports, and scrubbed/PII-redacted on GDPR erasure |
| `SubTotal`, `Discount`, `AdjustedSubTotal`, `Tax`, `PaymentFee`, `Total` | Monetary totals in presentment (`CurrencyCode`, `CurrencySymbol`) currency (`PaymentFee` / `PaymentFeeInStoreCurrency` capture optional payment-method surcharges) |
| `StoreCurrencyCode`, `PricingExchangeRate`, `PricingExchangeRateSource`, `PricingExchangeRateTimestampUtc` | Store currency snapshot and locked **presentment-to-store** FX rate (e.g. `1.25` ⇒ `1 GBP = 1.25 USD`): invoicing divides (`storeAmount / PricingExchangeRate`); reporting multiplies (`presentmentAmount * PricingExchangeRate`) into `*InStoreCurrency` fields. Never refreshed on edit or payment |
| `Source` | Origin metadata (`InvoiceSource`) |

!!! warning
    Never charge customers from storefront display amounts—charging always uses invoice presentment totals derived from the locked `PricingExchangeRate` (or fixed `PriceListEntry` override). See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Orders, Statuses & Line Items

Each `Order` stores `Id`, `InvoiceId`, `StoreId`, `WarehouseId`, `FulfillmentType` (`ShipmentType.Parcel` default, or `ShipmentType.LocalPickup` for Click & Collect), `ShippingOptionId` (`Guid.Empty` for dynamic carriers and local pickup), `ShippingProviderKey` (e.g. `"flat-rate"`, `"fedex"`, `"ups"`, or `"local-pickup"`), `ShippingServiceCode`, `ShippingServiceName`, `ShippingServiceCategory`, `ShippingCost` (`ShippingCostInStoreCurrency`), `QuotedShippingCost`, `QuotedAt`, `DeliveryDateSurcharge`, and `Status`:

| `OrderStatus` | Value | Meaning |
|---------------|------:|---------|
| `Pending` | 0 | Created, awaiting processing |
| `AwaitingStock` | 10 | Stock reserved; awaiting inventory (backorder) |
| `ReadyToFulfill` | 20 | Stock available, ready for warehouse picking |
| `Processing` | 30 | Picking and packing in progress |
| `PartiallyShipped` | 40 | Some items shipped |
| `Shipped` | 50 | All items shipped |
| `Completed` | 60 | Delivered to customer |
| `Cancelled` | 70 | Cancelled |
| `OnHold` | 80 | Paused (payment issue, fraud/manual review, or a short post-purchase offer window). Shipment changes, 3PL updates, and payments never end a hold you placed; use **Release hold** on the order. See [Orders on Hold](order-holds.md) |
| `FulfilmentFailed` | 90 | 3PL submission failed after max retries |

Statuses transition automatically from shipment activity ([Shipments](../shipping/shipments.md)) or via `IInvoiceService.UpdateOrderStatusAsync()`. Custom sub-statuses layer alongside `OrderStatus` ([Custom Statuses & Documents](custom-statuses-and-documents.md)).

**Line Items:** `Sku`, `Name`, `ProductId` (`null` for custom/manual items), `LineItemType` (`Product`, `Custom`, `Shipping`, `Discount`, `Addon`, `GiftCard`, `PaymentFee`), `Quantity`, `Amount`, `Cost`, `OriginalAmount` (each with `*InStoreCurrency`), `IsTaxable`, `TaxRate`, `TaxGroupId` (preserved from `ProductRoot.TaxGroupId`), `DependantLineItemSku`, and `ExtendedData`.

## Invoice Source Tracking

Preserve [`Invoice.Source`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/InvoiceSource.cs) in every invoice-creating flow using [`Constants.InvoiceSources`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs) (prefer `Draft` over legacy alias `Manual`):

| Property | Description |
|----------|-------------|
| `Type` | `"web"`, `"ucp"`, `"api"`, `"pos"`, `"draft"` (legacy `"manual"`), `"mobile"`, `"import"`, `"other"` |
| `DisplayName`, `SourceId`, `SourceName` | Human label (e.g. `"Online Store"`, `"Point of Sale"`) and source instance ID/label |
| `ProtocolVersion`, `ProfileUri`, `SessionId` | External protocol metadata (e.g. UCP) and originating basket/session/POS ID |
| `Metadata`, `RecordedAtUtc` | Extra `Dictionary<string, object>` and UTC timestamp |

## Querying, Cancelling & Soft Deleting

```csharp
var result = await invoiceService.QueryInvoices(new InvoiceQueryParameters
{
    CurrentPage = 1, AmountPerPage = 25,
    CustomerId = customerId, SourceType = Constants.InvoiceSources.Web,
    PaymentStatusFilter = InvoicePaymentStatusFilter.Unpaid, Search = "INV-0042"
}, ct);
```

`InvoiceQueryParameters` also supports: `Channel`, `DateFrom`/`DateTo`, `Search` (invoice number, `PurchaseOrder`, and—when `CanSearchCustomerEmail` is `true`—billing/shipping name, postcode, and email; set `CanSearchCustomerEmail = false` to restrict search to non-PII `InvoiceNumber` and `PurchaseOrder` for callers lacking `Merchello.Customers.Read`), `FulfillmentStatusFilter`, `CancellationStatusFilter` (default `All`), `ArchiveStatusFilter` (default `Active`: `Active`, `Archived`, `All`), `Tag`, `CustomOrderStatusId`, `WarehouseId`, `PaymentProviderAlias`, `CurrencyCode`, `IncludeDeleted` (default `false`), `OrderBy` (default `DateDesc`), and `NoTracking` (default `true`).

### Order Ops Cockpit (`IOrderOpsService`)

From **Merchello → Sales → Orders** and **Order Detail** (or programmatically via `IOrderOpsService` / `OrdersApiController` under `/umbraco/api/v1`), staff can:

- **Filter & Tag:** Filter across date range, custom order status, channel, source, warehouse, payment provider, currency, exact tag match (via clickable tag chips or autocomplete), and archive status (`Active` / `Archived` / `All`).
- **Single-Order Ops REST Routes:** `GET /orders/tags`, `PUT /orders/{invoiceId}/tags`, `PUT /orders/{invoiceId}/archive`, `GET /orders/{invoiceId}/email-deliveries`, `POST /orders/{invoiceId}/resend-email`, `POST /orders/{invoiceId}/duplicate` (duplicates into a pre-populated editable [Draft Order](draft-orders-and-quotes.md)).
- **Bulk Actions (up to 200 orders/batch):** `POST /orders/bulk/tags`, `POST /orders/bulk/archive`, `POST /orders/bulk/fulfill`, `POST /orders/bulk/capture`, `POST /orders/bulk/custom-status`, and `POST /orders/bulk/cancel` — honoring granular RBAC policies and active store scope.
- **Order Detail Ops:** View aggregated outbound email delivery logs (`Invoice`, `Order`, `Shipment`, `Payment`, `Return`) inline in the order timeline, manually **Resend Email** (Order Confirmation, Invoice/Receipt, or Shipping Confirmation with optional recipient override), and **Duplicate Order**.

- **Cancellation:** Call `IInvoiceService.CancelInvoiceAsync()` or `CancelOrderAsync()`—never mutate `IsCancelled` directly. Services release reserved stock, transition unfulfilled orders, log audit notes, and populate `IsCancelled`, `DateCancelled`, `CancellationReason`, and `CancelledBy`.
- **Soft deletion:** Call `IInvoiceService.SoftDeleteInvoicesAsync()` (`IsDeleted = true`, `DateDeleted`). Excluded by default unless `IncludeDeleted = true`. An order that still has the customer's money is not deleted.

### Orders that cannot be deleted yet

Merchello keeps an order when deleting it would hide money. The message says what to do first:

| The order has | Do this first |
| --- | --- |
| A payment that was not refunded | Refund it. For a test order, a mistake, or money you gave back yourself, choose a manual refund, which only records it |
| An authorized payment | Void it. If the payment provider no longer accepts that, confirm that you voided it yourself |
| A payment link that the provider did not close | Close it at the provider, then choose **I Closed This Link** on the order |

A fully refunded order can be deleted. When you delete several orders at once, Merchello deletes the ones it can and names the others.

If a customer's payment still arrives for a deleted order, the order comes back as cancelled, with the payment and a note, so that you can refund it.

In code, cast `IInvoiceService` to `IInvoiceDeletionService` and call `DeleteInvoicesAsync()` to get the reasons. `POST /umbraco/api/v1/orders/delete` returns them as `refused`.

## Next Steps

- [Invoice Editing](invoice-editing.md) · [Draft Orders & Quotes](draft-orders-and-quotes.md) · [Manual Orders](manual-orders.md) · [Customer Statements](statements.md)
- [Custom Statuses & Documents](custom-statuses-and-documents.md) · [Payment System Overview](../payments/payment-system-overview.md) · [Refunds](../payments/refunds.md) · [Shipments](../shipping/shipments.md)
