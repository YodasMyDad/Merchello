# Order Grouping Strategies

Order grouping strategies determine how a customer's basket is split into one or more **OrderGroups** at checkout — each group becomes its own order and shipment plan (e.g., separate warehouses or separate vendors).

## How It Works

During checkout, [`IShippingService.GetShippingOptionsForBasket()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/Interfaces/IShippingService.cs) preloads products and warehouses into an `OrderGroupingContext` and delegates to the active [`IOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/Interfaces/IOrderGroupingStrategy.cs), which returns an `OrderGroupingResult`.

!!! important "Always enter through IShippingService"
    `IShippingService.GetShippingOptionsForBasket()` is the basket-level entry point and resolves the active strategy internally. Never call grouping strategies directly from controllers.

Each `OrderGroup` contains:

| Property | Type | Description |
| -------- | ---- | ----------- |
| `GroupId` | `Guid` | Deterministic ID stable across requests (default: MD5 of `warehouseId` + sorted option IDs) |
| `GroupName` | `string` | Customer-facing label (e.g., `"Shipment from London"`) |
| `WarehouseId` | `Guid?` | Fulfilling warehouse (`null` allowed for non-warehouse/vendor strategies) |
| `LineItems` | `List<ShippingLineItem>` | Basket items and allocated quantities assigned to this group |
| `AvailableShippingOptions` | `List<ShippingOptionInfo>` | Flat-rate and dynamic shipping options for this group |
| `SelectedShippingOptionId` | `string?` | Selected `SelectionKey` (`so:{guid}` or `dyn:{provider}:{serviceCode}`) |
| `Metadata` | `Dictionary<string, object>` | Extensible strategy metadata (e.g., `VendorId`) |

## Default Strategy: Warehouse Grouping

