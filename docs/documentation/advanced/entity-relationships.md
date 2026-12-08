---
description: Complete MerchelloDbContext entity map covering all 53 DbSets, Invoice-Order-Shipment relationships, stock lifecycle, and scaffolded planned tables.
---

# Entity Relationships

`MerchelloDbContext` registers 53 `DbSet<T>` tables across Merchello's domains. For the full internal architecture reference, see [architecture.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/architecture.md).

## Relationship Overview

```text
Supplier ──1:M──> Warehouse ──1:M──> ShippingOption
Warehouse ──M:M──> ProductRoot (via ProductRootWarehouse, PriorityOrder)
Warehouse ──M:M──> Product (via ProductWarehouse, Stock / ReservedStock)

ProductType ──1:M──> ProductRoot
TaxGroup ──1:M──> ProductRoot
ProductRoot ──1:M──> Product (variants)
ProductRoot ──M:M──> ProductCollection (join: merchelloProductRootCollections)
ProductFilterGroup ──1:M──> ProductFilter ──M:M──> Product (join: merchelloProductFiltersProducts)

Customer ──1:M──> Invoice
Customer ──1:M──> SavedPaymentMethod
Customer ──1:M──> DownloadLink
Customer ──M:M──> CustomerSegment (via CustomerSegmentMember, manual segments)

Invoice ──1:M──> Order ──1:M──> LineItem (table: merchelloLineItems)
Order ──1:M──> Shipment (LineItems stored as JSON)
Order ──N:1──> Warehouse
Invoice ──1:M──> Payment
Invoice ──1:M──> DownloadLink

Basket (LineItems stored as JSON; optional CustomerId)
TaxGroup ──1:M──> TaxGroupRate
TaxGroup ──1:M──> ShippingTaxOverride (optional FK, SetNull on delete)
Discount ──1:M──> DiscountUsage
UpsellRule ──1:M──> UpsellEvent
ProductSyncRun ──1:M──> ProductSyncIssue
```

## Core Entities by Domain

### Products, Feeds & Sync

| Entity | Purpose |
| --- | --- |
| `ProductRoot` | Parent product: name, URL, `TaxGroupId`, `ProductTypeId`, `Collections`, `DefaultPackageConfigurations`, `AllowExternalCarrierShipping`, optional Element Type JSON, digital `ExtendedData`, and JSON-serialized `ProductOptions`. |
| `Product` | Purchasable variant (SKU, price, COGS, `HsCode`, optional package overrides). A root with no variant options has one default `Product`. |
| `ProductType` | Categorization (`1:M` to `ProductRoot`). |
| `ProductCollection` | Merchandising groups (`M:M` with `ProductRoot`). |
| `ProductFilterGroup` / `ProductFilter` | Faceted browsing (`1:M` group-to-filter; `M:M` between `ProductFilter` and `Product` variants). |
| `ProductFeed` | Google Shopping product and promotion XML feed configuration. |
| `ProductSyncRun` / `ProductSyncIssue` | Queued CSV import/export runs and per-row validation/processing issues. |

### Warehouses, Inventory & Suppliers

| Entity | Purpose |
| --- | --- |
| `Supplier` | Vendor/supplier (`1:M` to `Warehouse`, optional `DefaultFulfilmentProviderConfigurationId`). Custom vendor grouping strategies may also read `ProductRoot.ExtendedData["VendorId"]`. |
| `Warehouse` | Physical stock location and shipping origin (`ServiceRegions`, `ShippingOptions`, per-provider configs, optional `FulfilmentProviderConfigurationId`). |
| `ProductRootWarehouse` | Links `ProductRoot` to `Warehouse` with `PriorityOrder` for warehouse selection. |
| `ProductWarehouse` | Links `Product` (variant) to `Warehouse` with `Stock`, `ReservedStock`, `TrackStock`, `ReorderPoint`, `ReorderQuantity`, and `RowVersion` (optimistic concurrency). |

Tracked stock lifecycle (`TrackStock = true`):
1. **Reserve** on order creation: `ReservedStock += qty` (when `Stock - ReservedStock >= qty`)
2. **Allocate** on shipment: `Stock -= qty`, `ReservedStock -= qty`
3. **Release** on cancellation: `ReservedStock -= qty`

### Customers & Checkout

| Entity | Purpose |
| --- | --- |
| `Customer` | Buyer linked to Umbraco members via `MemberKey`; stores email, name, marketing opt-in, and B2B account terms/credit limit. |
| `CustomerSegment` / `CustomerSegmentMember` | Manual (explicit join rows) or automated (criteria JSON) customer segments. |
| `Basket` | Shopping cart storing addresses, store-currency totals, concurrency stamp, and JSON-serialized `LineItems`. |
| `AbandonedCheckout` | Tracks baskets that entered checkout without completing and drives 3-stage recovery emails. |

### Accounting, Payments, Shipping & Tax

