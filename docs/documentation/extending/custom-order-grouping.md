---
description: Implement a custom IOrderGroupingStrategy to split checkout baskets by vendor, category, or business rules without duplicating Merchello's automatic grouping notifications.
---

# Custom Order Grouping Strategies

Order grouping strategies split basket line items into separate orders during checkout, invoice editing, and post-purchase upsells. `IShippingService.GetShippingOptionsForBasket()`, `ICheckoutService.GetOrderGroupsAsync()`, `InvoiceEditService`, and `PostPurchaseUpsellService` resolve the active strategy via `IOrderGroupingStrategyResolver`, pass a pre-loaded `OrderGroupingContext`, and publish lifecycle notifications around it.

Built-in [`DefaultOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/DefaultOrderGroupingStrategy.cs) (`default-warehouse`): skips digital products (`IsDigitalProduct == true`), picks warehouses by `ProductRootWarehouse` priority → service region → stock (`Stock - Reserved >= qty`), splits multi-warehouse orders, and resolves flat-rate (`IShippingCostResolver.ResolveBaseCost()`) + live quotes (`IShippingQuoteService`).

## Example & Activation

```csharp
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;

public class VendorOrderGroupingStrategy : IOrderGroupingStrategy
{
    public OrderGroupingStrategyMetadata Metadata => new("vendor-grouping", "Vendor Grouping", "Splits items by vendor");

    public Task<OrderGroupingResult> GroupItemsAsync(OrderGroupingContext context, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(context.ShippingAddress.CountryCode))
            return Task.FromResult(OrderGroupingResult.Fail("Country required"));

        var groups = new Dictionary<string, OrderGroup>();
        var errors = new List<string>();
        foreach (var li in context.Basket.LineItems.Where(x => x.ProductId.HasValue))
        {
            if (!context.Products.TryGetValue(li.ProductId!.Value, out var product)) { errors.Add($"Product {li.Name} not found"); continue; }
            var vendor = product.ProductRoot?.ExtendedData.GetValueOrDefault("VendorId")?.UnwrapJsonElement()?.ToString() ?? "default";
            if (!groups.TryGetValue(vendor, out var group))
                groups[vendor] = group = new OrderGroup
                {
                    GroupId = new Guid(MD5.HashData(Encoding.UTF8.GetBytes($"vendor:{vendor}"))), // Deterministic ID
                    GroupName = $"Vendor: {vendor}", Metadata = new() { ["vendorId"] = vendor }
                };
            group.LineItems.Add(new ShippingLineItem { LineItemId = li.Id, Name = li.Name ?? "", Sku = li.Sku, Quantity = li.Quantity, Amount = li.Amount });
        }

        return Task.FromResult(errors.Count > 0 ? OrderGroupingResult.Fail(errors) : new OrderGroupingResult
        {
            Groups = groups.Values.ToList(), SubTotal = context.Basket.SubTotal, Tax = context.Basket.Tax, Total = context.Basket.Total
        });
    }
}
```

Auto-discovered via [Extension Manager](extension-manager.md). Select in `appsettings.json` by `Metadata.Key` (case-insensitive) or assembly-qualified type name (falls back to `"default-warehouse"`):

```json
{ "Merchello": { "OrderGroupingStrategy": "vendor-grouping" } }
```

## Contract Models

| Model | Key Members |
| --- | --- |
| **`OrderGroupingContext`** *(pre-loaded — avoids N+1)* | `Basket`, `BillingAddress`, `ShippingAddress`, `CustomerId?`, `CustomerEmail?`, `Products` (`IReadOnlyDictionary<Guid, Product>`), `Warehouses` (`IReadOnlyDictionary<Guid, Warehouse>`), `SelectedShippingOptions` (`GroupId -> SelectionKey`), `LineItemShippingSelections` (`LineItemId -> (WarehouseId, SelectionKey)` for order edits), `ExtendedData` |
| **`OrderGroup`** | `GroupId` (deterministic `Guid`), `GroupName`, `WarehouseId?` (`null` for drop-ship/non-warehouse), `LineItems` (`ShippingLineItem`: `LineItemId`, `Name`, `ProductRootName`, `SelectedOptions`, `Sku`, `Quantity`, `Amount`), `AvailableShippingOptions`, `SelectedShippingOptionId` (`so:{guid}` or `dyn:{provider}:{serviceCode}`), `Metadata` |
| **`OrderGroupingResult`** (`IResult`) | `Groups`, `AvailablePickupLocations` (`List<ShippingOptionInfo>` for store-allowed Click & Collect pickup locations), `Errors`, `StockErrors`, `SubTotal`, `Tax`, `Total`, `Success` (`Errors.Count == 0 && Groups.Count > 0`), `Fail(string \| IEnumerable<string>)` |

## Notifications & Rules

!!! warning "Do NOT Publish Order Grouping Notifications Inside `GroupItemsAsync()`"
    `ShippingService.GetShippingOptionsForBasket()` and `CheckoutService.GetOrderGroupsAsync()` automatically publish `OrderGroupingModifyingNotification` (cancelable) and `OrderGroupingNotification` right after `GroupItemsAsync()` returns. If you only need to filter/adjust default groups (e.g., hide a shipping option for VIPs), register an `INotificationAsyncHandler<OrderGroupingModifyingNotification>` ([Notification System](../notifications/notification-system.md)) instead of writing a custom strategy.

- **Deterministic `GroupId`s:** Same basket/address must produce identical `GroupId`s so shipping selections survive refreshes.
- **Validate early:** Fail when `ShippingAddress.CountryCode` is empty.
- **Unwrap `ExtendedData`:** Always call `.UnwrapJsonElement()` before converting/stringifying `Dictionary<string, object>` values ([Umbraco EF Core Notes](../advanced/umbraco-ef-core.md#sqlite-serialization-pitfalls)).
- **No `Task.WhenAll` over DB/service calls** (`EFCoreScope` `AsyncLocal`).
- **Preserve selection keys:** Set `SelectedShippingOptionId` to `so:{guid}`, `dyn:{providerKey}:{serviceCode}`, or `pickup:{warehouseId}` ([Shipping Providers](creating-shipping-providers.md#shipping-selection-key-contract-common-mistakes)).

## Related Guides

- [Shipping Overview](../shipping/shipping-overview.md) · [Notification System & Handlers](../notifications/notification-system.md) · [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md) · [Extension Manager](extension-manager.md)
