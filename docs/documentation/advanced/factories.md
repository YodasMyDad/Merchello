---
description: Reference for Merchello's 50 singleton domain entity factories registered in MerchelloBuilderExtensions.Services.cs and MerchelloBuilderExtensions.Mcp.cs, plus custom factory guidelines.
---

# Factories Reference

Merchello centralizes domain entity creation in **50 singleton domain entity factories** registered in [`MerchelloBuilderExtensions.Services.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Services.cs) and [`MerchelloBuilderExtensions.Mcp.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Mcp.cs) (plus 2 helper factories: `IFtpClientFactory`, `ISampleNotificationFactory`). Routing construction through factories guarantees sequential GUIDs, UTC timestamps, currency rounding, and testable defaults.

!!! warning "Architecture Rule"
    Never instantiate domain entities with `new Entity { ... }` directly in controllers or services (enforced by the `EntityCreationViaFactory` Roslyn analyzer). Always inject the appropriate factory.

## Registered Domain Factories (50)

| Domain | Factories |
| --- | --- |
| **Accounting & Orders (9)** | `InvoiceFactory`, `LineItemFactory`, `OrderFactory`, `PaymentFactory`, `SavedPaymentMethodFactory`, `ShipmentFactory`, `TaxGroupFactory`, `CustomOrderStatusFactory`, `DocumentTemplateFactory` |
| **Checkout, Drafts, Gift Cards & Subscriptions (5)** | `BasketFactory`, `AddressFactory`, `DraftOrderFactory`, `GiftCardFactory`, `SubscriptionFactory` |
| **Catalog, Bundles & Inventory (9)** | `ProductRootFactory`, `ProductFactory`, `ProductOptionFactory`, `ProductBundleFactory`, `ProductCollectionFactory`, `ProductFilterGroupFactory`, `ProductFilterFactory`, `ProductTypeFactory`, `InventoryMovementFactory` |
| **Feeds, Digital & Sync (9)** | `ProductFeedFactory`, `DownloadLinkFactory`, `ProductSyncRunFactory`, `ProductSyncIssueFactory`, `DataSyncSessionFactory`, `DataSyncRunFactory`, `DataSyncRunRecordFactory`, `DataSyncIssueFactory`, `DataSyncMappingPresetFactory` |
| **Multi-Store, Markets & Localization (3)** | `MerchelloStoreFactory`, `MarketFactory` *(creates `Market`, `MarketCountry`, `PriceList`, `PriceListEntry`, `PriceListAssignment`)*, `LocalizationTranslationFactory` |
| **Customers, Audit & Marketing (6)** | `CustomerFactory`, `CustomerAddressFactory`, `CustomerSegmentFactory`, `AuditTrailEntryFactory`, `DiscountFactory`, `UpsellFactory` |
| **Shipping & Operations (3)** | `ShippingOptionFactory`, `SupplierFactory`, `WarehouseFactory` |
| **Built-In MCP Server (6)** | `McpOAuthClientFactory`, `McpOAuthAuthorizeRequestFactory`, `McpOAuthAuthorizationCodeFactory`, `McpOAuthGrantFactory`, `McpApiKeyFactory`, `McpActionProposalFactory` |

## Key Factory Contracts

### `InvoiceFactory` & `LineItemFactory`

- **`InvoiceFactory`** (injects `ICurrencyService`): assigns `GuidExtensions.NewSequentialGuid`, UTC timestamps, currency symbols, and optional account due dates (`hasAccountTerms && paymentTermsDays`).
  - `CreateFromBasket(basket, invoiceNumber, billingAddress, shippingAddress, presentmentCurrency, storeCurrency, customerId, source?, hasAccountTerms = false, paymentTermsDays?, purchaseOrder?)` — defaults `Source.Type` to `Constants.InvoiceSources.Web`.
  - `CreateManual(invoiceNumber, customerId, billingAddress, shippingAddress, currencyCode, subTotal, tax, total, authorName?, authorId?, hasAccountTerms = false, paymentTermsDays?)` — rounds via `ICurrencyService`, logs an internal note, sets `Source.Type` to `Constants.InvoiceSources.Draft`.
- **`LineItemFactory`** (injects `ICurrencyService`; unwraps `JsonElement` internally on `ExtendedData`):

| Method | Static? | Purpose |
| --- | --- | --- |
| `CreateFromProduct(product, quantity)` | No | Basket product line item; preserves `TaxGroupId` and default `TaxRate` from `ProductRoot`. |
| `CreateAutoAddProductLineItem(productId, name, sku, amount, extendedData?)` | No | Auto-add upsell line item (`Quantity = 1`). |
| `CreateAddonForBasket(product, option, value, dependantLineItemSku, parentLineItemId, quantity)` | No | Add-on linked via `DependantLineItemSku` and `ExtendedData["ParentLineItemId"]`; preserves `TaxGroupId` and `CostAdjustment`. |
| `CreateShippingLineItem(name, amount)` | No | Non-taxable shipping cost line item (`Quantity = 1`). |
| `CreateForOrder(basketLineItem, allocatedQuantity, allocatedAmount, cost = 0)` | No | Copies a basket line item to an order for multi-warehouse splits. |
| `CreateAddonForOrder(addonItem, quantity, amount)` | No | Copies an add-on to an order, unwrapping `ExtendedData["CostAdjustment"]`. |
| `CreateDiscountForOrder(discountItem, allocatedQuantity, originalQuantity, convertedAmount, currencyCode)` | No | Scales and rounds a discount proportionally across split orders. |
| `CreateForShipment(source, quantity)` | No | Copies an order line item for partial or full shipments. |
| `CreateDiscountLineItem(name, sku, amount, dependantLineItemSku?, orderId?, extendedData?)` | No | General discount line item (negative `amount`, `Quantity = 1`). |
| `CreateShipmentTrackingLineItem` / `CreateCustomLineItem` / `CreateVirtualForPreview` / `CreateProductForOrderEdit` / `CreateAddonForOrderEdit` | **Yes** | Static helpers for shipment tracking references, manual custom items, preview simulation, and invoice-edit additions. |

