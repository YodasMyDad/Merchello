---
description: Complete MerchelloDbContext entity map covering all 86 DbSets across catalog, multi-store, pricing, localization, commerce, DataSync, MCP, and scaffolded post-parity 4.x+ tables.
---

# Entity Relationships

`MerchelloDbContext` (`src/Merchello.Core/Data/Context/MerchelloDbContext.cs`) registers **86 `DbSet<T>` tables** across Merchello's domains and applies `IEntityTypeConfiguration<T>` mappings via `modelBuilder.ApplyConfigurationsFromAssembly()`. See [docs/internal/architecture.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/architecture.md) for full internal schema notes.

## Relationship Overview

```text
MerchelloStore ──1:M──> MerchelloStoreDomain | MerchelloStoreProduct | MerchelloStoreWarehouse
Market ──1:M──> MarketCountry; PriceList ──1:M──> PriceListEntry | PriceListAssignment

Supplier ──1:M──> Warehouse ──1:M──> ShippingOption
Warehouse ──M:M──> ProductRoot (ProductRootWarehouse, PriorityOrder)
Warehouse ──M:M──> Product (ProductWarehouse: Stock/ReservedStock/RowVersion) ──1:M──> InventoryMovement

ProductType / TaxGroup ──1:M──> ProductRoot ──1:M──> Product (variants) | ProductBundleComponent
ProductRoot ──M:M──> ProductCollection; ProductFilterGroup ──1:M──> ProductFilter ──M:M──> Product

Customer ──1:M──> Invoice | CustomerAddress | SavedPaymentMethod | DownloadLink | Subscription
Customer ──M:M──> CustomerSegment (CustomerSegmentMember)

Invoice ──1:M──> Order ──1:M──> LineItem (merchelloLineItems) | Shipment (JSON LineItems)
Invoice ──1:M──> Payment | DownloadLink; Order ──N:1──> Warehouse
DraftOrder ──1:M──> DraftOrderLineItem; GiftCard ──1:M──> GiftCardTransaction
Subscription ──1:M──> SubscriptionInvoice

TaxGroup ──1:M──> TaxGroupRate | ShippingTaxOverride (optional FK, SetNull)
Discount ──1:M──> DiscountUsage | DiscountCouponCode; UpsellRule ──1:M──> UpsellEvent
ProductSyncRun ──1:M──> ProductSyncIssue
DataSyncSession ──1:M──> DataSyncRun ──1:M──> DataSyncRunRecord | DataSyncIssue
```

## Core Entities by Domain (86 `DbSet<T>` Tables)

### Catalog, Bundles, Feeds, Search &amp; Sync (16)

| Entity | Purpose |
| --- | --- |
| `ProductRoot` (`RootProducts`) | Parent product: name, URL, `TaxGroupId`, `ProductTypeId`, `Collections`, `DefaultPackageConfigurations`, `AllowExternalCarrierShipping`, Element Type JSON, digital `ExtendedData`, JSON `ProductOptions`, publish/unpublish schedule. |
| `Product` | Purchasable variant (SKU, price, COGS, `HsCode`, package overrides). Roots without variant options have one default `Product`. |
| `ProductBundleComponent` | Links bundle `ProductRoot` to component variants/quantities for dynamic floor-stock and exploded fulfilment. |
| `ProductType` / `ProductCollection` | Categorization (`1:M`) and merchandising groups (`M:M` via `merchelloProductRootCollections`). |
| `ProductFilterGroup` / `ProductFilter` | Faceted browsing (`1:M` group-to-filter; `M:M` with `Product` variants). |
| `ProductFeed` | Google Shopping XML/Promotions & OpenAI product feed configuration. |
| `SearchProviderSetting` | Active pluggable search provider (`Database` / `Lucene`) configuration. |
| `ProductSyncRun` / `ProductSyncIssue` | Legacy Shopify CSV import/export runs and per-row issues. |
| `DataSyncSession`, `DataSyncRun`, `DataSyncRunRecord`, `DataSyncIssue`, `DataSyncMappingPreset` | Universal multi-entity DataSync sessions, queued runs, record outcomes, validation issues, and reusable field-mapping presets (5 tables). |

