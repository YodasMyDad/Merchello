using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Services;

public class SellingPlanService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    SellingPlanFactory sellingPlanFactory,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICacheService? cacheService = null,
    IAuditTrailService? auditTrailService = null) : ISellingPlanService
{
    public async Task<List<SellingPlanGroupDto>> GetGroupsAsync(bool includeInactive = true, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var groups = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.SellingPlanGroups
                .AsNoTracking()
                .ApplyStoreScope(storeContext, g => g.StoreId)
                .Include(g => g.SellingPlans)
                .Include(g => g.ProductRootLinks)
                .AsSplitQuery();

            if (!includeInactive)
            {
                query = query.Where(g => g.IsActive);
            }

            return await query
                .OrderBy(g => g.SortOrder)
                .ThenBy(g => g.Name)
                .ToListAsync(ct);
        });
        scope.Complete();

        return groups.Select(g => MapGroup(g, activePlansOnly: !includeInactive)).ToList();
    }

    public async Task<SellingPlanGroupDto?> GetGroupByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty) return null;

        using var scope = efCoreScopeProvider.CreateScope();
        var group = await scope.ExecuteWithContextAsync(async db =>
            await db.SellingPlanGroups
                .AsNoTracking()
                .ApplyStoreScope(storeContext, g => g.StoreId)
                .Include(g => g.SellingPlans)
                .Include(g => g.ProductRootLinks)
                .AsSplitQuery()
                .FirstOrDefaultAsync(g => g.Id == id, ct));
        scope.Complete();

        return group == null ? null : MapGroup(group, activePlansOnly: false);
    }

    public async Task<CrudResult<SellingPlanGroupDto>> CreateGroupAsync(CreateSellingPlanGroupDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<SellingPlanGroupDto>();
        if (storeContext?.IsAllStoresScope == true)
        {
            result.AddErrorMessage("Select a specific store before creating a selling plan group.");
            return result;
        }

        var validationError = ValidateGroupInput(dto.Name, dto.MerchantCode, dto.SellingPlans.Select(p =>
            (p.Name, p.BillingIntervalCount, p.PricingAdjustmentType, p.PricingAdjustmentValue, p.TrialDays)).ToList());
        if (validationError != null)
        {
            result.AddErrorMessage(validationError);
            return result;
        }

        if (dto.SellingPlans.Any(p => !Enum.IsDefined(p.BillingInterval)))
        {
            result.AddErrorMessage(InvalidBillingIntervalMessage);
            return result;
        }

        var stampStoreId = storeContext?.GetStampStoreId();
        var normalizedCode = string.IsNullOrWhiteSpace(dto.MerchantCode) ? null : dto.MerchantCode.Trim();

        try
        {
            SellingPlanGroup? created = null;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                created = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    if (!string.IsNullOrWhiteSpace(normalizedCode))
                    {
                        var codeExists = await db.SellingPlanGroups
                            .AsNoTracking()
                            .AnyAsync(g => g.StoreId == stampStoreId && g.MerchantCode == normalizedCode, ct);
                        if (codeExists)
                        {
                            result.AddErrorMessage($"A selling plan group with merchant code '{normalizedCode}' already exists.");
                            return null;
                        }
                    }

                    var group = sellingPlanFactory.CreateGroup(
                        name: dto.Name,
                        storeId: stampStoreId,
                        merchantCode: normalizedCode,
                        description: dto.Description,
                        allowOneTimePurchase: dto.AllowOneTimePurchase,
                        isActive: dto.IsActive,
                        sortOrder: dto.SortOrder);

                    for (var i = 0; i < dto.SellingPlans.Count; i++)
                    {
                        var p = dto.SellingPlans[i];
                        var plan = sellingPlanFactory.CreatePlan(
                            sellingPlanGroupId: group.Id,
                            name: p.Name,
                            billingInterval: p.BillingInterval,
                            billingIntervalCount: p.BillingIntervalCount,
                            pricingAdjustmentType: p.PricingAdjustmentType,
                            pricingAdjustmentValue: p.PricingAdjustmentValue,
                            trialDays: p.TrialDays,
                            isZeroUpfrontTrial: p.IsZeroUpfrontTrial,
                            description: p.Description,
                            stripePriceId: p.StripePriceId,
                            payPalPlanId: p.PayPalPlanId,
                            braintreePlanId: p.BraintreePlanId,
                            isActive: p.IsActive,
                            sortOrder: p.SortOrder != 0 ? p.SortOrder : i,
                            freeRenewalShipping: p.FreeRenewalShipping);
                        group.SellingPlans.Add(plan);
                    }

                    db.SellingPlanGroups.Add(group);
                    await db.SaveChangesAsync(ct);
                    return group;
                });
                scope.Complete();
            }

            if (created != null)
            {
                await InvalidateCatalogCacheAsync(ct);
                await TryAuditAsync(
                    created.StoreId,
                    created.Id,
                    created.Name,
                    AuditAction.Created,
                    $"Created selling plan group '{created.Name}' ({created.SellingPlans.Count} plans).",
                    ct);
                result.ResultObject = MapGroup(created, activePlansOnly: false);
            }
        }
        catch (DbUpdateException)
        {
            result.AddErrorMessage("Unable to save selling plan group. Ensure the merchant code is unique.");
        }

        return result;
    }

    public async Task<CrudResult<SellingPlanGroupDto>> UpdateGroupAsync(Guid id, UpdateSellingPlanGroupDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<SellingPlanGroupDto>();
        if (id == Guid.Empty)
        {
            result.AddErrorMessage("Selling plan group ID is required.");
            return result;
        }

        if (storeContext?.IsAllStoresScope == true)
        {
            result.AddErrorMessage("Select a specific store before editing a selling plan group.");
            return result;
        }

        var validationError = ValidateGroupInput(dto.Name, dto.MerchantCode, dto.SellingPlans.Select(p =>
            (p.Name, p.BillingIntervalCount, p.PricingAdjustmentType, p.PricingAdjustmentValue, p.TrialDays)).ToList());
        if (validationError != null)
        {
            result.AddErrorMessage(validationError);
            return result;
        }

        var normalizedCode = string.IsNullOrWhiteSpace(dto.MerchantCode) ? null : dto.MerchantCode.Trim();

        try
        {
            SellingPlanGroup? updated = null;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                updated = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var group = await db.SellingPlanGroups
                        .ApplyStoreScope(storeContext, g => g.StoreId)
                        .Include(g => g.SellingPlans)
                        .Include(g => g.ProductRootLinks)
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(g => g.Id == id, ct);

                if (group == null)
                {
                    result.AddErrorMessage("Selling plan group not found.");
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(normalizedCode))
                {
                    var codeExists = await db.SellingPlanGroups
                        .AsNoTracking()
                        .AnyAsync(g => g.Id != group.Id && g.StoreId == group.StoreId && g.MerchantCode == normalizedCode, ct);
                    if (codeExists)
                    {
                        result.AddErrorMessage($"A selling plan group with merchant code '{normalizedCode}' already exists.");
                        return null;
                    }
                }

                // A plan that was saved with an unknown interval renews every month. It can still be edited.
                if (dto.SellingPlans.Any(p =>
                        !Enum.IsDefined(p.BillingInterval) &&
                        !group.SellingPlans.Any(existing => existing.Id == p.Id && existing.BillingInterval == p.BillingInterval)))
                {
                    result.AddErrorMessage(InvalidBillingIntervalMessage);
                    return null;
                }

                var now = DateTime.UtcNow;
                group.Name = dto.Name.Trim();
                group.MerchantCode = normalizedCode;
                group.Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim();
                group.AllowOneTimePurchase = dto.AllowOneTimePurchase;
                group.IsActive = dto.IsActive;
                group.SortOrder = dto.SortOrder;
                group.DateUpdated = now;

                var existingById = group.SellingPlans.ToDictionary(p => p.Id);
                var retainedIds = new HashSet<Guid>();

                for (var i = 0; i < dto.SellingPlans.Count; i++)
                {
                    var p = dto.SellingPlans[i];
                    var effectiveTrialDays = p.TrialDays is > 0 ? p.TrialDays.Value : (int?)null;
                    var effectiveSort = p.SortOrder != 0 ? p.SortOrder : i;

                    if (p.Id.HasValue && existingById.TryGetValue(p.Id.Value, out var existingPlan))
                    {
                        retainedIds.Add(existingPlan.Id);
                        existingPlan.Name = p.Name.Trim();
                        existingPlan.Description = string.IsNullOrWhiteSpace(p.Description) ? null : p.Description.Trim();
                        existingPlan.BillingInterval = p.BillingInterval;
                        existingPlan.BillingIntervalCount = Math.Max(1, p.BillingIntervalCount);
                        existingPlan.PricingAdjustmentType = p.PricingAdjustmentType;
                        existingPlan.PricingAdjustmentValue = Math.Max(0m, p.PricingAdjustmentValue);
                        existingPlan.TrialDays = effectiveTrialDays;
                        existingPlan.IsZeroUpfrontTrial = effectiveTrialDays.HasValue && p.IsZeroUpfrontTrial;
                        existingPlan.StripePriceId = NormalizeOptional(p.StripePriceId, 200);
                        existingPlan.PayPalPlanId = NormalizeOptional(p.PayPalPlanId, 200);
                        existingPlan.BraintreePlanId = NormalizeOptional(p.BraintreePlanId, 200);
                        existingPlan.FreeRenewalShipping = p.FreeRenewalShipping;
                        existingPlan.IsActive = p.IsActive;
                        existingPlan.SortOrder = effectiveSort;
                        existingPlan.DateUpdated = now;
                    }
                    else
                    {
                        var newPlan = sellingPlanFactory.CreatePlan(
                            sellingPlanGroupId: group.Id,
                            name: p.Name,
                            billingInterval: p.BillingInterval,
                            billingIntervalCount: p.BillingIntervalCount,
                            pricingAdjustmentType: p.PricingAdjustmentType,
                            pricingAdjustmentValue: p.PricingAdjustmentValue,
                            trialDays: p.TrialDays,
                            isZeroUpfrontTrial: p.IsZeroUpfrontTrial,
                            description: p.Description,
                            stripePriceId: p.StripePriceId,
                            payPalPlanId: p.PayPalPlanId,
                            braintreePlanId: p.BraintreePlanId,
                            isActive: p.IsActive,
                            sortOrder: effectiveSort,
                            freeRenewalShipping: p.FreeRenewalShipping);
                        db.SellingPlans.Add(newPlan);
                        retainedIds.Add(newPlan.Id);
                    }
                }

                var toRemove = group.SellingPlans.Where(p => !retainedIds.Contains(p.Id)).ToList();
                foreach (var removed in toRemove)
                {
                    db.SellingPlans.Remove(removed);
                }

                await db.SaveChangesAsync(ct);
                return group;
                });
                scope.Complete();
            }

            if (updated != null)
            {
                await InvalidateCatalogCacheAsync(ct);
                await TryAuditAsync(
                    updated.StoreId,
                    updated.Id,
                    updated.Name,
                    AuditAction.Updated,
                    $"Updated selling plan group '{updated.Name}' ({updated.SellingPlans.Count} plans).",
                    ct);
                result.ResultObject = MapGroup(updated, activePlansOnly: false);
            }
        }
        catch (DbUpdateException)
        {
            result.AddErrorMessage("Unable to update selling plan group. Ensure the merchant code is unique.");
        }

        return result;
    }

    public async Task<CrudResult<bool>> DeleteGroupAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (id == Guid.Empty)
        {
            result.AddErrorMessage("Selling plan group ID is required.");
            return result;
        }

        if (storeContext?.IsAllStoresScope == true)
        {
            result.AddErrorMessage("Select a specific store before deleting a selling plan group.");
            return result;
        }

        bool deleted;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var group = await db.SellingPlanGroups
                    .ApplyStoreScope(storeContext, g => g.StoreId)
                    .FirstOrDefaultAsync(g => g.Id == id, ct);
                if (group == null)
                {
                    return false;
                }

                db.SellingPlanGroups.Remove(group);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        if (!deleted)
        {
            result.AddErrorMessage("Selling plan group not found.");
            return result;
        }

        await InvalidateCatalogCacheAsync(ct);
        await TryAuditAsync(
            storeContext?.GetStampStoreId(),
            id,
            id.ToString("N")[..8],
            AuditAction.Deleted,
            "Deleted selling plan group.",
            ct);

        result.ResultObject = true;
        return result;
    }

    public async Task<ProductSellingPlansDto> GetForProductRootAsync(
        Guid productRootId,
        bool activeOnly = false,
        CancellationToken ct = default)
    {
        if (productRootId == Guid.Empty)
        {
            return new ProductSellingPlansDto { ProductRootId = productRootId, AllowOneTimePurchase = true };
        }

        // Enforce multi-store catalog isolation so Store A cannot inspect selling plan assignments on Store B-only products.
        var allowedProductRoots = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRoots != null && !allowedProductRoots.Contains(productRootId))
        {
            return new ProductSellingPlansDto { ProductRootId = productRootId, AllowOneTimePurchase = true };
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var (assignedGroups, availableGroups) = await scope.ExecuteWithContextAsync(async db =>
        {
            var allStoreGroupsQuery = db.SellingPlanGroups
                .AsNoTracking()
                .ApplyStoreScope(storeContext, g => g.StoreId)
                .Include(g => g.SellingPlans)
                .Include(g => g.ProductRootLinks)
                .AsSplitQuery();

            if (activeOnly)
            {
                allStoreGroupsQuery = allStoreGroupsQuery.Where(g => g.IsActive);
            }

            var allStoreGroups = await allStoreGroupsQuery
                .OrderBy(g => g.SortOrder)
                .ThenBy(g => g.Name)
                .ToListAsync(ct);

            var linkedIds = await db.ProductRootSellingPlanGroups
                .AsNoTracking()
                .Where(l => l.ProductRootId == productRootId)
                .OrderBy(l => l.SortOrder)
                .Select(l => l.SellingPlanGroupId)
                .ToListAsync(ct);

            var groupById = allStoreGroups.ToDictionary(g => g.Id);
            var assigned = new List<SellingPlanGroup>();
            foreach (var gid in linkedIds)
            {
                if (groupById.TryGetValue(gid, out var grp))
                {
                    assigned.Add(grp);
                }
            }

            return (assigned, allStoreGroups);
        });
        scope.Complete();

        var mappedAssigned = assignedGroups
            .Select(g => MapGroup(g, activePlansOnly: activeOnly))
            .Where(g => !activeOnly || g.SellingPlans.Count > 0)
            .ToList();
        var mappedAvailable = availableGroups
            .Select(g => MapGroup(g, activePlansOnly: activeOnly))
            .ToList();

        var activeGroupsWithPlans = mappedAssigned.Where(g => g.IsActive && g.SellingPlans.Any(p => p.IsActive)).ToList();
        var allowOneTime = activeGroupsWithPlans.Count == 0 || activeGroupsWithPlans.Any(g => g.AllowOneTimePurchase);

        return new ProductSellingPlansDto
        {
            ProductRootId = productRootId,
            AllowOneTimePurchase = allowOneTime,
            RequiresSellingPlan = activeGroupsWithPlans.Count > 0 && !allowOneTime,
            AssignedGroupIds = mappedAssigned.Select(g => g.Id).ToList(),
            AssignedGroups = mappedAssigned,
            AvailableGroups = mappedAvailable
        };
    }

    public async Task<Dictionary<Guid, List<SellingPlanGroupDto>>> GetActiveGroupsForProductRootsBatchAsync(
        IReadOnlyCollection<Guid> productRootIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, List<SellingPlanGroupDto>>();
        if (productRootIds.Count == 0)
        {
            return result;
        }

        var distinctIds = productRootIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var links = await scope.ExecuteWithContextAsync(async db =>
        {
            var storeScopedGroupIds = await db.SellingPlanGroups
                .AsNoTracking()
                .ApplyStoreScope(storeContext, g => g.StoreId)
                .Where(g => g.IsActive)
                .Select(g => g.Id)
                .ToListAsync(ct);

            if (storeScopedGroupIds.Count == 0)
            {
                return [];
            }

            return await db.ProductRootSellingPlanGroups
                .AsNoTracking()
                .Where(l => distinctIds.Contains(l.ProductRootId) && storeScopedGroupIds.Contains(l.SellingPlanGroupId))
                .Include(l => l.SellingPlanGroup)
                    .ThenInclude(g => g!.SellingPlans)
                .AsSplitQuery()
                .OrderBy(l => l.SortOrder)
                .ThenBy(l => l.SellingPlanGroup!.SortOrder)
                .ToListAsync(ct);
        });
        scope.Complete();

        foreach (var link in links)
        {
            if (link.SellingPlanGroup == null || !link.SellingPlanGroup.IsActive)
            {
                continue;
            }

            var mapped = MapGroup(link.SellingPlanGroup, activePlansOnly: true);
            if (mapped.SellingPlans.Count == 0)
            {
                continue;
            }

            if (!result.TryGetValue(link.ProductRootId, out var list))
            {
                list = [];
                result[link.ProductRootId] = list;
            }

            list.Add(mapped);
        }

        return result;
    }

    public Task<CrudResult<ProductSellingPlansDto>> SetProductSellingPlanGroupsAsync(
        Guid productRootId,
        List<Guid> sellingPlanGroupIds,
        CancellationToken ct = default) =>
        SaveProductSellingPlanGroupsAsync(productRootId, _ => sellingPlanGroupIds ?? [], ct);

    /// <inheritdoc />
    public Task<CrudResult<ProductSellingPlansDto>> ChangeProductSellingPlanGroupsAsync(
        ChangeProductSellingPlansParameters parameters,
        CancellationToken ct = default) =>
        SaveProductSellingPlanGroupsAsync(
            parameters.ProductRootId,
            current => current.Except(parameters.RemoveSellingPlanGroupIds).Union(parameters.AddSellingPlanGroupIds),
            ct);

    /// <summary>
    /// Saves the groups of a product. <paramref name="getGroupIds"/> receives the groups the product has now, in their
    /// order, and returns the groups it should have.
    /// </summary>
    private async Task<CrudResult<ProductSellingPlansDto>> SaveProductSellingPlanGroupsAsync(
        Guid productRootId,
        Func<List<Guid>, IEnumerable<Guid>> getGroupIds,
        CancellationToken ct)
    {
        var result = new CrudResult<ProductSellingPlansDto>();
        if (productRootId == Guid.Empty)
        {
            result.AddErrorMessage("ProductRootId is required.");
            return result;
        }

        if (storeContext?.IsAllStoresScope == true)
        {
            result.AddErrorMessage("Select a specific store before assigning selling plan groups.");
            return result;
        }

        // Enforce multi-store catalog isolation so Store A cannot mutate selling plan assignments on Store B-only products.
        var allowedProductRoots = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRoots != null && !allowedProductRoots.Contains(productRootId))
        {
            result.AddErrorMessage("Product not found in the active store catalog.");
            return result;
        }

        List<Guid> distinctGroupIds = [];
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var productExists = await db.RootProducts.AsNoTracking().AnyAsync(pr => pr.Id == productRootId, ct);
                if (!productExists)
                {
                    result.AddErrorMessage("Product not found.");
                    return false;
                }

                // Restrict modifications strictly to selling plan groups visible in the active store scope
                // so assigning plans in Store A never unlinks Store B's groups on a shared catalog product.
                var visibleStoreGroupIds = await db.SellingPlanGroups
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, g => g.StoreId)
                    .Select(g => g.Id)
                    .ToListAsync(ct);
                var visibleSet = visibleStoreGroupIds.ToHashSet();

                var existingLinks = await db.ProductRootSellingPlanGroups
                    .Where(l => l.ProductRootId == productRootId && visibleStoreGroupIds.Contains(l.SellingPlanGroupId))
                    .OrderBy(l => l.SortOrder)
                    .ToListAsync(ct);

                distinctGroupIds = getGroupIds(existingLinks.Select(l => l.SellingPlanGroupId).ToList())
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .ToList();

                var invalidIds = distinctGroupIds.Where(id => !visibleSet.Contains(id)).ToList();
                if (invalidIds.Count > 0)
                {
                    result.AddErrorMessage("One or more selected selling plan groups do not exist in the current store.");
                    return false;
                }

                var desiredSet = distinctGroupIds.ToHashSet();
                foreach (var link in existingLinks)
                {
                    if (!desiredSet.Contains(link.SellingPlanGroupId))
                    {
                        db.ProductRootSellingPlanGroups.Remove(link);
                    }
                }

                var existingByGroupId = existingLinks.ToDictionary(l => l.SellingPlanGroupId);
                for (var i = 0; i < distinctGroupIds.Count; i++)
                {
                    var groupId = distinctGroupIds[i];
                    if (existingByGroupId.TryGetValue(groupId, out var existing))
                    {
                        existing.SortOrder = i;
                    }
                    else
                    {
                        db.ProductRootSellingPlanGroups.Add(sellingPlanFactory.CreateProductLink(productRootId, groupId, i));
                    }
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();

            if (!ok)
            {
                return result;
            }
        }

        await InvalidateCatalogCacheAsync(ct);
        await TryAuditAsync(
            storeContext?.GetStampStoreId(),
            productRootId,
            productRootId.ToString("N")[..8],
            AuditAction.Updated,
            $"Updated product selling plan group assignments ({distinctGroupIds.Count} group(s)).",
            ct);

        result.ResultObject = await GetForProductRootAsync(productRootId, activeOnly: false, ct);
        return result;
    }

    private async Task InvalidateCatalogCacheAsync(CancellationToken ct)
    {
        if (cacheService == null)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, ct);
        }
        catch
        {
            // Non-fatal cache invalidation failure
        }
    }

    private async Task TryAuditAsync(
        Guid? storeId,
        Guid entityId,
        string? reference,
        AuditAction action,
        string description,
        CancellationToken ct)
    {
        if (auditTrailService == null)
        {
            return;
        }

        try
        {
            await auditTrailService.LogAsync(new LogAuditEntryParameters
            {
                StoreId = storeId ?? storeContext?.GetStampStoreId(),
                EntityType = "SellingPlanGroup",
                EntityId = entityId,
                EntityReference = reference,
                Action = action,
                ActionDescription = description
            }, ct);
        }
        catch
        {
            // Non-fatal audit logging failure
        }
    }

    public async Task<SellingPlan?> GetActivePlanByIdAsync(Guid sellingPlanId, CancellationToken ct = default)
    {
        if (sellingPlanId == Guid.Empty) return null;

        using var scope = efCoreScopeProvider.CreateScope();
        var plan = await scope.ExecuteWithContextAsync(async db =>
            await db.SellingPlans
                .AsNoTracking()
                .Include(p => p.SellingPlanGroup)
                .Where(p => p.Id == sellingPlanId && p.IsActive && p.SellingPlanGroup != null && p.SellingPlanGroup.IsActive)
                .FirstOrDefaultAsync(ct));
        scope.Complete();

        if (plan?.SellingPlanGroup != null &&
            storeContext != null &&
            !plan.SellingPlanGroup.StoreId.MatchesStoreScope(storeContext))
        {
            return null;
        }

        return plan;
    }

    public async Task<ResolvedProductSellingPlan> ResolveSellingPlanForProductAsync(
        Guid productRootId,
        Guid? sellingPlanId,
        ProductRoot? preloadedProductRoot = null,
        CancellationToken ct = default)
    {
        if (productRootId == Guid.Empty)
        {
            return ResolvedProductSellingPlan.OneTime();
        }

        List<SellingPlanGroup> linkedActiveGroups;
        ProductRoot? productRoot = preloadedProductRoot;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var data = await scope.ExecuteWithContextAsync(async db =>
            {
                var groups = await db.SellingPlanGroups
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, g => g.StoreId)
                    .Where(g => g.IsActive && g.ProductRootLinks.Any(l => l.ProductRootId == productRootId))
                    .Include(g => g.SellingPlans)
                    .OrderBy(g => g.SortOrder)
                    .ThenBy(g => g.Name)
                    .ToListAsync(ct);

                var root = preloadedProductRoot ?? await db.RootProducts
                    .AsNoTracking()
                    .FirstOrDefaultAsync(pr => pr.Id == productRootId, ct);

                return (Groups: groups, Root: root);
            });
            scope.Complete();

            linkedActiveGroups = data.Groups
                .Where(g => g.SellingPlans.Any(p => p.IsActive))
                .ToList();
            productRoot = data.Root;
        }

        if (sellingPlanId.HasValue && sellingPlanId.Value != Guid.Empty)
        {
            var matchedPlan = linkedActiveGroups
                .SelectMany(g => g.SellingPlans)
                .FirstOrDefault(p => p.Id == sellingPlanId.Value && p.IsActive);

            if (matchedPlan == null)
            {
                return ResolvedProductSellingPlan.Invalid("The selected subscription plan is not available for this product.");
            }

            var trialDays = matchedPlan.TrialDays is > 0 ? matchedPlan.TrialDays.Value : 0;
            return new ResolvedProductSellingPlan
            {
                IsValid = true,
                IsSubscription = true,
                SellingPlanId = matchedPlan.Id,
                SellingPlanGroupId = matchedPlan.SellingPlanGroupId,
                SellingPlanName = matchedPlan.Name,
                BillingInterval = matchedPlan.BillingInterval,
                BillingIntervalCount = Math.Max(1, matchedPlan.BillingIntervalCount),
                PricingAdjustmentType = matchedPlan.PricingAdjustmentType,
                PricingAdjustmentValue = Math.Max(0m, matchedPlan.PricingAdjustmentValue),
                TrialDays = trialDays,
                IsZeroUpfrontTrial = matchedPlan.IsZeroUpfrontTrial && trialDays > 0,
                StripePriceId = matchedPlan.StripePriceId,
                PayPalPlanId = matchedPlan.PayPalPlanId,
                BraintreePlanId = matchedPlan.BraintreePlanId
            };
        }

        // No sellingPlanId passed: check whether linked Selling Plan Groups require a subscription plan
        if (linkedActiveGroups.Count > 0)
        {
            var allowsOneTime = linkedActiveGroups.Any(g => g.AllowOneTimePurchase);
            if (!allowsOneTime)
            {
                return ResolvedProductSellingPlan.Invalid("Please select a subscription plan for this product.");
            }

            return ResolvedProductSellingPlan.OneTime();
        }

        // Legacy fallback: ProductRoot.IsSubscriptionProduct with no SellingPlanGroups attached
        if (productRoot?.IsSubscriptionProduct == true)
        {
            return new ResolvedProductSellingPlan
            {
                IsValid = true,
                IsSubscription = true,
                BillingInterval = productRoot.SubscriptionBillingInterval ?? BillingInterval.Monthly,
                BillingIntervalCount = Math.Max(1, productRoot.SubscriptionBillingIntervalCount ?? 1),
                PricingAdjustmentType = SellingPlanDiscountType.None,
                PricingAdjustmentValue = 0m,
                TrialDays = Math.Max(0, productRoot.SubscriptionTrialDays ?? 0),
                IsZeroUpfrontTrial = false
            };
        }

        return ResolvedProductSellingPlan.OneTime();
    }

    private const string InvalidBillingIntervalMessage = "Billing interval must be daily, weekly, monthly or yearly.";

    private static string? ValidateGroupInput(
        string? name,
        string? merchantCode,
        List<(string Name, int IntervalCount, SellingPlanDiscountType DiscountType, decimal DiscountValue, int? TrialDays)> plans)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Selling plan group name is required.";
        }

        if (name.Trim().Length > 200)
        {
            return "Selling plan group name cannot exceed 200 characters.";
        }

        if (!string.IsNullOrWhiteSpace(merchantCode) && merchantCode.Trim().Length > 100)
        {
            return "Merchant code cannot exceed 100 characters.";
        }

        if (plans.Count == 0)
        {
            return "At least one selling plan option is required.";
        }

        foreach (var plan in plans)
        {
            if (string.IsNullOrWhiteSpace(plan.Name))
            {
                return "Every selling plan option must have a name.";
            }

            if (plan.Name.Trim().Length > 200)
            {
                return "Selling plan option name cannot exceed 200 characters.";
            }

            if (plan.IntervalCount < 1 || plan.IntervalCount > 365)
            {
                return "Billing interval count must be between 1 and 365.";
            }

            if (plan.DiscountValue < 0m)
            {
                return "Pricing adjustment value cannot be negative.";
            }

            if (plan.DiscountType == SellingPlanDiscountType.Percentage && plan.DiscountValue > 100m)
            {
                return "Percentage discount cannot exceed 100%.";
            }

            if (plan.TrialDays.HasValue && (plan.TrialDays.Value < 0 || plan.TrialDays.Value > 365))
            {
                return "Trial days must be between 0 and 365.";
            }
        }

        return null;
    }

    private static SellingPlanGroupDto MapGroup(SellingPlanGroup group, bool activePlansOnly) =>
        new()
        {
            Id = group.Id,
            StoreId = group.StoreId,
            Name = group.Name,
            MerchantCode = group.MerchantCode,
            Description = group.Description,
            AllowOneTimePurchase = group.AllowOneTimePurchase,
            IsActive = group.IsActive,
            SortOrder = group.SortOrder,
            AssignedProductCount = group.ProductRootLinks?.Count ?? 0,
            DateCreated = group.DateCreated,
            DateUpdated = group.DateUpdated,
            SellingPlans = (group.SellingPlans ?? [])
                .Where(p => !activePlansOnly || p.IsActive)
                .OrderBy(p => p.SortOrder)
                .ThenBy(p => p.Name)
                .Select(MapPlan)
                .ToList()
        };

    private static SellingPlanDto MapPlan(SellingPlan plan) =>
        new()
        {
            Id = plan.Id,
            SellingPlanGroupId = plan.SellingPlanGroupId,
            Name = plan.Name,
            Description = plan.Description,
            BillingInterval = plan.BillingInterval,
            BillingIntervalCount = plan.BillingIntervalCount,
            PricingAdjustmentType = plan.PricingAdjustmentType,
            PricingAdjustmentValue = plan.PricingAdjustmentValue,
            TrialDays = plan.TrialDays,
            IsZeroUpfrontTrial = plan.IsZeroUpfrontTrial,
            StripePriceId = plan.StripePriceId,
            PayPalPlanId = plan.PayPalPlanId,
            BraintreePlanId = plan.BraintreePlanId,
            FreeRenewalShipping = plan.FreeRenewalShipping,
            IsActive = plan.IsActive,
            SortOrder = plan.SortOrder,
            DateCreated = plan.DateCreated,
            DateUpdated = plan.DateUpdated
        };

    private static string? NormalizeOptional(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
