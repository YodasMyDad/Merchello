---
description: Implement a custom IOrderGroupingStrategy to split checkout baskets by vendor, category, or business rules without duplicating Merchello's automatic grouping notifications.
---

# Custom Order Grouping Strategies

Order grouping strategies split basket line items into separate orders during checkout (and invoice editing / post-purchase upsells). Merchello's default strategy groups items by warehouse; implement `IOrderGroupingStrategy` to group by vendor, product category, delivery date, or custom business rules.

## How Order Grouping Works

`IShippingService.GetShippingOptionsForBasket()` and `ICheckoutService.GetOrderGroupsAsync()` (as well as `InvoiceEditService` and `PostPurchaseUpsellService`) resolve the active strategy through `IOrderGroupingStrategyResolver`, pass it a pre-loaded `OrderGroupingContext`, and automatically publish lifecycle notifications around the strategy call. Each `OrderGroup` returned becomes a separate order with its own shipping options.

The built-in [`DefaultOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/DefaultOrderGroupingStrategy.cs) (`default-warehouse`):

1. Skips digital products (`product.ProductRoot?.IsDigitalProduct == true`).
2. Selects warehouses in priority order: `ProductRootWarehouse` priority -> service region eligibility -> stock availability (`Stock - Reserved >= qty`).
3. Groups items shipping from the same warehouse and splits line items across warehouses when multi-warehouse fulfilment is needed.
4. Resolves flat-rate costs via `IShippingCostResolver.ResolveBaseCost()` and fetches live carrier quotes via `IShippingQuoteService`.

## Example: Vendor Grouping Strategy

```csharp
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;

public class VendorOrderGroupingStrategy : IOrderGroupingStrategy
{
    public OrderGroupingStrategyMetadata Metadata => new(
        Key: "vendor-grouping",
        DisplayName: "Vendor Grouping",
        Description: "Groups order items by vendor for split fulfillment");

    public Task<OrderGroupingResult> GroupItemsAsync(
        OrderGroupingContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.ShippingAddress.CountryCode))
            return Task.FromResult(OrderGroupingResult.Fail("Country required"));

        var groups = new Dictionary<string, OrderGroup>();
        var errors = new List<string>();

        foreach (var lineItem in context.Basket.LineItems.Where(li => li.ProductId.HasValue))
        {
            if (!context.Products.TryGetValue(lineItem.ProductId!.Value, out var product))
            {
                errors.Add($"Product {lineItem.Name} not found");
                continue;
            }

            var vendorId = product.ProductRoot?.ExtendedData
                .GetValueOrDefault("VendorId")?.UnwrapJsonElement()?.ToString()
                ?? "default";

            if (!groups.TryGetValue(vendorId, out var group))
            {
                group = new OrderGroup
                {
                    GroupId = GenerateGroupId(vendorId),
                    GroupName = $"Vendor: {vendorId}",
                    Metadata = new Dictionary<string, object> { ["vendorId"] = vendorId }
                };
                groups[vendorId] = group;
            }

            group.LineItems.Add(new ShippingLineItem
            {
                LineItemId = lineItem.Id,
                Name = lineItem.Name ?? string.Empty,
                Sku = lineItem.Sku,
                Quantity = lineItem.Quantity,
                Amount = lineItem.Amount
            });
        }

        if (errors.Count > 0)
            return Task.FromResult(OrderGroupingResult.Fail(errors));

        return Task.FromResult(new OrderGroupingResult
        {
            Groups = groups.Values.ToList(),
            SubTotal = context.Basket.SubTotal,
            Tax = context.Basket.Tax,
            Total = context.Basket.Total
        });
    }

    private static Guid GenerateGroupId(string vendorId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes($"vendor:{vendorId}"));
        return new Guid(hash);
    }
}
```

## Activating Your Strategy

`ExtensionManager` discovers all `IOrderGroupingStrategy` implementations automatically (pass `pluginAssemblies` to `AddMerchello()` if your strategy lives in a separate class library — see [Extension Manager](extension-manager.md)). Select yours in `appsettings.json` using either its `Metadata.Key` (case-insensitive) or its fully qualified / assembly-qualified type name (falls back to `"default-warehouse"` if unset or unmatched):

```json
{
  "Merchello": {
    "OrderGroupingStrategy": "vendor-grouping"
  }
}
```

## Contract Models

### `OrderGroupingContext`

Pre-loaded by Merchello to prevent N+1 queries — use `Products` and `Warehouses` instead of querying services per line item.

| Property | Type | Description |
| --- | --- | --- |
| `Basket` | `Basket` *(required)* | Basket containing line items and totals |
| `BillingAddress`, `ShippingAddress` | `Address` *(required)* | Customer addresses |
| `CustomerId`, `CustomerEmail` | `Guid?`, `string?` | Authenticated customer details, if available |
| `Products` | `IReadOnlyDictionary<Guid, Product>` *(required)* | Pre-loaded products keyed by `ProductId` |
| `Warehouses` | `IReadOnlyDictionary<Guid, Warehouse>` *(required)* | Pre-loaded warehouses keyed by `WarehouseId` |
| `SelectedShippingOptions` | `Dictionary<Guid, string>` | Previously selected option keys (`GroupId` -> `SelectionKey`) |
| `LineItemShippingSelections` | `Dictionary<Guid, (Guid WarehouseId, string SelectionKey)>` | Per-line-item shipping overrides (order edit flows) |
| `ExtendedData` | `Dictionary<string, object>` | Custom checkout context data |

### `OrderGroup`

| Property | Type | Description |
| --- | --- | --- |
| `GroupId` | `Guid` | Deterministic ID so shipping selections persist across requests |
| `GroupName` | `string` | Customer-facing label (e.g., `"Shipment from London"`, `"Vendor: Acme"`) |
| `WarehouseId` | `Guid?` | Fulfilling warehouse (`null` for non-warehouse / drop-ship groups) |
| `LineItems` | `List<ShippingLineItem>` | Allocated items (`LineItemId`, `Name`, `ProductRootName`, `SelectedOptions`, `Sku`, `Quantity`, `Amount`) |
| `AvailableShippingOptions` | `List<ShippingOptionInfo>` | Shipping options available for this group |
| `SelectedShippingOptionId` | `string?` | Selection key: `so:{guid}` (flat-rate) or `dyn:{provider}:{serviceCode}` (dynamic) |
| `Metadata` | `Dictionary<string, object>` | Strategy-specific metadata (e.g., `vendorId`) |

### `OrderGroupingResult`

Implements `IResult`. `Success` is `Errors.Count == 0 && Groups.Count > 0`.

| Member | Type | Description |
| --- | --- | --- |
| `Groups` | `List<OrderGroup>` | Output order groups |
| `Errors` | `List<string>` | Blocking validation errors |
| `StockErrors` | `List<string>` | Subset of errors caused by insufficient stock |
| `SubTotal`, `Tax`, `Total` | `decimal` | Basket totals carried forward |
| `Fail(string)` / `Fail(IEnumerable<string>)` | `static OrderGroupingResult` | Convenience failure factories |

## Notifications (Published Automatically by Merchello)

!!! warning "Do NOT Publish Order Grouping Notifications Inside `GroupItemsAsync()`"
    `ShippingService.GetShippingOptionsForBasket()` and `CheckoutService.GetOrderGroupsAsync()` automatically publish `OrderGroupingModifyingNotification` (cancelable) and `OrderGroupingNotification` (read-only) immediately after your strategy's `GroupItemsAsync()` returns. Publishing them manually inside your strategy causes **duplicate notifications** to fire on every checkout calculation.

If you only need to adjust or filter groups produced by `DefaultOrderGroupingStrategy` (for example, hiding a shipping option for VIP customers or attaching custom metadata), you do **not** need a custom `IOrderGroupingStrategy` — register an `INotificationAsyncHandler<OrderGroupingModifyingNotification>` instead (see [Notification Handlers](notification-handlers.md)).

## Rules & Pitfalls

1. **Deterministic `GroupId`s:** The same basket and address must produce the same `GroupId` values so shipping selections survive round-trips.
2. **Validate early:** Fail with `OrderGroupingResult.Fail("Country required")` when `ShippingAddress.CountryCode` is empty.
3. **Unwrap `ExtendedData`:** Always call `.UnwrapJsonElement()` before converting or stringifying `Dictionary<string, object>` values (they deserialize as `JsonElement`). See [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md#jsonelement-unwrapping).
4. **No `Task.WhenAll` over DB/service calls:** Umbraco's `EFCoreScope` relies on `AsyncLocal` state that corrupts under concurrent tasks. See [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md).
5. **Constructor injection only:** `ExtensionManager` activates strategies via `ActivatorUtilities.CreateInstance`; setter injection and service locators are not supported. See [Extension Manager](extension-manager.md).
6. **Honor selection keys:** Populate `SelectedShippingOptionId` with `so:{guid}` (flat-rate) or `dyn:{providerKey}:{serviceCode}` (dynamic) so checkout parses `Order.ShippingProviderKey`, `ShippingServiceCode`, and `ShippingServiceName`. See [Creating Shipping Providers](creating-shipping-providers.md#shipping-selection-key-contract).

## Related Guides

- [Order Grouping Overview](../shipping/order-grouping.md)
- [Notification Handlers](notification-handlers.md)
- [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md)
- [Extension Manager](extension-manager.md)
