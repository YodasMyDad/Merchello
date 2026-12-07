---
description: Reference for Merchello's 27 singleton domain entity factories registered in MerchelloBuilderExtensions.Services.cs and how to build custom factories.
---

# Factories Reference

Merchello centralizes domain entity creation in dedicated **singleton factories** registered in [`MerchelloBuilderExtensions.Services.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Services.cs) and injected via constructor injection. Routing creation through factories guarantees consistent defaults (sequential GUIDs, UTC timestamps, currency rounding) and keeps construction logic in one testable place.

!!! warning "Architecture Rule"
    Never instantiate domain entities with `new Entity { ... }` directly in controllers or services. Always use the appropriate factory.

## Registered Factories

Merchello registers 27 domain entity factories as singletons across `src/Merchello.Core/{Feature}/Factories/` (25 in the main factory block plus `DownloadLinkFactory` and `SavedPaymentMethodFactory`):

| Area | Factories |
| --- | --- |
| **Accounting** | `InvoiceFactory`, `LineItemFactory`, `OrderFactory`, `TaxGroupFactory` |
| **Checkout & Locality** | `BasketFactory`, `AddressFactory` |
| **Payments** | `PaymentFactory`, `SavedPaymentMethodFactory` |
| **Products** | `ProductRootFactory`, `ProductFactory`, `ProductOptionFactory`, `ProductCollectionFactory`, `ProductFilterFactory`, `ProductFilterGroupFactory`, `ProductTypeFactory` |
| **Feeds, Sync & Digital** | `ProductFeedFactory`, `ProductSyncRunFactory`, `ProductSyncIssueFactory`, `DownloadLinkFactory` |
| **Customers & Marketing** | `CustomerFactory`, `CustomerSegmentFactory`, `DiscountFactory`, `UpsellFactory` |
| **Shipping & Operations** | `ShipmentFactory`, `ShippingOptionFactory`, `SupplierFactory`, `WarehouseFactory` |

## Accounting Factories

### InvoiceFactory

Depends on `ICurrencyService`. Automatically assigns `GuidExtensions.NewSequentialGuid`, UTC `DateCreated`/`DateUpdated`, currency symbols, and optional account due dates (`hasAccountTerms && paymentTermsDays`).

| Method | Behavior |
| --- | --- |
| `CreateFromBasket(basket, invoiceNumber, billingAddress, shippingAddress, presentmentCurrency, storeCurrency, customerId, source?, hasAccountTerms = false, paymentTermsDays?, purchaseOrder?)` | Creates a checkout invoice capturing addresses, currencies, terms, and PO number. Defaults `Source.Type` to `Constants.InvoiceSources.Web`. |
| `CreateManual(invoiceNumber, customerId, billingAddress, shippingAddress, currencyCode, subTotal, tax, total, authorName?, authorId?, hasAccountTerms = false, paymentTermsDays?)` | Creates a manual backoffice invoice, rounds amounts via `ICurrencyService`, adds an internal note, and sets `Source.Type` to `Constants.InvoiceSources.Draft`. |

```csharp
var invoice = invoiceFactory.CreateFromBasket(
    basket: basket,
    invoiceNumber: "INV-1001",
    billingAddress: billingAddress,
    shippingAddress: shippingAddress,
    presentmentCurrency: "GBP",
    storeCurrency: "USD",
    customerId: customerId);
```

### LineItemFactory

Depends on `ICurrencyService` (for currency-aware rounding on proportional discounts). Creates `LineItem` instances across basket, order, shipment, and order-edit lifecycles.

| Method | Static? | Purpose |
| --- | --- | --- |
| `CreateFromProduct(product, quantity)` | No | Basket product line item; preserves `TaxGroupId` and default `TaxRate` from `ProductRoot`. |
| `CreateAutoAddProductLineItem(productId, name, sku, amount, extendedData?)` | No | Product line item for auto-add upsells (`Quantity = 1`). |
| `CreateAddonForBasket(product, option, value, dependantLineItemSku, parentLineItemId, quantity)` | No | Add-on line item linked via `DependantLineItemSku` and `ExtendedData["ParentLineItemId"]`; preserves `TaxGroupId` and `CostAdjustment`. |
| `CreateShippingLineItem(name, amount)` | No | Non-taxable shipping cost line item (`Quantity = 1`). |
| `CreateForOrder(basketLineItem, allocatedQuantity, allocatedAmount, cost = 0)` | No | Copies a basket line item to an order with allocated quantity/amount for multi-warehouse splits. |
| `CreateAddonForOrder(addonItem, quantity, amount)` | No | Copies an add-on to an order, unwrapping `ExtendedData["CostAdjustment"]` internally. |
| `CreateDiscountForOrder(discountItem, allocatedQuantity, originalQuantity, convertedAmount, currencyCode)` | No | Scales and rounds a discount proportionally when split across orders. |
| `CreateForShipment(source, quantity)` | No | Copies an order line item for partial or full shipments. |
| `CreateDiscountLineItem(name, sku, amount, dependantLineItemSku?, orderId?, extendedData?)` | No | General-purpose discount line item (negative `amount`, `Quantity = 1`). |
| `CreateShipmentTrackingLineItem(source, quantity)` | **Yes** | Lightweight shipment tracking reference preserving `source.Id`. |
| `CreateCustomLineItem(orderId, name, sku, amount, cost, quantity, isTaxable, taxRate, extendedData?)` | **Yes** | Custom line item for manual orders. |
| `CreateVirtualForPreview(productId, name, sku, quantity, unitPrice)` | **Yes** | Virtual line item for order-edit preview simulation. |
| `CreateProductForOrderEdit(orderId, product, quantity, isTaxable, taxRate, extendedData?, unitPriceOverride?, originalAmountOverride?)` | **Yes** | Product line item added during invoice editing. |
| `CreateAddonForOrderEdit(orderId, parentSku, parentLineItemId, name, sku, priceAdjustment, quantity, isTaxable, taxRate, extendedData?)` | **Yes** | Add-on line item added during invoice editing. |

```csharp
var productLine = lineItemFactory.CreateFromProduct(product, quantity: 2);
var shippingLine = lineItemFactory.CreateShippingLineItem("Standard Delivery", 5.99m);
var customLine = LineItemFactory.CreateCustomLineItem(orderId, "Rush Fee", "FEE-RUSH", 15m, 0m, 1, true, 20m);
```

!!! tip
    `LineItemFactory` handles `JsonElement` unwrapping internally when reading `ExtendedData` values (e.g., `CostAdjustment`).

### OrderFactory & TaxGroupFactory

```csharp
// OrderFactory has overloads accepting either invoiceId (Guid) or Invoice
var order = orderFactory.Create(
    invoiceId: invoice.Id,
    warehouseId: warehouseId,
    shippingOptionId: shippingOptionId,
    shippingCost: 5.99m,
    shippingCostInStoreCurrency: 7.49m,
    status: OrderStatus.Pending);

var taxGroup = taxGroupFactory.Create("Standard Rate", 20.0m);
```

## Checkout & Product Factories

```csharp
// Basket (customerId is null for guest checkout)
var basket = basketFactory.Create(customerId: customerId, currencyCode: "GBP", currencySymbol: "£");

// ProductRoot (two overloads: with options, or with URL/collections/digital flag/images)
var root = productRootFactory.Create(
    name: "T-Shirt",
    rootUrl: "t-shirt",
    taxGroup: standardRate,
    productType: clothingType,
    collections: [casualCollection],
    isDigitalProduct: false,
    rootImages: ["img/tshirt-hero.jpg"]);

// Product variant (depends on SlugHelper for URL slug generation)
var variant = productFactory.Create(
    productRoot: root,
    name: "T-Shirt - Blue / Large",
    price: 24.99m,
    costOfGoods: 8.50m,
    gtin: "1234567890123",
    sku: "TSH-BLU-LG",
    isDefault: true,
    variantOptionsKey: "blue-large");

// Options, collections, filters, types
var option = productOptionFactory.CreateEmpty();
var optionValue = productOptionFactory.CreateEmptyValue();
var collection = productCollectionFactory.Create("Summer Sale");
var filterGroup = productFilterGroupFactory.Create("Colour", sortOrder: 1);
var filter = productFilterFactory.Create(name: "Red", filterGroupId: filterGroup.Id, hexColour: "#FF0000");
var productType = productTypeFactory.Create("Clothing", "clothing");
```

## Customer & Marketing Factories

```csharp
// CustomerFactory: minimal checkout creation (splits billingAddress.Name into FirstName/LastName)
var checkoutCustomer = customerFactory.CreateFromEmail("jane@example.com", billingAddress, acceptsMarketing: true);

// Explicit customer creation
var customer = customerFactory.Create(new CreateCustomerParameters
{
    Email = "jane@example.com",
    FirstName = "Jane",
    LastName = "Doe",
    MemberKey = memberKey
});

// CustomerSegmentFactory
var segment = customerSegmentFactory.Create(new CreateSegmentParameters
{
    Name = "VIP Customers",
    SegmentType = CustomerSegmentType.Manual,
    CreatedBy = adminUserId
});
var member = customerSegmentFactory.CreateMember(segment.Id, customer.Id, addedBy: adminUserId, notes: "Top spender");

// DiscountFactory (sets DiscountStatus.Scheduled if StartsAt > UtcNow, else Active)
var discount = discountFactory.Create(new CreateDiscountParameters
{
    Name = "Summer Sale 20%",
    Category = DiscountCategory.AmountOffProducts,
    Method = DiscountMethod.Automatic,
    ValueType = DiscountValueType.Percentage,
    Value = 20m,
    StartsAt = DateTime.UtcNow,
    EndsAt = DateTime.UtcNow.AddDays(30)
});
var targetRule = discountFactory.CreateTargetRule(DiscountTargetType.Collections, [summerCollectionId]);
var eligibilityRule = discountFactory.CreateEligibilityRule(DiscountEligibilityType.CustomerSegments, [vipSegmentId]);
```

`DiscountFactory` also provides `CreateBuyXGetYConfig(CreateBuyXGetYParameters)` and `CreateFreeShippingConfig(CreateFreeShippingParameters)`.

## Other Built-in Factories

| Factory | Key Methods | Notes |
| --- | --- | --- |
| `AddressFactory` | `CreateCountryOnly`, `CreateAddress`, `CreateFromFormData` | Builds `Address` + nested `CountyState` (`RegionCode`). |
| `PaymentFactory` | `CreatePayment`, `CreateManualPayment`, `CreateRefund`, `CreateManualRefund` | Depends on `ICurrencyService`; computes `AmountInStoreCurrency`; stores refunds as negative amounts. |
| `SavedPaymentMethodFactory` | `CreateFromVaultConfirmation`, `CreateFromCheckout` | Formats brand display labels and records consent metadata. |
| `DownloadLinkFactory` | `Create(CreateDownloadLinkParameters)` | Depends on `IOptions<MerchelloSettings>`; generates HMAC-SHA256 tokens (requires `DownloadTokenSecret` >= 32 chars) and falls back to `DefaultDownloadLinkExpiryDays` (`30`) and `DefaultMaxDownloadsPerLink` (`0`) when omitted. |
| `ShipmentFactory` | `Create(order, ...)`, `Create(orderId, ...)`, `CreateFromWebhook` | Copies delivery date flags from `Order`. |
| `ShippingOptionFactory` | `Create(...)` (3 overloads) | Defaults `ProviderKey` to `"flat-rate"`. |
| `UpsellFactory` | `Create`, `CreateTriggerRule`, `CreateRecommendationRule`, `CreateEligibilityRule` | Creates rules in `Draft` (or `Scheduled` when `StartsAt > UtcNow`) and sanitizes display styles. |
| `ProductFeedFactory` | `Create(name, slug, countryCode, currencyCode, languageCode, includeTaxInPrice)` | Enables feed by default with UTC timestamps. |
| `ProductSyncRunFactory` / `ProductSyncIssueFactory` | `CreateImportRun`, `CreateExportRun` / `Create` | Queues CSV import/export runs and structured row issues. |
| `SupplierFactory` / `WarehouseFactory` | `Create(name, address?)` | Creates supplier and warehouse entities with optional addresses. |

## Creating Custom Factories

For custom Merchello extensions introducing new domain entities:

1. Add a factory class under `{Feature}/Factories/` and register it as a singleton in DI.
2. Inject required services (e.g., `ICurrencyService`) via a primary constructor.
3. Assign `GuidExtensions.NewSequentialGuid` for IDs and `DateTime.UtcNow` for timestamps.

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

- [Entity Relationships](entity-relationships.md)
- [CrudResult Pattern](crud-result-pattern.md)
- [Umbraco EF Core Notes](umbraco-ef-core.md)