### Multi-Store, Markets, Pricing & Localization (16)

| Entity | Purpose |
| --- | --- |
| `MerchelloStore`, `MerchelloStoreDomain`, `MerchelloStoreProduct`, `MerchelloStoreWarehouse` | Multi-store settings (single source of truth for **Store Settings**), host/path domain routing, and store catalog/warehouse allow-lists (4 tables). |
| `Market`, `MarketCountry`, `PriceList`, `PriceListEntry`, `PriceListAssignment` | Regional markets, country assignments, fixed per-currency price lists, volume/variant entries, and market/segment/member-group assignments (5 tables). |
| `*Translation` (7 tables) | `ProductRootTranslation`, `ProductOptionTranslation`, `ProductOptionValueTranslation`, `ProductCollectionTranslation`, `ProductFilterTranslation`, `ShippingOptionTranslation`, `EmailConfigurationTranslation`. |

### Warehouses, Inventory & Suppliers (5)

| Entity | Purpose |
| --- | --- |
| `Supplier` | Vendor/supplier (`1:M` to `Warehouse`, `DefaultFulfilmentProviderConfigurationId`, Supplier Direct profile). |
| `Warehouse` | Physical storage/dispatch origin (`ServiceRegions`, `ShippingOptions`, `ProviderConfigs`, optional `FulfilmentProviderConfigurationId`). |
| `ProductRootWarehouse` | Links `ProductRoot` to `Warehouse` with `PriorityOrder`. |
| `ProductWarehouse` | Variant stock per warehouse (`Stock`, `ReservedStock`, `TrackStock`, `ReorderPoint`, `ReorderQuantity`, `RowVersion` concurrency token). |
| `InventoryMovement` | Immutable stock audit ledger (reserve, allocate, release, manual adjustments, transfers). |

Tracked stock lifecycle (`TrackStock = true`): **Reserve** (`ReservedStock += qty`) → **Allocate** on shipment (`Stock -= qty`, `ReservedStock -= qty`) → **Release** on cancellation (`ReservedStock -= qty`).

### Customers, Checkout & Marketing (12)

| Entity | Purpose |
| --- | --- |
| `Customer`, `CustomerAddress` | Buyer linked via Umbraco `MemberKey` (B2B terms, `TaxExempt`, anonymization flag) and saved billing/shipping address book. |
| `CustomerSegment`, `CustomerSegmentMember` | Manual join rows or automated criteria-JSON customer segments. |
| `Basket`, `AbandonedCheckout` | Store-currency cart (`ConcurrencyStamp`, JSON `LineItems`, fixed price-list overrides) and 3-stage recovery tracking. |
| `Discount`, `DiscountUsage`, `DiscountCouponCode` | Composable discounts (JSON rules/BXGY/free-shipping), usage logs, and generated bulk coupon pools. |
| `UpsellRule`, `UpsellEvent` | Upsell/cross-sell rules (incl. auto-add & post-purchase) and impression/conversion events. |
| `DownloadLink` | HMAC-signed digital download links tied to `Invoice`, `LineItem`, and `Customer`. |

### Accounting, Orders, Payments, Shipping & Tax (19)

