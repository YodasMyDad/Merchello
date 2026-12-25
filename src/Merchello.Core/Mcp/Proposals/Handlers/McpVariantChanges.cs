using System.Text.Json.Nodes;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

/// <summary>
/// What the product handlers share: how a variant change is stored in a payload, compared and applied.
/// </summary>
internal static class McpVariantChanges
{
    public const string WarehouseOrderNote = "The order is the order in which the warehouses are used.";

    public static string Label(Product variant) =>
        $"Variant: {(string.IsNullOrWhiteSpace(variant.Sku) ? variant.Name ?? variant.Id.ToString("D") : variant.Sku)}";

    public static string StockLabel(Product variant, Guid warehouseId)
    {
        var warehouse = variant.ProductWarehouses.FirstOrDefault(pw => pw.WarehouseId == warehouseId)?.Warehouse?.Name;
        return $"{Label(variant)}, stock at {warehouse ?? warehouseId.ToString("D")}";
    }

    /// <summary>
    /// Stock as a payload has it. "expectedStock" equals the live figure, so a change of the live figure
    /// after staging makes the reviewed list out of date, and the save refuses it as well.
    /// </summary>
    public static JsonObject CurrentStock(Product variant, Guid warehouseId)
    {
        var stock = variant.ProductWarehouses.FirstOrDefault(pw => pw.WarehouseId == warehouseId);
        return new JsonObject
        {
            ["warehouseId"] = warehouseId.ToString("D"),
            ["stock"] = stock?.Stock,
            ["expectedStock"] = stock?.Stock ?? 0,
            ["reorderPoint"] = stock?.ReorderPoint,
            ["trackStock"] = stock?.TrackStock
        };
    }

    /// <summary>
    /// Adds to a stock change what the save needs: the figure the reviewer saw, and for a warehouse that has no
    /// stock record yet the tracking the save would otherwise switch on by itself.
    /// </summary>
    public static void CompleteStockChange(JsonObject change, Product variant, Guid warehouseId)
    {
        var stock = variant.ProductWarehouses.FirstOrDefault(pw => pw.WarehouseId == warehouseId);
        if (change["stock"] is not null)
        {
            change["expectedStock"] = stock?.Stock ?? 0;
        }

        if (stock == null && change["trackStock"] is null)
        {
            change["trackStock"] = true;
        }
    }

    public static JsonObject Current(Product variant) => new()
    {
        ["variantId"] = variant.Id.ToString("D"),
        ["name"] = variant.Name,
        ["sku"] = variant.Sku,
        ["gtin"] = variant.Gtin,
        ["price"] = variant.Price,
        ["costOfGoods"] = variant.CostOfGoods,
        ["onSale"] = variant.OnSale,
        ["previousPrice"] = variant.PreviousPrice,
        ["availableForPurchase"] = variant.AvailableForPurchase,
        ["canPurchase"] = variant.CanPurchase,
        ["hsCode"] = variant.HsCode
    };

    /// <summary>
    /// Saving a variant that is not on sale also removes its sale dates.
    /// </summary>
    public static IEnumerable<McpProposalChangeItem> SaleDateEffects(Product variant, JsonObject change)
    {
        if (change["onSale"]?.GetValue<bool>() ?? variant.OnSale)
        {
            yield break;
        }

        foreach (var (field, date) in new[] { ("SaleStartUtc", variant.SaleStartUtc), ("SaleEndUtc", variant.SaleEndUtc) })
        {
            if (date.HasValue)
            {
                yield return new McpProposalChangeItem
                {
                    Entity = Label(variant),
                    Field = field,
                    OldValue = $"{date.Value:yyyy-MM-dd HH:mm} UTC",
                    Operation = "clear",
                    Note = "A variant that is not on sale keeps no sale dates."
                };
            }
        }
    }

    /// <summary>
    /// Update for the product service. A property that is not in the payload is null, which the service leaves alone.
    /// </summary>
    /// <param name="change">The changes of the variant.</param>
    /// <param name="checkedValues">The values the changes were checked against. The service compares them again inside the save.</param>
    public static UpdateVariantDto ToUpdate(JsonObject change, JsonObject? checkedValues)
    {
        var update = McpProposalJson.Read<UpdateVariantDto>(change);
        update.Sku = McpProposalJson.IsCleared(change, "sku") ? string.Empty : update.Sku;
        update.Gtin = McpProposalJson.IsCleared(change, "gtin") ? string.Empty : update.Gtin;
        update.HsCode = McpProposalJson.IsCleared(change, "hsCode") ? string.Empty : update.HsCode;
        update.ClearPreviousPrice = McpProposalJson.IsCleared(change, "previousPrice");
        update.WarehouseStock = change["stockUpdates"] is JsonArray { Count: > 0 } stock
            ? McpProposalJson.Read<List<UpdateWarehouseStockDto>>(stock)
            : null;
        // The service checks the stock itself (ExpectedStock)
        var names = change.Select(p => p.Key).Where(name => name is not ("stockUpdates" or "stockChange")).ToList();
        update.CheckBeforeSave = variant => McpProposalSaveGuard.FindChange(checkedValues, Current(variant), names);
        return update;
    }
}
