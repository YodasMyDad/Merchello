---
description: Complete MerchelloDbContext entity map covering all 99 DbSets (101 database tables) across catalog, reviews, SEO, multi-store, pricing, localization, commerce, returns, subscriptions, DataSync, MCP, and platform security.
---

# Entity Relationships

`MerchelloDbContext` (`src/Merchello.Core/Data/Context/MerchelloDbContext.cs`) registers **99 `DbSet<T>` properties** (backing **101 database tables** including EF implicit join tables) across Merchello's domains and applies `IEntityTypeConfiguration<T>` mappings via `modelBuilder.ApplyConfigurationsFromAssembly()`. See [docs/internal/architecture.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/architecture.md) for full internal schema notes.

## Relationship Overview

```text
MerchelloStore ──1:M──> MerchelloStoreDomain | MerchelloStoreProduct | MerchelloStoreWarehouse
Market ──1:M──> MarketCountry; PriceList ──1:M──> PriceListEntry | PriceListAssignment

Supplier ──1:M──> Warehouse ──1:M──> ShippingOption
Warehouse ──M:M──> ProductRoot (ProductRootWarehouse, PriorityOrder)
Warehouse ──M:M──> Product (ProductWarehouse: Stock/ReservedStock/RowVersion) ──1:M──> InventoryMovement

ProductType / TaxGroup ──1:M──> ProductRoot ──1:M──> Product (variants) | ProductBundleComponent | ProductReview | ProductUrlHistory
ProductRoot ──M:M──> ProductCollection (ProductRootCollection) | ProductTag (ProductRootTag) | SellingPlanGroup (ProductRootSellingPlanGroup)
ProductFilterGroup ──1:M──> ProductFilter ──M:M──> Product
ProductReview ──1:M──> ReviewVote; SellingPlanGroup ──1:M──> SellingPlan

Customer ──1:M──> Invoice | CustomerAddress | SavedPaymentMethod | DownloadLink | Subscription | Return | BackInStockSubscription
Customer ──M:M──> CustomerSegment (CustomerSegmentMember)

Invoice ──1:M──> Order ──1:M──> LineItem (merchelloLineItems) | Shipment (JSON LineItems)
Invoice ──1:M──> Payment | DownloadLink | ReviewInvitation | Return ──1:M──> ReturnLineItem; Order ──N:1──> Warehouse
DraftOrder ──1:M──> DraftOrderLineItem; GiftCard ──1:M──> GiftCardTransaction
Subscription ──1:M──> SubscriptionInvoice

TaxGroup ──1:M──> TaxGroupRate | ShippingTaxOverride (optional FK, SetNull)
Discount ──1:M──> DiscountUsage | DiscountCouponCode; UpsellRule ──1:M──> UpsellEvent
ProductSyncRun ──1:M──> ProductSyncIssue
DataSyncSession ──1:M──> DataSyncRun ──1:M──> DataSyncRunRecord | DataSyncIssue
```

## Core Entities by Domain (99 `DbSet<T>` Properties)

### Catalog, Bundles, Reviews, SEO, Feeds, Search & Sync (24)