| Entity | Purpose |
| --- | --- |
| `Invoice` | Financial record linking `Customer`, `Orders`, `Payments`; owned billing/shipping addresses, presentment & `*InStoreCurrency` totals, locked `PricingExchangeRate`, `Invoice.Source`. |
| `Order`, `LineItem`, `Shipment` | Fulfilment unit per warehouse (`N:1 Warehouse`), polymorphic `LineItem` (`Product = 0`, `Custom = 1`, `Shipping = 2`, `Discount = 3`, `Addon = 4`, `GiftCard = 5`, `PaymentFee = 50`), and partial/full shipments (JSON `LineItems`). |
| `CustomOrderStatus`, `DocumentTemplate` | Merchant order sub-statuses mapped to core states and printable/exportable PDF/CSV/XML document templates. |
| `Payment`, `SavedPaymentMethod` | Payment/refund ledger (`IdempotencyKey`, `WebhookEventId`; status via sync `IPaymentService.CalculatePaymentStatus()`) and vaulted tokens. |
| `DraftOrder`, `DraftOrderLineItem` | B2B draft orders/quotes with timed inventory holds and tokenized `/checkout/draft/{token}` payment links. |
| `GiftCard`, `GiftCardTransaction` | Issued/purchased gift cards (hashed PIN, balance, expiry) and immutable ledger transactions. |
| `Subscription`, `SubscriptionInvoice` | Multi-gateway recurring subscriptions (`Stripe`, `PayPal`, `Braintree`) and linked renewal invoices. |
| `ShippingOption`, `TaxGroup`, `TaxGroupRate`, `ShippingTaxOverride` | Warehouse flat-rate shipping methods, tax classifications/rates, and regional shipping tax overrides (`ShippingTaxGroupId = null` forces `NotTaxed`). |

### Providers, Delivery, Protocols & MCP (15)

| Entity | Purpose |
| --- | --- |
| `ProviderConfiguration` | TPH table (`ProviderType` discriminator, paired filtered unique indexes on `StoreId`) for `Payment`, `Shipping`, `Tax`, `Fulfilment`, `ExchangeRate`, and `AddressLookup`. |
| `FulfilmentSyncLog`, `FulfilmentWebhookLog` | 3PL sync history and inbound webhook deduplication. |
| `WebhookSubscription`, `EmailConfiguration`, `OutboundDelivery` | Outbound webhook subscriptions, topic-to-MJML email mappings, and unified retry queue (`DeliveryType`: `Webhook=0`, `Email=1`). |
| `SigningKey`, `ProtocolSession`, `ProtocolIdempotencyRecord` | UCP ES256 keys, durable protocol sessions (`ConcurrencyStamp`), and idempotency records. |
| `McpOAuthClient`, `McpOAuthAuthorizeRequest`, `McpOAuthAuthorizationCode`, `McpOAuthGrant`, `McpApiKey`, `McpActionProposal` | Built-in OAuth 2.1 + PKCE MCP server state, scoped API keys, and human-reviewed guarded action proposals (6 tables). |

### Audit & Post-Parity `4.x+` Scaffolded Tables (4)

| Entity | Status | Purpose |
| --- | --- | --- |
| `AuditTrailEntry` | **Active** *(UI in `4.x+`)* | Active for MCP proposals, GDPR erasure, and Customer Merge; domain-wide Backoffice viewer targets a future `4.x+` release. |
| `Return`, `ReturnLineItem`, `ReturnReason` | **Scaffolded (`4.x+`)** | Reserved schema + GDPR/GiftCard hooks for future RMA workflow (see [Roadmap](../planned/planned-features.md)). |

## The Invoice–Order–Shipment Flow

```text
Invoice (financial record, FX rate locked)
  ├── Order 1 (Warehouse A) ──> LineItems (Product, Shipping) ──> Shipment 1 (partial) + Shipment 2 (remaining)
  ├── Order 2 (Warehouse B) ──> LineItems (Product, Discount) ──> Shipment 1
  └── Payments (capture + optional partial refund as negative amount)
```

One invoice splits into multiple orders across warehouses/grouping partitions; one order supports multiple shipments. Line items are always copied (never shared) via `LineItemFactory`, and discounts scale proportionally across split orders as `LineItemType.Discount` rows.

## Related Guides

- [Factories Reference](factories.md) | [Umbraco EF Core Notes](umbraco-ef-core.md) | [Roadmap & Planned Features](../planned/planned-features.md)
