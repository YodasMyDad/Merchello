using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Dtos;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;

namespace Merchello.Core.Discounts.Services;

/// <summary>
/// Resolves display names for discount rule target and eligibility IDs.
/// </summary>
public class DiscountRuleNameResolver(
    IProductService productService,
    IProductFilterService productFilterService,
    IProductTypeService productTypeService,
    IProductCollectionService productCollectionService,
    ISupplierService supplierService,
    IWarehouseService warehouseService,
    ICustomerService customerService,
    ICustomerSegmentService customerSegmentService) : IDiscountRuleNameResolver
{
    /// <inheritdoc />
    public async Task ResolveTargetRuleNamesAsync(List<DiscountTargetRuleDto> rules, CancellationToken ct = default)
    {
        foreach (var rule in rules)
        {
            if (rule.TargetIds == null || rule.TargetIds.Count == 0)
            {
                rule.TargetNames = [];
                continue;
            }

            rule.TargetNames = await ResolveTargetIdsByTypeAsync(rule.TargetType, rule.TargetIds, ct);
        }
    }

    /// <inheritdoc />
    public async Task ResolveEligibilityRuleNamesAsync(List<DiscountEligibilityRuleDto> rules, CancellationToken ct = default)
    {
        foreach (var rule in rules)
        {
            if (rule.EligibilityIds == null || rule.EligibilityIds.Count == 0)
            {
                rule.EligibilityNames = [];
                continue;
            }

            rule.EligibilityNames = rule.EligibilityType switch
            {
                DiscountEligibilityType.SpecificCustomers => await GetCustomerNamesAsync(rule.EligibilityIds, ct),
                DiscountEligibilityType.CustomerSegments => await GetCustomerSegmentNamesAsync(rule.EligibilityIds, ct),
                _ => []
            };
        }
    }

    /// <inheritdoc />
    public async Task ResolveBuyXGetYTargetNamesAsync(DiscountBuyXGetYConfigDto? config, CancellationToken ct = default)
    {
        if (config == null)
        {
            return;
        }

        config.BuyTargetNames = config.BuyTargetIds is { Count: > 0 }
            ? await ResolveTargetIdsByTypeAsync(config.BuyTargetType, config.BuyTargetIds, ct)
            : [];

        config.GetTargetNames = config.GetTargetIds is { Count: > 0 }
            ? await ResolveTargetIdsByTypeAsync(config.GetTargetType, config.GetTargetIds, ct)
            : [];
    }

    private Task<List<string>> ResolveTargetIdsByTypeAsync(
        DiscountTargetType targetType,
        List<Guid> ids,
        CancellationToken ct)
    {
        return targetType switch
        {
            DiscountTargetType.SpecificProducts => GetProductNamesAsync(ids, ct),
            DiscountTargetType.Collections => GetCollectionNamesAsync(ids, ct),
            DiscountTargetType.ProductTypes => GetProductTypeNamesAsync(ids, ct),
            DiscountTargetType.ProductFilters => GetFilterNamesAsync(ids, ct),
            DiscountTargetType.Suppliers => GetSupplierNamesAsync(ids, ct),
            DiscountTargetType.Warehouses => GetWarehouseNamesAsync(ids, ct),
            _ => Task.FromResult<List<string>>([])
        };
    }

    private async Task<List<string>> GetProductNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var namesByIds = await productService.GetProductNamesByIdsAsync(ids, ct);
        return ids.Select(id => namesByIds.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : $"Unknown Product ({id:N})").ToList();
    }

    private async Task<List<string>> GetCollectionNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allCollections = await productCollectionService.GetProductCollections(ct);
        var lookup = allCollections.ToDictionary(c => c.Id, c => c.Name ?? "Unknown Collection");
        return ids.Select(id => lookup.GetValueOrDefault(id, $"Unknown Collection ({id:N})")).ToList();
    }

    private async Task<List<string>> GetProductTypeNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allTypes = await productTypeService.GetProductTypes(ct);
        var lookup = allTypes.ToDictionary(t => t.Id, t => t.Name ?? "Unknown Type");
        return ids.Select(id => lookup.GetValueOrDefault(id, $"Unknown Type ({id:N})")).ToList();
    }

    private async Task<List<string>> GetFilterNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var filters = await productFilterService.GetFiltersByIds(ids, ct);
        var lookup = filters.ToDictionary(f => f.Id, f => f.Name ?? "Unknown Filter");
        return ids.Select(id => lookup.GetValueOrDefault(id, $"Unknown Filter ({id:N})")).ToList();
    }

    private async Task<List<string>> GetSupplierNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allSuppliers = await supplierService.GetSuppliersAsync(ct);
        var lookup = allSuppliers.ToDictionary(s => s.Id, s => s.Name);
        return ids.Select(id => lookup.GetValueOrDefault(id, $"Unknown Supplier ({id:N})")).ToList();
    }

    private async Task<List<string>> GetWarehouseNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allWarehouses = await warehouseService.GetWarehouses(ct);
        var lookup = allWarehouses.ToDictionary(w => w.Id, w => w.Name ?? "Unknown Warehouse");
        return ids.Select(id => lookup.GetValueOrDefault(id, $"Unknown Warehouse ({id:N})")).ToList();
    }

    private async Task<List<string>> GetCustomerNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var customers = await customerService.GetByIdsAsync(ids, ct);
        var lookup = customers.ToDictionary(
            c => c.Id,
            c => !string.IsNullOrEmpty(c.FirstName) || !string.IsNullOrEmpty(c.LastName)
                ? $"{c.FirstName} {c.LastName}".Trim()
                : c.Email);
        return ids.Select(id => lookup.GetValueOrDefault(id, $"Unknown Customer ({id:N})")).ToList();
    }

    private async Task<List<string>> GetCustomerSegmentNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allSegments = await customerSegmentService.GetAllAsync(ct);
        var lookup = allSegments.ToDictionary(s => s.Id, s => s.Name);
        return ids.Select(id => lookup.GetValueOrDefault(id, $"Unknown Segment ({id:N})")).ToList();
    }
}