### Other Frequently Used Factories

| Factory | Key Methods | Important Behavior |
| --- | --- | --- |
| `OrderFactory` | `Create(invoiceId / invoice, warehouseId, shippingOptionId, shippingCost, shippingCostInStoreCurrency, status)` | Populates sequential GUID and multi-currency shipping fields. |
| `PaymentFactory` | `CreatePayment`, `CreateManualPayment`, `CreateRefund`, `CreateManualRefund` | Computes `AmountInStoreCurrency` via `ICurrencyService`; stores refunds as negative amounts. |
| `SavedPaymentMethodFactory` | `CreateFromVaultConfirmation`, `CreateFromCheckout` | Formats brand display labels and consent metadata. |
| `BasketFactory` / `AddressFactory` | `Create(customerId?, currencyCode, currencySymbol)` / `CreateCountryOnly`, `CreateAddress`, `CreateFromFormData` | Builds guest/member carts and owned `Address` + `CountyState` (`RegionCode`). |
| `DraftOrderFactory` / `GiftCardFactory` / `SubscriptionFactory` | `Create`, `CreateLineItem` / `Create`, `CreateTransaction` / `Create`, `CreateInvoice` | Initializes draft order tokens, hashed gift card PINs/transactions, and recurring subscription schedules. |
| `ProductRootFactory` / `ProductFactory` | `Create(...)` overloads | `ProductFactory` injects `SlugHelper` for variant slugs; `ProductOptionFactory` exposes `CreateEmpty()` / `CreateEmptyValue()`. |
| `ProductBundleFactory` / `InventoryMovementFactory` | `CreateComponent(...)` / `Create(...)` | Creates bundle component links and immutable stock ledger entries. |
| `CustomerFactory` / `CustomerAddressFactory` / `CustomerSegmentFactory` | `CreateFromEmail`, `Create(CreateCustomerParameters)` / `Create` / `Create`, `CreateMember` | `CreateFromEmail` splits billing name into `FirstName`/`LastName`. |
| `DiscountFactory` / `UpsellFactory` | `Create`, `CreateTargetRule`, `CreateEligibilityRule`, `CreateBuyXGetYConfig`, `CreateFreeShippingConfig` / `Create`, `CreateTriggerRule`, `CreateRecommendationRule` | Sets `Scheduled` when `StartsAt > UtcNow`, else `Active` (or `Draft` for upsells). |
| `DownloadLinkFactory` | `Create(CreateDownloadLinkParameters)` | Generates HMAC-SHA256 tokens (requires `DownloadTokenSecret` >= 32 chars); defaults to `DefaultDownloadLinkExpiryDays` (`30`) and `DefaultMaxDownloadsPerLink` (`0`). |
| `MerchelloStoreFactory` / `MarketFactory` / `LocalizationTranslationFactory` | `CreateStore`, `CreateDomain` / `CreateMarket`, `CreatePriceList`, `CreatePriceListEntry`, `CreatePriceListAssignment` / `Create*Translation` | Multi-store, market/price-list, and 7-table translation entities. |
| `CustomOrderStatusFactory` / `DocumentTemplateFactory` / `AuditTrailEntryFactory` | `Create(...)` | Custom order sub-statuses, PDF/CSV/XML templates, and compliance audit entries. |
| `ProductFeedFactory` / `ProductSync*` / `DataSync*` | `Create(...)`, `CreateImportRun`, `CreateExportRun` | Feed definitions, legacy CSV runs, and universal DataSync sessions/runs/records/issues/presets. |
| `ShipmentFactory` / `ShippingOptionFactory` / `TaxGroupFactory` / `SupplierFactory` / `WarehouseFactory` | `Create(...)` | `ShippingOptionFactory` defaults `ProviderKey` to `"flat-rate"`; `ShipmentFactory` copies order delivery-date flags. |
| `Mcp*Factory` (6) | `Create(...)` | OAuth 2.1 clients, authorize requests, PKCE codes, grants, scoped API keys, and guarded action proposals. |

## Creating Custom Factories

Place custom factories under `{Feature}/Factories/`, register as singletons, inject dependencies via primary constructors, and assign `GuidExtensions.NewSequentialGuid` + `DateTime.UtcNow`:

```csharp
public class MyWidgetFactory(ICurrencyService currencyService)
{
    public Widget Create(string name, decimal price, string currencyCode) => new()
    {
        Id = GuidExtensions.NewSequentialGuid,
        Name = name,
        Price = currencyService.Round(price, currencyCode),
        DateCreated = DateTime.UtcNow,
        DateUpdated = DateTime.UtcNow
    };
}
```

## Related Guides

- [Entity Relationships](entity-relationships.md) | [CrudResult Pattern](crud-result-pattern.md) | [Umbraco EF Core Notes](umbraco-ef-core.md)
