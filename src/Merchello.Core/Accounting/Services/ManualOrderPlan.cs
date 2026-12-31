using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Splits the items of a manual order over the warehouses and delivery options that staff chose, by the same rules as when
/// custom items are added to an existing order.
/// </summary>
internal static class ManualOrderPlan
{
    /// <param name="db">The database context.</param>
    /// <param name="items">The items staff entered.</param>
    /// <param name="fallback">Where items without a warehouse leave from, with its delivery options.</param>
    /// <param name="shippingAddress">Decides what the delivery costs.</param>
    /// <param name="shippingCosts">Works out what the delivery costs.</param>
    /// <param name="round">Rounds to the currency of the store.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>One group for every order to make, or why that is not possible.</returns>
    public static async Task<(List<ManualOrderGroup> Groups, string? Problem)> CreateAsync(
        MerchelloDbContext db,
        List<AddCustomItemDto> items,
        Warehouse? fallback,
        Address shippingAddress,
        IShippingCostResolver shippingCosts,
        Func<decimal, decimal> round,
        CancellationToken ct)
    {
        var chosen = items.Where(item => item.IsPhysicalProduct && item.WarehouseId is { } id && id != Guid.Empty).ToList();
        var warehouseIds = chosen.Select(item => item.WarehouseId!.Value).Distinct().ToList();
        var optionIds = chosen.Select(GetOptionId).Where(id => id != Guid.Empty).Distinct().ToList();
        var warehouses = warehouseIds.Count == 0
            ? []
            : await db.Warehouses.AsNoTracking().Where(w => warehouseIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, ct);
        var options = optionIds.Count == 0
            ? []
            : await db.ShippingOptions.AsNoTracking().Where(o => optionIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, ct);

        List<ManualOrderGroup> groups = [];
        foreach (var group in chosen.GroupBy(item => (WarehouseId: item.WarehouseId!.Value, OptionId: GetOptionId(item))))
        {
            if (!warehouses.TryGetValue(group.Key.WarehouseId, out var warehouse))
            {
                return ([], "Warehouse not found");
            }

            ShippingOption? option = null;
            if (group.Key.OptionId != Guid.Empty &&
                (!options.TryGetValue(group.Key.OptionId, out option) || option.WarehouseId != warehouse.Id))
            {
                return ([], "Shipping option not found for warehouse");
            }

            groups.Add(new ManualOrderGroup
            {
                WarehouseId = warehouse.Id,
                WarehouseAddress = warehouse.Address,
                ShippingOptionId = group.Key.OptionId,
                ShippingCost = option == null ? 0m : round(GetCost(option)),
                ShippingProviderKey = option?.ProviderKey,
                ShippingServiceName = option?.Name,
                Items = group.ToList()
            });
        }

        var others = items.Except(chosen).ToList();
        if (groups.Count > 0)
        {
            // Something that is not sent goes with the first order
            groups[0].Items.AddRange(others.Where(item => !item.IsPhysicalProduct));
            others.RemoveAll(item => !item.IsPhysicalProduct);
        }

        if (others.Count == 0)
        {
            return (groups, null);
        }

        if (fallback == null)
        {
            return ([], "No warehouse found. Please configure at least one warehouse.");
        }

        if (fallback.ShippingOptions.OrderBy(option => option.Id).FirstOrDefault() is not { } first)
        {
            return ([], $"Warehouse '{fallback.Name}' has no shipping options. Please configure at least one shipping option.");
        }

        groups.Add(new ManualOrderGroup
        {
            WarehouseId = fallback.Id, WarehouseAddress = fallback.Address, ShippingOptionId = first.Id, Items = others
        });
        return (groups, null);

        decimal GetCost(ShippingOption option)
        {
            var cost = string.IsNullOrWhiteSpace(shippingAddress.CountryCode)
                ? null
                : shippingCosts.ResolveBaseCost(
                    option.ShippingCosts, shippingAddress.CountryCode, shippingAddress.CountyState?.RegionCode, option.FixedCost);
            return Math.Max(0m, cost ?? option.FixedCost ?? 0m);
        }
    }

    private static Guid GetOptionId(AddCustomItemDto item) => item.ShippingOptionId ?? Guid.Empty;
}