| Entity | Purpose |
| --- | --- |
| `ProductRoot` (`RootProducts`) | Parent product: name, URL, `TaxGroupId`, `ProductTypeId`, `Collections`, `DefaultPackageConfigurations`, `AllowExternalCarrierShipping`, Element Type JSON, digital `ExtendedData`, JSON `ProductOptions`, publish/unpublish and sale schedules. |
| `Product` | Purchasable variant (SKU, price, COGS, `HsCode`, package overrides). Roots without variant options have one default `Product`. |
| `ProductBundleComponent` | Links bundle `ProductRoot` to component variants/quantities for dynamic floor-stock and exploded fulfilment. |
| `ProductType`, `ProductCollection`, `ProductRootCollection` | Categorization (`1:M`), manual & automated (Smart) collections, and explicit membership join table (`merchelloProductRootCollections`). |
| `ProductTag`, `ProductRootTag` | Reusable store-scoped catalog tags and product-to-tag join rows. |
| `ProductFilterGroup`, `ProductFilter` | Faceted browsing (`1:M` group-to-filter; `M:M` with `Product` variants). |
| `ProductReview`, `ReviewInvitation`, `ReviewVote` | Verified/guest product reviews (moderation status, merchant replies, JSON photos), post-purchase hashed-token review invitations, and deduplicated helpfulness votes (3 tables). |
| `UrlRedirect`, `ProductUrlHistory` | Explicit store-scoped 301/302 URL redirects and immutable `Pending` product/translation slug change audit rows (2 tables). |
| `ProductFeed` | Multi-channel Google Shopping (XML + Promotions), OpenAI, and social (Meta, TikTok, Pinterest) feed configuration. |
| `SearchProviderSetting` | Active pluggable search provider (`Database`, `Lucene`, or `Umbraco Search`) configuration. |
| `ProductSyncRun`, `ProductSyncIssue` | Legacy Shopify CSV import/export runs and per-row issues. |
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
| `Warehouse` | Physical storage/dispatch origin and Click & Collect pickup location (`ServiceRegions`, `ShippingOptions`, `ProviderConfigs`, optional `FulfilmentProviderConfigurationId`). |
| `ProductRootWarehouse` | Links `ProductRoot` to `Warehouse` with `PriorityOrder`. |
| `ProductWarehouse` | Variant stock per warehouse (`Stock`, `ReservedStock`, `TrackStock`, `ReorderPoint`, `ReorderQuantity`, auto-rotated `RowVersion` concurrency token). |
| `InventoryMovement` | Immutable stock audit ledger (reserve, allocate, release, manual adjustments, transfers). |

Tracked stock lifecycle (`TrackStock = true`): **Reserve** (`ReservedStock += qty`) → **Allocate** on shipment (`Stock -= qty`, `ReservedStock -= qty`) → **Release** on cancellation (`ReservedStock -= qty`).

### Customers, Checkout, Waitlist & Marketing (13)

| Entity | Purpose |
| --- | --- |
| `Customer`, `CustomerAddress` | Buyer linked via Umbraco `MemberKey` (B2B terms, `TaxExempt`, anonymization flag) and saved billing/shipping address book. |
| `CustomerSegment`, `CustomerSegmentMember` | Manual join rows or automated criteria-JSON customer segments. |
| `Basket`, `AbandonedCheckout` | Store-currency cart (auto-rotated `ConcurrencyStamp`, JSON `LineItems`, fixed price-list overrides) and 3-stage recovery tracking. |
| `Discount`, `DiscountUsage`, `DiscountCouponCode` | Composable discounts (JSON rules/BXGY/free-shipping), usage logs, and generated bulk coupon pools. |
| `UpsellRule`, `UpsellEvent` | Upsell/cross-sell rules (incl. auto-add & post-purchase) and impression/conversion events. |
| `DownloadLink` | HMAC-signed digital download links tied to `Invoice`, `LineItem`, and `Customer`. |
| `BackInStockSubscription` | Customer/guest "Notify Me" waitlist subscriptions per variant and store (`Pending`, `Notified`, `Unsubscribed`, `Expired`). |

### Accounting, Orders, Returns, Payments, Shipping & Tax (24)