| Entity | Purpose |
| --- | --- |
| `Invoice` | Financial record linking `Customer`, `Orders`, and `Payments`; stores owned billing/shipping addresses, presentment & `*InStoreCurrency` totals, locked exchange rate, and `Invoice.Source`. |
| `Order` | Fulfilment unit within an invoice (`N:1` to `Warehouse`); owns `LineItems`, `Shipments`, shipping provider/service metadata, and fulfilment provider state. |
| `LineItem` | Polymorphic item in `merchelloLineItems` (FK to `Order`), or JSON-serialized on `Basket` and `Shipment`. `LineItemType` values: `Product`, `Custom`, `Shipping`, `Discount`, `Addon`. |
| `Payment` | Payment or refund transaction on an invoice (`IdempotencyKey`, `WebhookEventId`, risk score). Aggregate status is computed synchronously via `IPaymentService.CalculatePaymentStatus()`. |
| `SavedPaymentMethod` | Tokenized customer payment methods (vaulted cards/accounts). |
| `ShippingOption` | Configured shipping method linked to a `Warehouse` and provider (`ProviderKey`). |
| `Shipment` | Physical shipment against an `Order` (`N:1` to `Warehouse`) with tracking fields and JSON-serialized `LineItems` for partial fulfilment. |
| `TaxGroup` / `TaxGroupRate` | Tax classifications and country/region rate overrides. |
| `ShippingTaxOverride` | Country/region shipping tax overrides (`ShippingTaxGroupId = null` forces `NotTaxed`). |

### Providers, Fulfilment, Marketing & Platform

| Entity | Purpose |
| --- | --- |
| `ProviderConfiguration` | Consolidated table (`ProviderType` discriminator) for 6 provider types: `Shipping`, `Payment`, `Fulfilment`, `Tax`, `ExchangeRate`, and `AddressLookup`. |
| `FulfilmentSyncLog` / `FulfilmentWebhookLog` | 3PL sync history and inbound webhook deduplication. |
| `Discount` / `DiscountUsage` | Discount rules (JSON target/eligibility/BXGY/free-shipping configs) and usage tracking. |
| `UpsellRule` / `UpsellEvent` | Upsell/cross-sell rules and impression/conversion analytics. |
| `DownloadLink` | HMAC-signed digital download links linked to `Invoice`, `LineItem`, and `Customer`. |
| `WebhookSubscription` | Configured outbound webhook endpoints and topic subscriptions. |
| `EmailConfiguration` | Maps notification topics (e.g., `order.created`) to Razor/MJML templates, `{{token}}` expressions, and attachment aliases (SMTP transport uses Umbraco's `IEmailSender`). |
| `OutboundDelivery` | Unified retry queue for webhooks (`DeliveryType.Webhook`) and emails (`DeliveryType.Email`). |
| `SigningKey` | ES256 cryptographic keys for UCP protocol webhook and HTTP message signing. |
| `ProtocolSession` | Durable UCP / commerce protocol checkout and cart session state persisted across restarts. |
| `ProtocolIdempotencyRecord` | Durable idempotency keys and cached responses for UCP protocol mutations. |
| `MerchelloStore` | Persisted store-scoped merchant configuration (single source of truth for Backoffice **Merchello > Settings**). |

## The Invoice–Order–Shipment Flow

```text
Invoice (financial record, rate locked)
  ├── Order 1 (Warehouse A)
  │     ├── LineItem (Product X, qty 2)
  │     ├── LineItem (Shipping)
  │     ├── Shipment 1 ──> LineItem (Product X, qty 1)  [partial]
  │     └── Shipment 2 ──> LineItem (Product X, qty 1)  [remaining]
  ├── Order 2 (Warehouse B)
  │     ├── LineItem (Product Y, qty 1)
  │     ├── LineItem (Discount, -5.00)
  │     └── Shipment 1 ──> LineItem (Product Y, qty 1)
  ├── Payment 1 (card, success)
  └── Payment 2 (partial refund, negative amount)
```

- One invoice splits into **multiple orders** when items ship from different warehouses or grouping partitions.
- One order supports **multiple shipments** for partial fulfilment.
- Line items are **copied** (never shared) across basket, order, and shipment via `LineItemFactory`; discounts scale proportionally across split orders as `LineItemType.Discount` rows.

## Roadmap Entities (Schema Reserved)

These tables and models exist in `MerchelloDbContext` for upcoming workflows (see [Roadmap & Shipped Features](../planned/planned-features.md)):

| Entity | Purpose |
| --- | --- |
| `AuditTrailEntry` | General administrative audit trail entries. |
| `Return` / `ReturnLineItem` / `ReturnReason` | Returns / RMA workflow. |

> **Shipped in v2:** `CustomerAddress`, `GiftCard`, `GiftCardTransaction`, `DraftOrder`, `Subscription`, `SubscriptionInvoice`, `StoreDomain`, `Market`, `PriceList`, `PriceListEntry`, `ProductBundleComponent`, `SearchProviderSetting`, `CustomOrderStatus`, `DocumentTemplate`, and all localization translation tables have full services, factories, Backoffice UIs, and APIs.

## Key File

`src/Merchello.Core/Data/Context/MerchelloDbContext.cs` registers all 86 `DbSet<T>` properties and applies `IEntityTypeConfiguration<T>` mappings via `modelBuilder.ApplyConfigurationsFromAssembly()` from each feature's `Mapping/` folder.

## Related Guides

- [Factories Reference](factories.md)
- [Umbraco EF Core Notes](umbraco-ef-core.md)
- [Planned Features](../planned/planned-features.md)
