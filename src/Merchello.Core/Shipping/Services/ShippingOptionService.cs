using System.Text.Json;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.ShippingOptionNotifications;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Shipping.Services;

public class ShippingOptionService(
    IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
    IShippingProviderManager providerManager,
    ShippingOptionFactory shippingOptionFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<ShippingOptionService> logger,
    ICacheService? cacheService = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IStoreContext? storeContext = null) : IShippingOptionService
{
    private Task<HashSet<Guid>?> GetActiveStoreAllowedWarehouseIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

    #region Shipping Options

    public async Task<List<ShippingOptionListItemDto>> GetAllAsync(CancellationToken ct = default)
    {
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);
        if (allowedWarehouseIds is { Count: 0 })
        {
            return [];
        }

        List<ShippingOption> entities;
        using (var scope = scopeProvider.CreateScope())
        {
            entities = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.ShippingOptions
                    .AsNoTracking()
                    .Include(o => o.Warehouse)
                    .AsSplitQuery()
                    .AsQueryable();

                if (allowedWarehouseIds != null)
                {
                    query = query.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
                }

                return await query
                    .OrderBy(o => o.Warehouse!.Name)
                    .ThenBy(o => o.Name)
                    .ThenBy(o => o.DaysFrom)
                    .ThenBy(o => o.DaysTo)
                    .ThenBy(o => o.Id)
                    .ToListAsync(ct);
            });
            scope.Complete();
        }

        // Resolve provider display names and capabilities
        var providers = await providerManager.GetProvidersAsync(ct);
        var providerLookup = providers.ToDictionary(
            p => p.Metadata.Key,
            p => (p.Metadata.DisplayName, p.Metadata.ConfigCapabilities.UsesLiveRates),
            StringComparer.OrdinalIgnoreCase);

        var options = new List<ShippingOptionListItemDto>(entities.Count);
        foreach (var o in entities)
        {
            var costs = o.ShippingCosts;
            var weightTiers = o.WeightTiers;
            var priceTiers = o.PriceTiers;
            var quantityTiers = o.QuantityTiers;
            var exclusions = o.ExcludedRegions;
            var postcodeRules = o.PostcodeRules;
            var hasProvider = providerLookup.TryGetValue(o.ProviderKey, out var providerInfo);

            options.Add(new ShippingOptionListItemDto
            {
                Id = o.Id,
                Name = o.Name,
                WarehouseId = o.WarehouseId,
                WarehouseName = o.Warehouse?.Name,
                ProviderKey = o.ProviderKey,
                ServiceType = o.ServiceType,
                ProviderDisplayName = hasProvider ? providerInfo.DisplayName : o.ProviderKey,
                UsesLiveRates = hasProvider && providerInfo.UsesLiveRates,
                IsEnabled = o.IsEnabled,
                FixedCost = o.FixedCost,
                DaysFrom = o.DaysFrom,
                DaysTo = o.DaysTo,
                IsNextDay = o.IsNextDay,
                AllowsDeliveryDateSelection = o.AllowsDeliveryDateSelection,
                CostCount = costs.Count,
                WeightTierCount = weightTiers.Count,
                PriceTierCount = priceTiers.Count,
                QuantityTierCount = quantityTiers.Count,
                ExclusionCount = exclusions.Count,
                PostcodeRuleCount = postcodeRules.Count,
                DestinationSummary = BuildDestinationSummary(costs, priceTiers, quantityTiers, o.FixedCost),
                UpdateDate = o.UpdateDate
            });
        }

        return options;
    }

    public async Task<List<string>> GetConfiguredServiceTypesAsync(string providerKey, CancellationToken ct = default)
    {
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);
        if (allowedWarehouseIds is { Count: 0 })
        {
            return [];
        }

        using var scope = scopeProvider.CreateScope();
        var serviceTypes = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.ShippingOptions
                .AsNoTracking()
                .Where(o => o.ProviderKey == providerKey && !string.IsNullOrEmpty(o.ServiceType));

            if (allowedWarehouseIds != null)
            {
                query = query.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
            }

            return await query
                .Select(o => o.ServiceType!)
                .Distinct()
                .ToListAsync(ct);
        });
        scope.Complete();
        return serviceTypes;
    }

    public async Task<ShippingOptionDetailDto?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        ShippingOption? option;
        using (var scope = scopeProvider.CreateScope())
        {
            option = await scope.ExecuteWithContextAsync(async db =>
                await db.ShippingOptions
                    .Include(o => o.Warehouse)
                    .AsSplitQuery()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Id == id, ct));
            scope.Complete();
        }

        if (option == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(option.WarehouseId)))
        {
            return null;
        }

        // Resolve provider display name and capabilities
        var provider = await providerManager.GetProviderAsync(option.ProviderKey, requireEnabled: false, ct);
        var providerDisplayName = provider?.Metadata.DisplayName ?? option.ProviderKey;
        var usesLiveRates = provider?.Metadata.ConfigCapabilities.UsesLiveRates == true;

        // Deserialize provider settings
        Dictionary<string, string>? providerSettings = null;
        if (!string.IsNullOrWhiteSpace(option.ProviderSettings))
        {
            try
            {
                providerSettings = JsonSerializer.Deserialize<Dictionary<string, string>>(option.ProviderSettings);
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Failed to deserialize ProviderSettings for shipping option {Id}", id);
            }
        }

        var costs = option.ShippingCosts;
        var priceTiers = option.PriceTiers;
        var quantityTiers = option.QuantityTiers;
        var postcodeRules = option.PostcodeRules;

        return new ShippingOptionDetailDto
        {
            Id = option.Id,
            Name = option.Name,
            WarehouseId = option.WarehouseId,
            WarehouseName = option.Warehouse?.Name,
            ProviderKey = option.ProviderKey,
            ServiceType = option.ServiceType,
            ProviderDisplayName = providerDisplayName,
            UsesLiveRates = usesLiveRates,
            ProviderSettings = providerSettings,
            IsEnabled = option.IsEnabled,
            FixedCost = option.FixedCost,
            DaysFrom = option.DaysFrom,
            DaysTo = option.DaysTo,
            IsNextDay = option.IsNextDay,
            NextDayCutOffTime = option.NextDayCutOffTime,
            AllowsDeliveryDateSelection = option.AllowsDeliveryDateSelection,
            MinDeliveryDays = option.MinDeliveryDays,
            MaxDeliveryDays = option.MaxDeliveryDays,
            AllowedDaysOfWeek = option.AllowedDaysOfWeek,
            IsDeliveryDateGuaranteed = option.IsDeliveryDateGuaranteed,
            CostCount = costs.Count,
            WeightTierCount = option.WeightTiers.Count,
            PriceTierCount = priceTiers.Count,
            QuantityTierCount = quantityTiers.Count,
            ExclusionCount = option.ExcludedRegions.Count,
            PostcodeRuleCount = postcodeRules.Count,
            DestinationSummary = BuildDestinationSummary(costs, priceTiers, quantityTiers, option.FixedCost),
            UpdateDate = option.UpdateDate,
            Costs = option.ShippingCosts
                .OrderBy(c => c.CountryCode)
                .ThenBy(c => c.RegionCode)
                .Select(c => new ShippingCostDto
                {
                    Id = c.Id,
                    CountryCode = c.CountryCode,
                    RegionCode = c.RegionCode,
                    Cost = c.Cost,
                    RegionDisplay = FormatRegion(c.CountryCode, c.RegionCode)
                })
                .ToList(),
            WeightTiers = option.WeightTiers
                .OrderBy(t => t.CountryCode)
                .ThenBy(t => t.RegionCode)
                .ThenBy(t => t.MinWeightKg)
                .Select(t => new ShippingWeightTierDto
                {
                    Id = t.Id,
                    CountryCode = t.CountryCode,
                    RegionCode = t.RegionCode,
                    MinWeightKg = t.MinWeightKg,
                    MaxWeightKg = t.MaxWeightKg,
                    Surcharge = t.Surcharge,
                    WeightRangeDisplay = FormatWeightRange(t.MinWeightKg, t.MaxWeightKg),
                    RegionDisplay = FormatRegion(t.CountryCode, t.RegionCode)
                })
                .ToList(),
            PriceTiers = option.PriceTiers
                .OrderBy(t => t.CountryCode)
                .ThenBy(t => t.RegionCode)
                .ThenBy(t => t.MinOrderTotal)
                .Select(MapPriceTierToDto)
                .ToList(),
            QuantityTiers = option.QuantityTiers
                .OrderBy(t => t.CountryCode)
                .ThenBy(t => t.RegionCode)
                .ThenBy(t => t.MinQuantity)
                .Select(MapQuantityTierToDto)
                .ToList(),
            ExcludedRegions = option.ExcludedRegions
                .OrderBy(x => x.CountryCode)
                .ThenBy(x => x.RegionCode)
                .Select(x => new ShippingDestinationExclusionDto
                {
                    Id = x.Id,
                    CountryCode = x.CountryCode,
                    RegionCode = x.RegionCode,
                    RegionDisplay = FormatRegion(x.CountryCode, x.RegionCode)
                })
                .ToList(),
            PostcodeRules = option.PostcodeRules
                .OrderBy(r => r.CountryCode)
                .ThenBy(r => r.Pattern)
                .Select(r => new ShippingPostcodeRuleDto
                {
                    Id = r.Id,
                    CountryCode = r.CountryCode,
                    Pattern = r.Pattern,
                    MatchType = r.MatchType.ToString(),
                    Action = r.Action.ToString(),
                    Surcharge = r.Surcharge,
                    Description = r.Description,
                    MatchTypeDisplay = FormatMatchType(r.MatchType),
                    ActionDisplay = FormatRuleAction(r.Action),
                    CountryDisplay = r.CountryCode
                })
                .ToList()
        };
    }

    public async Task<CrudResult<ShippingOption>> CreateAsync(CreateShippingOptionDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingOption>();

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);
        if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(dto.WarehouseId))
        {
            result.AddErrorMessage("Warehouse not found");
            return result;
        }

        if (!TryNormalizeFixedCostForProvider(dto, result, out var normalizedFixedCost))
            return result;

        if (!ValidateDeliveryDays(dto, result))
            return result;

        // Serialize provider settings to JSON
        string? providerSettingsJson = null;
        if (dto.ProviderSettings != null && dto.ProviderSettings.Count > 0)
        {
            providerSettingsJson = JsonSerializer.Serialize(dto.ProviderSettings);
        }

        var option = shippingOptionFactory.Create(
            dto.Name,
            dto.WarehouseId,
            dto.ProviderKey,
            dto.ServiceType,
            providerSettingsJson,
            dto.IsEnabled,
            normalizedFixedCost,
            dto.DaysFrom,
            dto.DaysTo,
            dto.IsNextDay,
            dto.NextDayCutOffTime,
            dto.AllowsDeliveryDateSelection,
            dto.MinDeliveryDays,
            dto.MaxDeliveryDays,
            dto.AllowedDaysOfWeek,
            dto.IsDeliveryDateGuaranteed);
        option.SetExcludedRegions(NormalizeExcludedRegions(dto.ExcludedRegions));

        // Publish "Before" notification - handlers can modify or cancel
        var creatingNotification = new ShippingOptionCreatingNotification(option);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, ct))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = creatingNotification.CancelReason ?? "Shipping option creation cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.ShippingOptions.Add(option);
                await db.SaveChangesAsync(ct);
                result.ResultObject = option;
                return true;
            });
            scope.Complete();
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new ShippingOptionCreatedNotification(option), ct);

        logger.LogInformation("Created shipping option {Name} ({Id}) with provider {Provider}", option.Name, option.Id, option.ProviderKey);
        return result;
    }

    public async Task<CrudResult<ShippingOption>> UpdateAsync(Guid id, CreateShippingOptionDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingOption>();

        if (!TryNormalizeFixedCostForProvider(dto, result, out var normalizedFixedCost))
            return result;

        if (!ValidateDeliveryDays(dto, result))
            return result;

        // Serialize provider settings to JSON
        string? providerSettingsJson = null;
        if (dto.ProviderSettings != null && dto.ProviderSettings.Count > 0)
        {
            providerSettingsJson = JsonSerializer.Serialize(dto.ProviderSettings);
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        // First fetch the option to validate and publish notification
        ShippingOption? existingOption;
        using (var readScope = scopeProvider.CreateScope())
        {
            existingOption = await readScope.ExecuteWithContextAsync(async db =>
                await db.ShippingOptions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Id == id, ct));
            readScope.Complete();
        }

        if (existingOption == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(existingOption.WarehouseId)))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Shipping option not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(dto.WarehouseId))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Apply mutations BEFORE publishing "Before" notification so handlers inspect updated state
        existingOption.Name = dto.Name;
        existingOption.WarehouseId = dto.WarehouseId;
        existingOption.ProviderKey = dto.ProviderKey;
        existingOption.ServiceType = dto.ServiceType;
        existingOption.ProviderSettings = providerSettingsJson;
        existingOption.IsEnabled = dto.IsEnabled;
        existingOption.FixedCost = normalizedFixedCost;
        existingOption.DaysFrom = dto.DaysFrom;
        existingOption.DaysTo = dto.DaysTo;
        existingOption.IsNextDay = dto.IsNextDay;
        existingOption.NextDayCutOffTime = dto.NextDayCutOffTime;
        existingOption.AllowsDeliveryDateSelection = dto.AllowsDeliveryDateSelection;
        existingOption.MinDeliveryDays = dto.MinDeliveryDays;
        existingOption.MaxDeliveryDays = dto.MaxDeliveryDays;
        existingOption.AllowedDaysOfWeek = dto.AllowedDaysOfWeek;
        existingOption.IsDeliveryDateGuaranteed = dto.IsDeliveryDateGuaranteed;
        if (dto.ExcludedRegions != null)
        {
            existingOption.SetExcludedRegions(NormalizeExcludedRegions(dto.ExcludedRegions));
        }
        existingOption.UpdateDate = DateTime.UtcNow;

        // Publish "Before" notification - handlers can modify or cancel
        var savingNotification = new ShippingOptionSavingNotification(existingOption);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, ct))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = savingNotification.CancelReason ?? "Shipping option update cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        bool updated;
        using (var scope = scopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var option = await db.ShippingOptions.FindAsync([id], ct);
                if (option == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipping option not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                option.Name = existingOption.Name;
                option.WarehouseId = existingOption.WarehouseId;
                option.ProviderKey = existingOption.ProviderKey;
                option.ServiceType = existingOption.ServiceType;
                option.ProviderSettings = existingOption.ProviderSettings;
                option.IsEnabled = existingOption.IsEnabled;
                option.FixedCost = existingOption.FixedCost;
                option.DaysFrom = existingOption.DaysFrom;
                option.DaysTo = existingOption.DaysTo;
                option.IsNextDay = existingOption.IsNextDay;
                option.NextDayCutOffTime = existingOption.NextDayCutOffTime;
                option.AllowsDeliveryDateSelection = existingOption.AllowsDeliveryDateSelection;
                option.MinDeliveryDays = existingOption.MinDeliveryDays;
                option.MaxDeliveryDays = existingOption.MaxDeliveryDays;
                option.AllowedDaysOfWeek = existingOption.AllowedDaysOfWeek;
                option.IsDeliveryDateGuaranteed = existingOption.IsDeliveryDateGuaranteed;
                option.SetExcludedRegions(existingOption.ExcludedRegions);
                option.UpdateDate = existingOption.UpdateDate;

                await db.SaveChangesAsync(ct);
                result.ResultObject = option;
                return true;
            });

            if (updated)
            {
                scope.Complete();
            }
        }

        if (!updated)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        if (result.Success && result.ResultObject != null)
        {
            // Publish "After" notification
            await notificationPublisher.PublishAsync(new ShippingOptionSavedNotification(result.ResultObject), ct);
            logger.LogInformation("Updated shipping option {Name} ({Id})", result.ResultObject.Name, id);
        }
        return result;
    }

    public async Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        // First fetch the option to validate and publish notification
        ShippingOption? optionToDelete;
        int productCount;
        using (var readScope = scopeProvider.CreateScope())
        {
            var optionSummary = await readScope.ExecuteWithContextAsync(async db =>
                await db.ShippingOptions
                    .AsNoTracking()
                    .Where(o => o.Id == id)
                    .Select(o => new { Option = o, ProductCount = o.Products.Count })
                    .FirstOrDefaultAsync(ct));
            optionToDelete = optionSummary?.Option;
            productCount = optionSummary?.ProductCount ?? 0;
            readScope.Complete();
        }

        if (optionToDelete == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(optionToDelete.WarehouseId)))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Shipping option not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        if (productCount > 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Cannot delete: {productCount} product(s) are using this shipping option",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Publish "Before" notification - handlers can cancel
        var deletingNotification = new ShippingOptionDeletingNotification(optionToDelete);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, ct))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = deletingNotification.CancelReason ?? "Shipping option deletion cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        bool deleted;
        using (var scope = scopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var option = await db.ShippingOptions.FindAsync([id], ct);
                if (option == null) return false;

                db.ShippingOptions.Remove(option);
                await db.SaveChangesAsync(ct);
                result.ResultObject = true;

                logger.LogInformation("Deleted shipping option {Name} ({Id})", option.Name, id);
                return true;
            });

            if (deleted)
            {
                scope.Complete();
            }
        }

        if (!deleted)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        // Publish "After" notification
        if (result.ResultObject)
        {
            await notificationPublisher.PublishAsync(new ShippingOptionDeletedNotification(optionToDelete), ct);
        }

        return result;
    }

    #endregion

    #region Shipping Costs

    public async Task<CrudResult<ShippingCost>> AddCostAsync(Guid optionId, CreateShippingCostDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingCost>();

        if (!ValidateShippingCostDto(dto, result))
            return result;

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var option = await db.ShippingOptions.FirstOrDefaultAsync(o => o.Id == optionId, ct);
                if (option == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(option.WarehouseId)))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipping option not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var costs = option.ShippingCosts;
                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var stateCode = NormalizeRegionCode(dto.RegionCode);

                var exists = costs.Any(c =>
                    string.Equals(c.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(NormalizeRegionCode(c.RegionCode), stateCode, StringComparison.OrdinalIgnoreCase));

                if (exists)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "A cost for this country/state already exists",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var cost = new ShippingCost
                {
                    ShippingOptionId = optionId,
                    CountryCode = countryCode,
                    RegionCode = stateCode,
                    Cost = dto.Cost
                };

                costs.Add(cost);
                option.SetShippingCosts(costs);
                option.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                result.ResultObject = cost;
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (!saved)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    public async Task<CrudResult<BatchShippingCostsResultDto>> BatchUpsertCostsAsync(
        Guid optionId,
        BatchShippingCostsDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BatchShippingCostsResultDto>();

        if (dto.CountryCodes is not { Count: > 0 })
        {
            result.AddErrorMessage("At least one destination country code is required");
            return result;
        }

        if (dto.Cost < 0m)
        {
            result.AddErrorMessage("Cost cannot be negative");
            return result;
        }

        var normalizedCountries = dto.CountryCodes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedCountries.Count == 0)
        {
            result.AddErrorMessage("At least one destination country code is required");
            return result;
        }

        // Only apply RegionCode when targeting a single non-wildcard country
        var normalizedRegion = normalizedCountries.Count == 1 && normalizedCountries[0] != "*"
            ? NormalizeRegionCode(dto.RegionCode)
            : null;

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var option = await db.ShippingOptions.FirstOrDefaultAsync(o => o.Id == optionId, ct);
                if (option == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(option.WarehouseId)))
                {
                    result.AddErrorMessage("Shipping option not found");
                    return false;
                }

                var costs = option.ShippingCosts;
                var createdCount = 0;
                var updatedCount = 0;
                var skippedCount = 0;
                var affectedCosts = new List<ShippingCost>();

                foreach (var countryCode in normalizedCountries)
                {
                    var stateCode = countryCode == "*" ? null : normalizedRegion;
                    var existing = costs.FirstOrDefault(c =>
                        string.Equals(c.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(NormalizeRegionCode(c.RegionCode), stateCode, StringComparison.OrdinalIgnoreCase));

                    if (existing != null)
                    {
                        if (dto.UpdateExisting)
                        {
                            existing.Cost = dto.Cost;
                            updatedCount++;
                            affectedCosts.Add(existing);
                        }
                        else
                        {
                            skippedCount++;
                        }

                        continue;
                    }

                    var created = new ShippingCost
                    {
                        ShippingOptionId = optionId,
                        CountryCode = countryCode,
                        RegionCode = stateCode,
                        Cost = dto.Cost
                    };
                    costs.Add(created);
                    createdCount++;
                    affectedCosts.Add(created);
                }

                if (createdCount > 0 || updatedCount > 0)
                {
                    option.SetShippingCosts(costs);
                    option.UpdateDate = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }

                result.ResultObject = new BatchShippingCostsResultDto
                {
                    CreatedCount = createdCount,
                    UpdatedCount = updatedCount,
                    SkippedCount = skippedCount,
                    Costs = affectedCosts
                        .OrderBy(c => c.CountryCode)
                        .ThenBy(c => c.RegionCode)
                        .Select(c => new ShippingCostDto
                        {
                            Id = c.Id,
                            CountryCode = c.CountryCode,
                            RegionCode = c.RegionCode,
                            Cost = c.Cost,
                            RegionDisplay = FormatRegion(c.CountryCode, c.RegionCode)
                        })
                        .ToList()
                };
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (saved && (result.ResultObject?.CreatedCount > 0 || result.ResultObject?.UpdatedCount > 0))
        {
            await InvalidateShippingQuoteCacheAsync(ct);
        }

        return result;
    }

    public async Task<CrudResult<ShippingCost>> UpdateCostAsync(Guid costId, CreateShippingCostDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingCost>();

        if (!ValidateShippingCostDto(dto, result))
            return result;

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingCostAsync(db, costId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipping cost not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var (targetOption, targetCost) = found.Value;
                var costs = targetOption.ShippingCosts;
                var updatedCost = costs.FirstOrDefault(c => c.Id == targetCost.Id);
                if (updatedCost == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipping cost not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var stateCode = NormalizeRegionCode(dto.RegionCode);

                var duplicate = costs.Any(c =>
                    c.Id != updatedCost.Id &&
                    string.Equals(c.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(NormalizeRegionCode(c.RegionCode), stateCode, StringComparison.OrdinalIgnoreCase));

                if (duplicate)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "A cost for this country/state already exists",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                updatedCost.CountryCode = countryCode;
                updatedCost.RegionCode = stateCode;
                updatedCost.Cost = dto.Cost;
                updatedCost.ShippingOptionId = targetOption.Id;

                targetOption.SetShippingCosts(costs);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                result.ResultObject = updatedCost;
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (!saved)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    public async Task<CrudResult<bool>> DeleteCostAsync(Guid costId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool deleted;
        using (var scope = scopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingCostAsync(db, costId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipping cost not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var (targetOption, targetCost) = found.Value;

                var costs = targetOption.ShippingCosts;
                costs.RemoveAll(c => c.Id == costId);
                targetOption.SetShippingCosts(costs);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                result.ResultObject = true;
                return true;
            });

            if (deleted)
            {
                scope.Complete();
            }
        }

        if (!deleted)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    #endregion

    #region Weight Tiers

    public async Task<CrudResult<ShippingWeightTier>> AddWeightTierAsync(Guid optionId, CreateShippingWeightTierDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingWeightTier>();

        if (!ValidateWeightTierDto(dto, result))
            return result;

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var option = await db.ShippingOptions.FirstOrDefaultAsync(o => o.Id == optionId, ct);
                if (option == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(option.WarehouseId)))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipping option not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var regionCode = NormalizeRegionCode(dto.RegionCode);
                var tiers = option.WeightTiers;

                if (HasOverlappingWeightTier(tiers, excludeTierId: null, countryCode, regionCode, dto.MinWeightKg, dto.MaxWeightKg))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "A weight tier with an overlapping range already exists for this destination",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var tier = new ShippingWeightTier
                {
                    ShippingOptionId = optionId,
                    CountryCode = countryCode,
                    RegionCode = regionCode,
                    MinWeightKg = dto.MinWeightKg,
                    MaxWeightKg = dto.MaxWeightKg,
                    Surcharge = dto.Surcharge
                };

                tiers.Add(tier);
                option.SetShippingWeightTiers(tiers);
                option.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                result.ResultObject = tier;
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (!saved)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    public async Task<CrudResult<ShippingWeightTier>> UpdateWeightTierAsync(Guid tierId, CreateShippingWeightTierDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingWeightTier>();

        if (!ValidateWeightTierDto(dto, result))
            return result;

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingWeightTierAsync(db, tierId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Weight tier not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var (targetOption, targetTier) = found.Value;
                var tiers = targetOption.WeightTiers;
                var updatedTier = tiers.FirstOrDefault(t => t.Id == targetTier.Id);
                if (updatedTier == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Weight tier not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var regionCode = NormalizeRegionCode(dto.RegionCode);

                if (HasOverlappingWeightTier(tiers, excludeTierId: updatedTier.Id, countryCode, regionCode, dto.MinWeightKg, dto.MaxWeightKg))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "A weight tier with an overlapping range already exists for this destination",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                updatedTier.CountryCode = countryCode;
                updatedTier.RegionCode = regionCode;
                updatedTier.MinWeightKg = dto.MinWeightKg;
                updatedTier.MaxWeightKg = dto.MaxWeightKg;
                updatedTier.Surcharge = dto.Surcharge;
                updatedTier.UpdateDate = DateTime.UtcNow;
                updatedTier.ShippingOptionId = targetOption.Id;

                targetOption.SetShippingWeightTiers(tiers);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                result.ResultObject = updatedTier;
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (!saved)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    public async Task<CrudResult<bool>> DeleteWeightTierAsync(Guid tierId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool deleted;
        using (var scope = scopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingWeightTierAsync(db, tierId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Weight tier not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var (targetOption, targetTier) = found.Value;

                var tiers = targetOption.WeightTiers;
                tiers.RemoveAll(t => t.Id == tierId);
                targetOption.SetShippingWeightTiers(tiers);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                result.ResultObject = true;
                return true;
            });

            if (deleted)
            {
                scope.Complete();
            }
        }

        if (!deleted)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    #endregion

    #region Postcode Rules

    public async Task<CrudResult<ShippingPostcodeRuleDto>> AddPostcodeRuleAsync(Guid optionId, CreateShippingPostcodeRuleDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingPostcodeRuleDto>();

        if (!ValidatePostcodeRuleDto(dto, result, out var matchType, out var action, out var normalizedSurcharge))
            return result;

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var option = await db.ShippingOptions.FirstOrDefaultAsync(o => o.Id == optionId, ct);
                if (option == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(option.WarehouseId)))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipping option not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var pattern = dto.Pattern.Trim();
                var rules = option.PostcodeRules;

                if (HasDuplicatePostcodeRule(rules, excludeRuleId: null, countryCode, matchType, pattern))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "A postcode rule with this country, match type, and pattern already exists",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var rule = new ShippingPostcodeRule
                {
                    ShippingOptionId = optionId,
                    CountryCode = countryCode,
                    Pattern = pattern,
                    MatchType = matchType,
                    Action = action,
                    Surcharge = normalizedSurcharge,
                    Description = dto.Description
                };

                rules.Add(rule);
                option.SetPostcodeRules(rules);
                option.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                result.ResultObject = new ShippingPostcodeRuleDto
                {
                    Id = rule.Id,
                    CountryCode = rule.CountryCode,
                    Pattern = rule.Pattern,
                    MatchType = rule.MatchType.ToString(),
                    Action = rule.Action.ToString(),
                    Surcharge = rule.Surcharge,
                    Description = rule.Description,
                    MatchTypeDisplay = FormatMatchType(rule.MatchType),
                    ActionDisplay = FormatRuleAction(rule.Action),
                    CountryDisplay = rule.CountryCode
                };
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (!saved)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    public async Task<CrudResult<ShippingPostcodeRuleDto>> UpdatePostcodeRuleAsync(Guid ruleId, CreateShippingPostcodeRuleDto dto, CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingPostcodeRuleDto>();

        if (!ValidatePostcodeRuleDto(dto, result, out var matchType, out var action, out var normalizedSurcharge))
            return result;

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingPostcodeRuleAsync(db, ruleId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Postcode rule not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var (targetOption, targetRule) = found.Value;
                var rules = targetOption.PostcodeRules;
                var updatedRule = rules.FirstOrDefault(r => r.Id == targetRule.Id);
                if (updatedRule == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Postcode rule not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var pattern = dto.Pattern.Trim();

                if (HasDuplicatePostcodeRule(rules, excludeRuleId: updatedRule.Id, countryCode, matchType, pattern))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "A postcode rule with this country, match type, and pattern already exists",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                updatedRule.CountryCode = countryCode;
                updatedRule.Pattern = pattern;
                updatedRule.MatchType = matchType;
                updatedRule.Action = action;
                updatedRule.Surcharge = normalizedSurcharge;
                updatedRule.Description = dto.Description;
                updatedRule.UpdateDate = DateTime.UtcNow;
                updatedRule.ShippingOptionId = targetOption.Id;

                targetOption.SetPostcodeRules(rules);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                result.ResultObject = new ShippingPostcodeRuleDto
                {
                    Id = updatedRule.Id,
                    CountryCode = updatedRule.CountryCode,
                    Pattern = updatedRule.Pattern,
                    MatchType = updatedRule.MatchType.ToString(),
                    Action = updatedRule.Action.ToString(),
                    Surcharge = updatedRule.Surcharge,
                    Description = updatedRule.Description,
                    MatchTypeDisplay = FormatMatchType(updatedRule.MatchType),
                    ActionDisplay = FormatRuleAction(updatedRule.Action),
                    CountryDisplay = updatedRule.CountryCode
                };
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (!saved)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    public async Task<CrudResult<bool>> DeletePostcodeRuleAsync(Guid ruleId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool deleted;
        using (var scope = scopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingPostcodeRuleAsync(db, ruleId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Postcode rule not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var (targetOption, _) = found.Value;

                var rules = targetOption.PostcodeRules;
                rules.RemoveAll(r => r.Id == ruleId);
                targetOption.SetPostcodeRules(rules);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                result.ResultObject = true;
                return true;
            });

            if (deleted)
            {
                scope.Complete();
            }
        }

        if (!deleted)
        {
            return result;
        }

        await InvalidateShippingQuoteCacheAsync(ct);

        return result;
    }

    #endregion

    #region Price Tiers

    public async Task<CrudResult<ShippingPriceTierDto>> AddPriceTierAsync(
        Guid optionId,
        CreateShippingPriceTierDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingPriceTierDto>();
        if (!ValidatePriceTierDto(dto, result))
        {
            return result;
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var option = await db.ShippingOptions.FirstOrDefaultAsync(o => o.Id == optionId, ct);
                if (option == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(option.WarehouseId)))
                {
                    result.AddErrorMessage("Shipping option not found");
                    return false;
                }

                var tiers = option.PriceTiers;
                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var stateCode = NormalizeRegionCode(dto.RegionCode);

                if (HasOverlappingPriceTier(tiers, excludeTierId: null, countryCode, stateCode, dto.MinOrderTotal, dto.MaxOrderTotal))
                {
                    result.AddErrorMessage("Order value range overlaps with an existing price tier for this location");
                    return false;
                }

                var tier = new ShippingPriceTier
                {
                    ShippingOptionId = optionId,
                    CountryCode = countryCode,
                    RegionCode = stateCode,
                    MinOrderTotal = dto.MinOrderTotal,
                    MaxOrderTotal = dto.MaxOrderTotal,
                    RateMode = dto.RateMode,
                    Rate = dto.Rate,
                    IncludeTaxInThreshold = dto.IncludeTaxInThreshold,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                };

                tiers.Add(tier);
                option.SetPriceTiers(tiers);
                option.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                result.ResultObject = MapPriceTierToDto(tier);
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (saved)
        {
            await InvalidateShippingQuoteCacheAsync(ct);
        }

        return result;
    }

    public async Task<CrudResult<ShippingPriceTierDto>> UpdatePriceTierAsync(
        Guid tierId,
        CreateShippingPriceTierDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingPriceTierDto>();
        if (!ValidatePriceTierDto(dto, result))
        {
            return result;
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingPriceTierAsync(db, tierId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.AddErrorMessage("Price tier not found");
                    return false;
                }

                var (targetOption, _) = found.Value;
                var tiers = targetOption.PriceTiers;
                var updated = tiers.FirstOrDefault(t => t.Id == tierId);
                if (updated == null)
                {
                    result.AddErrorMessage("Price tier not found");
                    return false;
                }

                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var stateCode = NormalizeRegionCode(dto.RegionCode);
                if (HasOverlappingPriceTier(tiers, excludeTierId: tierId, countryCode, stateCode, dto.MinOrderTotal, dto.MaxOrderTotal))
                {
                    result.AddErrorMessage("Order value range overlaps with an existing price tier for this location");
                    return false;
                }

                updated.CountryCode = countryCode;
                updated.RegionCode = stateCode;
                updated.MinOrderTotal = dto.MinOrderTotal;
                updated.MaxOrderTotal = dto.MaxOrderTotal;
                updated.RateMode = dto.RateMode;
                updated.Rate = dto.Rate;
                updated.IncludeTaxInThreshold = dto.IncludeTaxInThreshold;
                updated.UpdateDate = DateTime.UtcNow;
                updated.ShippingOptionId = targetOption.Id;

                targetOption.SetPriceTiers(tiers);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                result.ResultObject = MapPriceTierToDto(updated);
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (saved)
        {
            await InvalidateShippingQuoteCacheAsync(ct);
        }

        return result;
    }

    public async Task<CrudResult<bool>> DeletePriceTierAsync(Guid tierId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool deleted;
        using (var scope = scopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingPriceTierAsync(db, tierId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.AddErrorMessage("Price tier not found");
                    return false;
                }

                var (targetOption, _) = found.Value;
                var tiers = targetOption.PriceTiers;
                tiers.RemoveAll(t => t.Id == tierId);
                targetOption.SetPriceTiers(tiers);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                result.ResultObject = true;
                return true;
            });

            if (deleted)
            {
                scope.Complete();
            }
        }

        if (deleted)
        {
            await InvalidateShippingQuoteCacheAsync(ct);
        }

        return result;
    }

    #endregion

    #region Quantity Tiers

    public async Task<CrudResult<ShippingQuantityTierDto>> AddQuantityTierAsync(
        Guid optionId,
        CreateShippingQuantityTierDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingQuantityTierDto>();
        if (!ValidateQuantityTierDto(dto, result))
        {
            return result;
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var option = await db.ShippingOptions.FirstOrDefaultAsync(o => o.Id == optionId, ct);
                if (option == null || (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(option.WarehouseId)))
                {
                    result.AddErrorMessage("Shipping option not found");
                    return false;
                }

                var tiers = option.QuantityTiers;
                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var stateCode = NormalizeRegionCode(dto.RegionCode);

                if (HasOverlappingQuantityTier(tiers, excludeTierId: null, countryCode, stateCode, dto.MinQuantity, dto.MaxQuantity))
                {
                    result.AddErrorMessage("Item quantity range overlaps with an existing quantity tier for this location");
                    return false;
                }

                var tier = new ShippingQuantityTier
                {
                    ShippingOptionId = optionId,
                    CountryCode = countryCode,
                    RegionCode = stateCode,
                    MinQuantity = dto.MinQuantity,
                    MaxQuantity = dto.MaxQuantity,
                    RateMode = dto.RateMode,
                    Rate = dto.Rate,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                };

                tiers.Add(tier);
                option.SetQuantityTiers(tiers);
                option.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                result.ResultObject = MapQuantityTierToDto(tier);
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (saved)
        {
            await InvalidateShippingQuoteCacheAsync(ct);
        }

        return result;
    }

    public async Task<CrudResult<ShippingQuantityTierDto>> UpdateQuantityTierAsync(
        Guid tierId,
        CreateShippingQuantityTierDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ShippingQuantityTierDto>();
        if (!ValidateQuantityTierDto(dto, result))
        {
            return result;
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool saved;
        using (var scope = scopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingQuantityTierAsync(db, tierId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.AddErrorMessage("Quantity tier not found");
                    return false;
                }

                var (targetOption, _) = found.Value;
                var tiers = targetOption.QuantityTiers;
                var updated = tiers.FirstOrDefault(t => t.Id == tierId);
                if (updated == null)
                {
                    result.AddErrorMessage("Quantity tier not found");
                    return false;
                }

                var countryCode = dto.CountryCode.Trim().ToUpperInvariant();
                var stateCode = NormalizeRegionCode(dto.RegionCode);
                if (HasOverlappingQuantityTier(tiers, excludeTierId: tierId, countryCode, stateCode, dto.MinQuantity, dto.MaxQuantity))
                {
                    result.AddErrorMessage("Item quantity range overlaps with an existing quantity tier for this location");
                    return false;
                }

                updated.CountryCode = countryCode;
                updated.RegionCode = stateCode;
                updated.MinQuantity = dto.MinQuantity;
                updated.MaxQuantity = dto.MaxQuantity;
                updated.RateMode = dto.RateMode;
                updated.Rate = dto.Rate;
                updated.UpdateDate = DateTime.UtcNow;
                updated.ShippingOptionId = targetOption.Id;

                targetOption.SetQuantityTiers(tiers);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                result.ResultObject = MapQuantityTierToDto(updated);
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        if (saved)
        {
            await InvalidateShippingQuoteCacheAsync(ct);
        }

        return result;
    }

    public async Task<CrudResult<bool>> DeleteQuantityTierAsync(Guid tierId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(ct);

        bool deleted;
        using (var scope = scopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var found = await FindShippingQuantityTierAsync(db, tierId, allowedWarehouseIds, ct);
                if (found == null)
                {
                    result.AddErrorMessage("Quantity tier not found");
                    return false;
                }

                var (targetOption, _) = found.Value;
                var tiers = targetOption.QuantityTiers;
                tiers.RemoveAll(t => t.Id == tierId);
                targetOption.SetQuantityTiers(tiers);
                targetOption.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                result.ResultObject = true;
                return true;
            });

            if (deleted)
            {
                scope.Complete();
            }
        }

        if (deleted)
        {
            await InvalidateShippingQuoteCacheAsync(ct);
        }

        return result;
    }

    private static ShippingPriceTierDto MapPriceTierToDto(ShippingPriceTier tier) => new()
    {
        Id = tier.Id,
        CountryCode = tier.CountryCode,
        RegionCode = tier.RegionCode,
        MinOrderTotal = tier.MinOrderTotal,
        MaxOrderTotal = tier.MaxOrderTotal,
        RateMode = tier.RateMode,
        Rate = tier.Rate,
        IncludeTaxInThreshold = tier.IncludeTaxInThreshold,
        DisplayLocation = FormatRegion(tier.CountryCode, tier.RegionCode)
    };

    private static ShippingQuantityTierDto MapQuantityTierToDto(ShippingQuantityTier tier) => new()
    {
        Id = tier.Id,
        CountryCode = tier.CountryCode,
        RegionCode = tier.RegionCode,
        MinQuantity = tier.MinQuantity,
        MaxQuantity = tier.MaxQuantity,
        RateMode = tier.RateMode,
        Rate = tier.Rate,
        DisplayLocation = FormatRegion(tier.CountryCode, tier.RegionCode)
    };

    private static bool ValidatePriceTierDto(CreateShippingPriceTierDto dto, CrudResult<ShippingPriceTierDto> result)
    {
        if (string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.AddErrorMessage("Country code is required");
            return false;
        }

        if (dto.MinOrderTotal < 0m)
        {
            result.AddErrorMessage("Minimum order total cannot be negative");
            return false;
        }

        if (dto.MaxOrderTotal.HasValue && dto.MaxOrderTotal.Value <= dto.MinOrderTotal)
        {
            result.AddErrorMessage("Maximum order total must be greater than minimum order total");
            return false;
        }

        if (dto.Rate < 0m)
        {
            result.AddErrorMessage("Rate cannot be negative");
            return false;
        }

        return true;
    }

    private static bool ValidateQuantityTierDto(CreateShippingQuantityTierDto dto, CrudResult<ShippingQuantityTierDto> result)
    {
        if (string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.AddErrorMessage("Country code is required");
            return false;
        }

        if (dto.MinQuantity < 0)
        {
            result.AddErrorMessage("Minimum quantity cannot be negative");
            return false;
        }

        if (dto.MaxQuantity.HasValue && dto.MaxQuantity.Value <= dto.MinQuantity)
        {
            result.AddErrorMessage("Maximum quantity must be greater than minimum quantity");
            return false;
        }

        if (dto.Rate < 0m)
        {
            result.AddErrorMessage("Rate cannot be negative");
            return false;
        }

        return true;
    }

    private static async Task<(ShippingOption Option, ShippingPriceTier Tier)?> FindShippingPriceTierAsync(
        MerchelloDbContext db,
        Guid tierId,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        var query = db.ShippingOptions.AsQueryable();
        if (allowedWarehouseIds != null)
        {
            query = query.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
        }

        var options = await query.ToListAsync(ct);
        foreach (var option in options)
        {
            var match = option.PriceTiers.FirstOrDefault(t => t.Id == tierId);
            if (match != null)
            {
                return (option, match);
            }
        }

        return null;
    }

    private static async Task<(ShippingOption Option, ShippingQuantityTier Tier)?> FindShippingQuantityTierAsync(
        MerchelloDbContext db,
        Guid tierId,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        var query = db.ShippingOptions.AsQueryable();
        if (allowedWarehouseIds != null)
        {
            query = query.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
        }

        var options = await query.ToListAsync(ct);
        foreach (var option in options)
        {
            var match = option.QuantityTiers.FirstOrDefault(t => t.Id == tierId);
            if (match != null)
            {
                return (option, match);
            }
        }

        return null;
    }

    #endregion

    #region Helpers

    private static async Task<(ShippingOption Option, ShippingCost Cost)?> FindShippingCostAsync(
        MerchelloDbContext db,
        Guid costId,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        var query = db.ShippingOptions.AsQueryable();
        if (allowedWarehouseIds != null)
        {
            query = query.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
        }

        var options = await query.ToListAsync(ct);
        foreach (var option in options)
        {
            var match = option.ShippingCosts.FirstOrDefault(c => c.Id == costId);
            if (match != null)
            {
                return (option, match);
            }
        }

        return null;
    }

    private static async Task<(ShippingOption Option, ShippingWeightTier Tier)?> FindShippingWeightTierAsync(
        MerchelloDbContext db,
        Guid tierId,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        var query = db.ShippingOptions.AsQueryable();
        if (allowedWarehouseIds != null)
        {
            query = query.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
        }

        var options = await query.ToListAsync(ct);
        foreach (var option in options)
        {
            var match = option.WeightTiers.FirstOrDefault(t => t.Id == tierId);
            if (match != null)
            {
                return (option, match);
            }
        }

        return null;
    }

    private static async Task<(ShippingOption Option, ShippingPostcodeRule Rule)?> FindShippingPostcodeRuleAsync(
        MerchelloDbContext db,
        Guid ruleId,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        var query = db.ShippingOptions.AsQueryable();
        if (allowedWarehouseIds != null)
        {
            query = query.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
        }

        var options = await query.ToListAsync(ct);
        foreach (var option in options)
        {
            var match = option.PostcodeRules.FirstOrDefault(r => r.Id == ruleId);
            if (match != null)
            {
                return (option, match);
            }
        }

        return null;
    }

    internal static string FormatRegion(string countryCode, string? stateCode)
    {
        if (countryCode == "*") return "All Countries";
        return string.IsNullOrEmpty(stateCode) ? countryCode : $"{stateCode}, {countryCode}";
    }

    internal static string? BuildDestinationSummary(ShippingOption option) =>
        BuildDestinationSummary(option.ShippingCosts, option.PriceTiers, option.QuantityTiers, option.FixedCost);

    internal static string? BuildDestinationSummary(
        IReadOnlyCollection<ShippingCost> costs,
        IReadOnlyCollection<ShippingPriceTier> priceTiers,
        IReadOnlyCollection<ShippingQuantityTier> quantityTiers,
        decimal? fixedCost)
    {
        var destinations = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(string? country, string? region)
        {
            if (string.IsNullOrWhiteSpace(country))
            {
                return;
            }

            var key = string.IsNullOrWhiteSpace(region)
                ? country.Trim().ToUpperInvariant()
                : $"{country.Trim().ToUpperInvariant()}-{region.Trim().ToUpperInvariant()}";
            if (seen.Add(key))
            {
                destinations.Add(key);
            }
        }

        foreach (var c in costs) Collect(c.CountryCode, c.RegionCode);
        foreach (var t in priceTiers) Collect(t.CountryCode, t.RegionCode);
        foreach (var t in quantityTiers) Collect(t.CountryCode, t.RegionCode);

        if (destinations.Count == 0)
        {
            return fixedCost.HasValue ? "All destinations" : null;
        }

        if (destinations.Contains("*", StringComparer.OrdinalIgnoreCase))
        {
            return "All destinations";
        }

        if (destinations.Count <= 4)
        {
            return string.Join(", ", destinations.OrderBy(d => d, StringComparer.OrdinalIgnoreCase));
        }

        var preview = destinations.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).Take(3);
        return $"{string.Join(", ", preview)} +{destinations.Count - 3}";
    }

    private static List<ShippingOptionExcludedRegion> NormalizeExcludedRegions(
        IReadOnlyCollection<CreateShippingDestinationExclusionDto>? exclusions)
    {
        if (exclusions is not { Count: > 0 })
        {
            return [];
        }

        return exclusions
            .Where(x => !string.IsNullOrWhiteSpace(x.CountryCode))
            .Select(x => new ShippingOptionExcludedRegion
            {
                CountryCode = x.CountryCode.Trim().ToUpperInvariant(),
                RegionCode = string.IsNullOrWhiteSpace(x.RegionCode)
                    ? null
                    : x.RegionCode.Trim().ToUpperInvariant()
            })
            .GroupBy(x => $"{x.CountryCode}:{x.RegionCode ?? string.Empty}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    internal static string FormatWeightRange(decimal min, decimal? max)
    {
        return max.HasValue ? $"{min}-{max} kg" : $"{min}+ kg";
    }

    private static string FormatMatchType(PostcodeMatchType matchType)
    {
        return matchType switch
        {
            PostcodeMatchType.Prefix => "Prefix match",
            PostcodeMatchType.OutcodeRange => "UK outcode range",
            PostcodeMatchType.NumericRange => "Numeric range",
            PostcodeMatchType.Exact => "Exact match",
            _ => matchType.ToString()
        };
    }

    private static string FormatRuleAction(PostcodeRuleAction action)
    {
        return action switch
        {
            PostcodeRuleAction.Block => "Block delivery",
            PostcodeRuleAction.Surcharge => "Add surcharge",
            _ => action.ToString()
        };
    }

    private static bool ValidateShippingCostDto<T>(CreateShippingCostDto dto, CrudResult<T> result)
    {
        if (string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Country code is required",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (dto.Cost < 0m)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Shipping cost cannot be negative",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        return true;
    }

    private static bool ValidateWeightTierDto<T>(CreateShippingWeightTierDto dto, CrudResult<T> result)
    {
        if (string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Country code is required",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (dto.MinWeightKg < 0m)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Minimum weight cannot be negative",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (dto.MaxWeightKg.HasValue && dto.MaxWeightKg <= dto.MinWeightKg)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Max weight must be greater than min weight",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (dto.Surcharge < 0m)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Weight tier surcharge cannot be negative",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        return true;
    }

    private static bool HasOverlappingWeightTier(
        IEnumerable<ShippingWeightTier> existingTiers,
        Guid? excludeTierId,
        string countryCode,
        string? regionCode,
        decimal minWeightKg,
        decimal? maxWeightKg)
    {
        foreach (var existing in existingTiers)
        {
            if (excludeTierId.HasValue && existing.Id == excludeTierId.Value)
                continue;

            if (!string.Equals(existing.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(NormalizeRegionCode(existing.RegionCode), regionCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Half-open intervals [minA, maxA) and [minB, maxB) overlap iff minA < maxB && minB < maxA
            var minALessThanMaxB = !existing.MaxWeightKg.HasValue || minWeightKg < existing.MaxWeightKg.Value;
            var minBLessThanMaxA = !maxWeightKg.HasValue || existing.MinWeightKg < maxWeightKg.Value;
            if (minALessThanMaxB && minBLessThanMaxA)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasOverlappingPriceTier(
        IEnumerable<ShippingPriceTier> existingTiers,
        Guid? excludeTierId,
        string countryCode,
        string? regionCode,
        decimal minOrderTotal,
        decimal? maxOrderTotal)
    {
        foreach (var existing in existingTiers)
        {
            if (excludeTierId.HasValue && existing.Id == excludeTierId.Value)
                continue;

            if (!string.Equals(existing.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(NormalizeRegionCode(existing.RegionCode), regionCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var minALessThanMaxB = !existing.MaxOrderTotal.HasValue || minOrderTotal < existing.MaxOrderTotal.Value;
            var minBLessThanMaxA = !maxOrderTotal.HasValue || existing.MinOrderTotal < maxOrderTotal.Value;
            if (minALessThanMaxB && minBLessThanMaxA)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasOverlappingQuantityTier(
        IEnumerable<ShippingQuantityTier> existingTiers,
        Guid? excludeTierId,
        string countryCode,
        string? regionCode,
        int minQuantity,
        int? maxQuantity)
    {
        foreach (var existing in existingTiers)
        {
            if (excludeTierId.HasValue && existing.Id == excludeTierId.Value)
                continue;

            if (!string.Equals(existing.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(NormalizeRegionCode(existing.RegionCode), regionCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var minALessThanMaxB = !existing.MaxQuantity.HasValue || minQuantity < existing.MaxQuantity.Value;
            var minBLessThanMaxA = !maxQuantity.HasValue || existing.MinQuantity < maxQuantity.Value;
            if (minALessThanMaxB && minBLessThanMaxA)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ValidatePostcodeRuleDto<T>(
        CreateShippingPostcodeRuleDto dto,
        CrudResult<T> result,
        out PostcodeMatchType matchType,
        out PostcodeRuleAction action,
        out decimal normalizedSurcharge)
    {
        matchType = default;
        action = default;
        normalizedSurcharge = 0m;

        if (string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Country code is required",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (!TryParseMatchType(dto.MatchType, out matchType))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Invalid match type: {dto.MatchType}",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (!TryParseRuleAction(dto.Action, out action))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Invalid action: {dto.Action}",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (!PostcodeMatcher.TryValidatePattern(matchType, dto.Pattern, out var patternError))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = patternError ?? "Invalid postcode pattern",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (action == PostcodeRuleAction.Surcharge && dto.Surcharge < 0m)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Postcode rule surcharge cannot be negative",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        normalizedSurcharge = action == PostcodeRuleAction.Block ? 0m : dto.Surcharge;
        return true;
    }

    private static bool HasDuplicatePostcodeRule(
        IEnumerable<ShippingPostcodeRule> existingRules,
        Guid? excludeRuleId,
        string countryCode,
        PostcodeMatchType matchType,
        string pattern)
    {
        var normalizedNew = PostcodeMatcher.NormalizePatternForComparison(matchType, pattern);
        foreach (var existing in existingRules)
        {
            if (excludeRuleId.HasValue && existing.Id == excludeRuleId.Value)
                continue;

            if (!string.Equals(existing.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase) ||
                existing.MatchType != matchType)
            {
                continue;
            }

            var normalizedExisting = PostcodeMatcher.NormalizePatternForComparison(existing.MatchType, existing.Pattern);
            if (string.Equals(normalizedExisting, normalizedNew, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseMatchType(string value, out PostcodeMatchType matchType)
    {
        return Enum.TryParse(value, ignoreCase: true, out matchType);
    }

    private static bool TryParseRuleAction(string value, out PostcodeRuleAction action)
    {
        return Enum.TryParse(value, ignoreCase: true, out action);
    }

    /// <summary>
    /// Validates fixed cost for flat-rate shipping options while preserving <c>null</c>
    /// so <see cref="ShippingCostResolver"/> can treat unlisted destinations or tier gaps as ineligible
    /// when destination-specific costs or tiers are configured.
    /// </summary>
    private static bool TryNormalizeFixedCostForProvider(
        CreateShippingOptionDto dto,
        CrudResult<ShippingOption> result,
        out decimal? fixedCost)
    {
        fixedCost = dto.FixedCost;

        if (fixedCost.HasValue && fixedCost.Value < 0m)
        {
            var providerKey = string.IsNullOrWhiteSpace(dto.ProviderKey) ? "flat-rate" : dto.ProviderKey.Trim();
            var isFlatRate = string.Equals(providerKey, "flat-rate", StringComparison.OrdinalIgnoreCase);
            result.Messages.Add(new ResultMessage
            {
                Message = isFlatRate
                    ? "Fixed cost cannot be negative for flat-rate shipping options"
                    : "Fixed cost cannot be negative",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        return true;
    }

    private Task InvalidateShippingQuoteCacheAsync(CancellationToken ct)
    {
        return cacheService != null
            ? cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, ct)
            : Task.CompletedTask;
    }

    private static string? NormalizeRegionCode(string? regionCode)
    {
        return string.IsNullOrWhiteSpace(regionCode)
            ? null
            : regionCode.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// Validates DaysFrom/DaysTo for flat-rate providers (not next-day).
    /// Returns false if validation fails (error messages added to result).
    /// </summary>
    private static bool ValidateDeliveryDays(CreateShippingOptionDto dto, CrudResult<ShippingOption> result)
    {
        // Dynamic providers calculate transit time from carrier APIs - skip validation
        var providerKey = string.IsNullOrWhiteSpace(dto.ProviderKey) ? "flat-rate" : dto.ProviderKey.Trim();
        if (!string.Equals(providerKey, "flat-rate", StringComparison.OrdinalIgnoreCase))
            return true;

        // Next-day delivery uses the IsNextDay flag, not days range
        if (dto.IsNextDay)
            return true;

        if (dto.DaysFrom < 1)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Minimum delivery days must be at least 1",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (dto.DaysTo < 1)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Maximum delivery days must be at least 1",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (dto.DaysTo < dto.DaysFrom)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Maximum delivery days must be greater than or equal to minimum days",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        return true;
    }

    #endregion
}