[`DefaultOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/DefaultOrderGroupingStrategy.cs) (key: `"default-warehouse"`) groups shippable items by warehouse:

1. **Validates destination:** Fails fast if `ShippingAddress.CountryCode` is empty.
2. **Skips digital items:** Line items with `ProductRoot.IsDigitalProduct = true` are excluded.
3. **Selects warehouse:** Calls `IWarehouseService.SelectWarehouseForProduct()` using priority: `ProductRootWarehouse.PriorityOrder` → service region eligibility → stock (`Stock - Reserved >= quantity`).
4. **Splits multi-warehouse stock:** If no single warehouse can cover the quantity, allocates across warehouses with proportional line amounts: `(lineItem.Amount / lineItem.Quantity) * allocatedQuantity`.
5. **Groups items:** Combines items sharing the same warehouse and compatible shipping options (or per-line-item `LineItemShippingSelections` during order editing).
6. **Applies flat-rate weight pricing:** Recalculates flat-rate option costs from each group's combined package weight so weight tiers apply accurately.
7. **Fetches dynamic rates:** Queries `IShippingQuoteService.GetQuotesForWarehouseAsync()` sequentially per group — skipped for any group containing a product with `ProductRoot.AllowExternalCarrierShipping = false`.
8. **Publishes notifications:** Fires cancelable `OrderGroupingModifyingNotification` and read-only `OrderGroupingNotification`.

## Selection Keys

Customer selections use a stable key contract parsed into `Order.ShippingProviderKey`, `Order.ShippingServiceCode`, and `Order.ShippingServiceName`:

- **Flat-rate:** `so:{shippingOptionGuid}` (e.g., `so:a1b2c3d4-...`)
- **Dynamic:** `dyn:{provider}:{serviceCode}` (e.g., `dyn:fedex:FEDEX_GROUND`)

## Configuring a Strategy

Configure the active strategy in `appsettings.json` by metadata **key** or fully qualified type name (`OrderGroupingStrategyResolver` matches key first, then `FullName` / `AssemblyQualifiedName`, falling back to `"default-warehouse"`):

```json
{
  "Merchello": {
    "OrderGroupingStrategy": "vendor-grouping"
  }
}
```

## Building a Custom Strategy

Implement `IOrderGroupingStrategy`. `ExtensionManager` automatically discovers implementations and injects constructor dependencies — no manual DI registration is needed (for external assemblies not yet loaded at startup, pass them to `AddMerchello(pluginAssemblies)`).

```csharp
public class VendorGroupingStrategy : IOrderGroupingStrategy
{
    public OrderGroupingStrategyMetadata Metadata => new(
        Key: "vendor-grouping",
        DisplayName: "Vendor Grouping",
        Description: "Groups order items by vendor/supplier.");

    public Task<OrderGroupingResult> GroupItemsAsync(
        OrderGroupingContext context,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(context.ShippingAddress.CountryCode))
            return Task.FromResult(OrderGroupingResult.Fail("Country required"));

        var groups = new List<OrderGroup>();

        foreach (var lineItem in context.Basket.LineItems.Where(li => li.ProductId.HasValue))
        {
            if (!context.Products.TryGetValue(lineItem.ProductId!.Value, out var product))
                continue;

            var vendorId = product.ProductRoot?.ExtendedData
                .GetValueOrDefault("VendorId")?.UnwrapJsonElement()?.ToString() ?? "default";

            var group = groups.FirstOrDefault(g =>
                g.Metadata.GetValueOrDefault("VendorId")?.ToString() == vendorId);

            if (group == null)
            {
                group = new OrderGroup
                {
                    GroupId = new Guid(MD5.HashData(Encoding.UTF8.GetBytes($"vendor|{vendorId}"))),
                    GroupName = $"Vendor: {vendorId}",
                    Metadata = new() { ["GroupingType"] = "vendor", ["VendorId"] = vendorId }
                };
                groups.Add(group);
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

        return Task.FromResult(new OrderGroupingResult
        {
            Groups = groups,
            SubTotal = context.Basket.SubTotal,
            Tax = context.Basket.Tax,
            Total = context.Basket.Total
        });
    }
}
```

!!! tip "ExtendedData values and GroupId stability"
    Always call `.UnwrapJsonElement()` before `.ToString()` or `Convert.*` when reading `Dictionary<string, object>` values such as `ExtendedData`, and generate deterministic `GroupId` values (e.g., hashed from the grouping key) so selections persist across checkout requests.

## OrderGroupingContext Reference

| Property | Description |
| -------- | ----------- |
| `Basket` | Basket with line items to group |
| `BillingAddress` / `ShippingAddress` | Customer addresses |
| `CustomerId` / `CustomerEmail` | Authenticated customer details (if available) |
| `Products` | Preloaded `IReadOnlyDictionary<Guid, Product>` keyed by `ProductId` (avoids N+1) |
| `Warehouses` | Preloaded `IReadOnlyDictionary<Guid, Warehouse>` keyed by `WarehouseId` |
| `SelectedShippingOptions` | Existing selections keyed by `GroupId` (`SelectionKey` values) |
| `LineItemShippingSelections` | Per-line-item `(WarehouseId, SelectionKey)` overrides (order edit flow) |
| `ExtendedData` | Custom context dictionary |

## Notifications

`ShippingService.GetShippingOptionsForBasket()` (and `DefaultOrderGroupingStrategy`) publish two notifications for every grouping pass:

- **`OrderGroupingModifyingNotification`** (cancelable) — modify groups, add surcharges, rename groups, or cancel grouping before options reach checkout.
- **`OrderGroupingNotification`** (read-only) — post-grouping observation and logging.

## Related Topics

- [Shipping Overview](shipping-overview.md)
- [Flat Rate Shipping](flat-rate-shipping.md)
- [Dynamic Shipping Providers](dynamic-shipping-providers.md)
- [Checkout Shipping Selection](../checkout/checkout-shipping.md)
- [Custom Order Grouping Strategies](../extending/custom-order-grouping.md)
