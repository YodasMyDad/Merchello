using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Resolves GUIDs to display names for the admin UI.
/// Follows the DiscountRuleNameResolver pattern.
/// </summary>
public class UpsellRuleNameResolver(
    IProductService productService,
    IProductFilterService productFilterService,
    IProductTypeService productTypeService,
    IProductCollectionService productCollectionService,
    ISupplierService supplierService,
    ICustomerService customerService,
    ICustomerSegmentService customerSegmentService) : IUpsellRuleNameResolver
{
    /// <inheritdoc />
    public async Task ResolveTriggerRuleNamesAsync(List<UpsellTriggerRuleDto> rules, CancellationToken ct = default)
    {
        foreach (var rule in rules)
        {
            if (rule.TriggerIds is { Count: > 0 })
            {
                rule.TriggerNames = rule.TriggerType switch
                {
                    UpsellTriggerType.SpecificProducts => await GetProductNamesAsync(rule.TriggerIds, ct),
                    UpsellTriggerType.Collections => await GetCollectionNamesAsync(rule.TriggerIds, ct),
                    UpsellTriggerType.ProductTypes => await GetProductTypeNamesAsync(rule.TriggerIds, ct),
                    UpsellTriggerType.ProductFilters => await GetFilterNamesAsync(rule.TriggerIds, ct),
                    UpsellTriggerType.Suppliers => await GetSupplierNamesAsync(rule.TriggerIds, ct),
                    _ => []
                };
            }
            else
            {
                rule.TriggerNames = [];
            }

            // Always resolve extract filter value names even when TriggerIds is empty (e.g., cart-value triggers)
            rule.ExtractFilterNames = rule.ExtractFilterIds is { Count: > 0 }
                ? await GetFilterNamesWithGroupAsync(rule.ExtractFilterIds, ct)
                : [];
        }
    }

    /// <inheritdoc />
    public async Task ResolveRecommendationRuleNamesAsync(List<UpsellRecommendationRuleDto> rules, CancellationToken ct = default)
    {
        foreach (var rule in rules)
        {
            if (rule.RecommendationIds is { Count: > 0 })
            {
                rule.RecommendationNames = rule.RecommendationType switch
                {
                    UpsellRecommendationType.SpecificProducts => await GetProductNamesAsync(rule.RecommendationIds, ct),
                    UpsellRecommendationType.Collections => await GetCollectionNamesAsync(rule.RecommendationIds, ct),
                    UpsellRecommendationType.ProductTypes => await GetProductTypeNamesAsync(rule.RecommendationIds, ct),
                    UpsellRecommendationType.ProductFilters => await GetFilterNamesAsync(rule.RecommendationIds, ct),
                    UpsellRecommendationType.Suppliers => await GetSupplierNamesAsync(rule.RecommendationIds, ct),
                    _ => []
                };
            }
            else
            {
                rule.RecommendationNames = [];
            }

            // Always resolve match filter value names even when RecommendationIds is empty
            rule.MatchFilterNames = rule.MatchFilterIds is { Count: > 0 }
                ? await GetFilterNamesWithGroupAsync(rule.MatchFilterIds, ct)
                : [];
        }
    }

    /// <inheritdoc />
    public async Task ResolveEligibilityRuleNamesAsync(List<UpsellEligibilityRuleDto> rules, CancellationToken ct = default)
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
                UpsellEligibilityType.SpecificCustomers => await GetCustomerNamesAsync(rule.EligibilityIds, ct),
                UpsellEligibilityType.CustomerSegments => await GetCustomerSegmentNamesAsync(rule.EligibilityIds, ct),
                _ => []
            };
        }
    }

    private async Task<List<string>> GetProductNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var namesByIds = await productService.GetProductNamesByIdsAsync(ids, ct);
        return ids
            .Select(id => namesByIds.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name)
                ? name
                : "Unknown Product")
            .ToList();
    }

    private async Task<List<string>> GetCollectionNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allCollections = await productCollectionService.GetProductCollections(ct);
        var lookup = allCollections.ToDictionary(c => c.Id, c => c.Name ?? "Unknown Collection");
        return ids
            .Select(id => lookup.GetValueOrDefault(id, "Unknown Collection"))
            .ToList();
    }

    private async Task<List<string>> GetProductTypeNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allTypes = await productTypeService.GetProductTypes(ct);
        var lookup = allTypes.ToDictionary(t => t.Id, t => t.Name ?? "Unknown Type");
        return ids
            .Select(id => lookup.GetValueOrDefault(id, "Unknown Type"))
            .ToList();
    }

    private async Task<List<string>> GetFilterNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var filters = await productFilterService.GetFiltersByIds(ids, ct);
        var lookup = filters.ToDictionary(f => f.Id, f => f.Name ?? "Unknown Filter");
        return ids
            .Select(id => lookup.GetValueOrDefault(id, "Unknown Filter"))
            .ToList();
    }

    private async Task<List<string>> GetFilterNamesWithGroupAsync(List<Guid> ids, CancellationToken ct)
    {
        var filters = await productFilterService.GetFiltersByIds(ids, ct);
        var lookup = filters.ToDictionary(
            f => f.Id,
            f => f.ParentGroup?.Name != null
                ? $"{f.ParentGroup.Name}: {f.Name ?? "Unknown"}"
                : f.Name ?? "Unknown Filter");
        return ids
            .Select(id => lookup.GetValueOrDefault(id, "Unknown Filter"))
            .ToList();
    }

    private async Task<List<string>> GetSupplierNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allSuppliers = await supplierService.GetSuppliersAsync(ct);
        var lookup = allSuppliers.ToDictionary(s => s.Id, s => s.Name ?? "Unknown Supplier");
        return ids
            .Select(id => lookup.GetValueOrDefault(id, "Unknown Supplier"))
            .ToList();
    }

    private async Task<List<string>> GetCustomerNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var customers = await customerService.GetByIdsAsync(ids, ct);
        var lookup = customers.ToDictionary(
            c => c.Id,
            c => !string.IsNullOrEmpty(c.FirstName) || !string.IsNullOrEmpty(c.LastName)
                ? $"{c.FirstName} {c.LastName}".Trim()
                : c.Email);
        return ids
            .Select(id => lookup.GetValueOrDefault(id, "Unknown Customer"))
            .ToList();
    }

    private async Task<List<string>> GetCustomerSegmentNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        var allSegments = await customerSegmentService.GetAllAsync(ct);
        var lookup = allSegments.ToDictionary(s => s.Id, s => s.Name ?? "Unknown Segment");
        return ids
            .Select(id => lookup.GetValueOrDefault(id, "Unknown Segment"))
            .ToList();
    }
}