| Entity | Purpose |
| --- | --- |
| `Invoice` | Financial record linking `Customer`, `Orders`, `Payments`, `Returns`; owned billing/shipping addresses, presentment & `*InStoreCurrency` totals, locked `PricingExchangeRate`, `Invoice.Source`, attribution metadata. |
| `Order`, `LineItem`, `Shipment` | Fulfilment unit per warehouse (`N:1 Warehouse`), polymorphic `LineItem` (`Product = 0`, `Custom = 1`, `Shipping = 2`, `Discount = 3`, `Addon = 4`, `GiftCard = 5`, `PaymentFee = 50`), and partial/full shipments (JSON `LineItems`, auto-rotated `RowVersion`). |
| `CustomOrderStatus`, `DocumentTemplate` | Merchant order sub-statuses mapped to core states and printable/exportable PDF/CSV/XML document templates. |
| `Return`, `ReturnLineItem`, `ReturnReason` | Full Returns/RMA workflow (`Requested → Approved → InTransit → Received → Completed`, auto-rotated `ConcurrencyStamp`), per-item refund/exchange quantities, and configurable store return reasons (3 tables). |
| `Payment`, `SavedPaymentMethod` | Payment/refund ledger (`IdempotencyKey`, `WebhookEventId`; status via sync `IPaymentService.CalculatePaymentStatus()`) and vaulted tokens. |
| `DraftOrder`, `DraftOrderLineItem` | B2B draft orders/quotes with timed inventory holds and tokenized `/checkout/draft/{token}` payment links. |
| `GiftCard`, `GiftCardTransaction` | Issued/purchased gift cards and store credit (hashed PIN, balance, expiry, auto-rotated `ConcurrencyStamp`) and immutable ledger transactions. |
| `Subscription`, `SubscriptionInvoice`, `SellingPlanGroup`, `SellingPlan`, `ProductRootSellingPlanGroup` | Multi-gateway recurring subscriptions (`Stripe`, `PayPal`, `Braintree`), renewal invoices, and Subscribe & Save selling plan groups/plans/product assignments (5 tables). |
| `ShippingOption`, `TaxGroup`, `TaxGroupRate`, `ShippingTaxOverride` | Warehouse flat-rate shipping methods, tax classifications/rates, and regional shipping tax overrides (`ShippingTaxGroupId = null` forces `NotTaxed`). |

### Providers, Delivery, Protocols, MCP & Platform Security (17)

| Entity | Purpose |
| --- | --- |
| `ProviderConfiguration` | TPH table (`ProviderType` discriminator, paired filtered unique indexes on `StoreId`) for `Payment`, `Shipping`, `Tax`, `Fulfilment`, `ExchangeRate`, `AddressLookup`, and `Review`. |
| `FulfilmentSyncLog`, `FulfilmentWebhookLog` | 3PL sync history and inbound webhook deduplication. |
| `WebhookSubscription`, `EmailConfiguration`, `OutboundDelivery` | Outbound webhook subscriptions (with circuit-breaker failure counters), topic-to-MJML email mappings, and unified retry queue (`DeliveryType`: `Webhook=0`, `Email=1`, `UcpWebhook=2`). |
| `SigningKey`, `ProtocolSession`, `ProtocolIdempotencyRecord` | UCP ES256 keys, durable protocol sessions (auto-rotated `ConcurrencyStamp`), and idempotency records. |
| `McpOAuthClient`, `McpOAuthAuthorizeRequest`, `McpOAuthAuthorizationCode`, `McpOAuthGrant`, `McpApiKey`, `McpActionProposal` | Built-in OAuth 2.1 + PKCE MCP server state, scoped API keys, and human-reviewed guarded action proposals (6 tables). |
| `AuditTrailEntry`, `CommerceApiKey` | Append-only store-scoped Compliance Audit Trail (55 domain notifications + MCP/GDPR/Merge/Activation, CSV/JSON/PDF export) and salted HMAC-SHA256 Scoped M2M Admin API Keys (`mk_live_*`). |

## Auto-Rotated Concurrency Tokens (`MERCH044`)

Because SQLite lacks SQL Server's native `rowversion` trigger, `MerchelloDbContext.UpdateConcurrencyTokens()` automatically rotates every `.IsConcurrencyToken()` property on `Added`/`Modified` entities inside `SaveChanges` / `SaveChangesAsync` (enforced across all mappings by Roslyn analyzer `MERCH044`):

| Entity | Concurrency Property | Type |
| --- | --- | --- |
| `ProductWarehouse` | `RowVersion` | `byte[]` (16-byte GUID) |
| `Shipment` | `RowVersion` | `byte[]` (16-byte GUID) |
| `Basket` | `ConcurrencyStamp` | `string` (GUID) |
| `ProtocolSession` | `ConcurrencyStamp` | `string` (`Guid.NewGuid().ToString("N")`) |
| `GiftCard` | `ConcurrencyStamp` | `string` (`Guid.NewGuid().ToString("N")`) |
| `Return` | `ConcurrencyStamp` | `string` (`Guid.NewGuid().ToString("N")`) |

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
