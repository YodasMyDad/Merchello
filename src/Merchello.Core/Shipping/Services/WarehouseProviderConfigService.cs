using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Shipping.Services;

public class WarehouseProviderConfigService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICacheService? cacheService = null) : IWarehouseProviderConfigService
{
    public async Task<WarehouseProviderConfig?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var config = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouses = await db.Warehouses
                .AsNoTracking()
                .Select(w => new { w.Id, w.ProviderConfigsJson })
                .ToListAsync(ct);

            foreach (var warehouse in warehouses)
            {
                var configs = string.IsNullOrEmpty(warehouse.ProviderConfigsJson)
                    ? []
                    : System.Text.Json.JsonSerializer.Deserialize<List<WarehouseProviderConfig>>(warehouse.ProviderConfigsJson) ?? [];

                var match = configs.FirstOrDefault(c => c.Id == id);
                if (match != null)
                {
                    return match;
                }
            }

            return null;
        });
        scope.Complete();
        return config;
    }

    public async Task<WarehouseProviderConfig?> GetByWarehouseAndProviderAsync(
        Guid warehouseId, string providerKey, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var config = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouse = await db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == warehouseId, ct);

            if (warehouse == null)
            {
                return null;
            }

            return warehouse.ProviderConfigs
                .FirstOrDefault(c => string.Equals(c.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));
        });
        scope.Complete();
        return config;
    }

    public async Task<IReadOnlyList<WarehouseProviderConfig>> GetByWarehouseAsync(
        Guid warehouseId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var configs = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouse = await db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == warehouseId, ct);

            return warehouse?.ProviderConfigs ?? [];
        });
        scope.Complete();
        return configs;
    }

    public async Task<IReadOnlyList<WarehouseProviderConfig>> GetByProviderAsync(
        string providerKey, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var configs = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouses = await db.Warehouses
                .AsNoTracking()
                .Select(w => new { w.Id, w.ProviderConfigsJson })
                .ToListAsync(ct);

            List<WarehouseProviderConfig> results = [];
            foreach (var warehouse in warehouses)
            {
                var parsed = string.IsNullOrEmpty(warehouse.ProviderConfigsJson)
                    ? []
                    : System.Text.Json.JsonSerializer.Deserialize<List<WarehouseProviderConfig>>(warehouse.ProviderConfigsJson) ?? [];

                results.AddRange(parsed.Where(c =>
                    string.Equals(c.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase)));
            }

            return results;
        });
        scope.Complete();
        return configs;
    }

    public async Task<IReadOnlyList<WarehouseProviderConfig>> GetAllEnabledAsync(CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var configs = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouses = await db.Warehouses
                .AsNoTracking()
                .Select(w => new { w.Id, w.ProviderConfigsJson })
                .ToListAsync(ct);

            List<WarehouseProviderConfig> results = [];
            foreach (var warehouse in warehouses)
            {
                var parsed = string.IsNullOrEmpty(warehouse.ProviderConfigsJson)
                    ? []
                    : System.Text.Json.JsonSerializer.Deserialize<List<WarehouseProviderConfig>>(warehouse.ProviderConfigsJson) ?? [];

                results.AddRange(parsed.Where(c => c.IsEnabled));
            }

            return results;
        });
        scope.Complete();
        return configs;
    }

    public async Task<CrudResult<WarehouseProviderConfig>> CreateAsync(WarehouseProviderConfig config, CancellationToken ct = default)
    {
        var result = new CrudResult<WarehouseProviderConfig>();

        if (string.IsNullOrWhiteSpace(config.ProviderKey))
        {
            result.AddErrorMessage("ProviderKey is required.");
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var warehouse = await db.Warehouses
                    .FirstOrDefaultAsync(w => w.Id == config.WarehouseId, ct);

                if (warehouse == null)
                {
                    result.AddErrorMessage($"Warehouse {config.WarehouseId} not found.");
                    return false;
                }

                var configs = warehouse.ProviderConfigs;
                if (configs.Any(c => string.Equals(c.ProviderKey, config.ProviderKey, StringComparison.OrdinalIgnoreCase)))
                {
                    result.AddErrorMessage($"A provider configuration for '{config.ProviderKey}' already exists on warehouse {config.WarehouseId}.");
                    return false;
                }

                config.Id = config.Id == Guid.Empty ? Guid.NewGuid() : config.Id;
                config.CreateDate = DateTime.UtcNow;
                config.UpdateDate = DateTime.UtcNow;

                configs.Add(config);
                warehouse.SetProviderConfigs(configs);
                await db.SaveChangesAsync(ct);
                result.ResultObject = config;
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

        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, ct);
        }

        return result;
    }

    public async Task<CrudResult<WarehouseProviderConfig>> UpdateAsync(WarehouseProviderConfig config, CancellationToken ct = default)
    {
        var result = new CrudResult<WarehouseProviderConfig>();

        if (string.IsNullOrWhiteSpace(config.ProviderKey))
        {
            result.AddErrorMessage("ProviderKey is required.");
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var warehouse = await db.Warehouses
                    .FirstOrDefaultAsync(w => w.Id == config.WarehouseId, ct);

                if (warehouse == null)
                {
                    result.AddErrorMessage($"Warehouse {config.WarehouseId} not found.");
                    return false;
                }

                var configs = warehouse.ProviderConfigs;
                var existing = configs.FirstOrDefault(c => c.Id == config.Id);
                if (existing == null)
                {
                    result.AddErrorMessage($"Provider config {config.Id} not found.");
                    return false;
                }

                if (configs.Any(c =>
                        c.Id != existing.Id &&
                        string.Equals(c.ProviderKey, config.ProviderKey, StringComparison.OrdinalIgnoreCase)))
                {
                    result.AddErrorMessage($"A provider configuration for '{config.ProviderKey}' already exists on warehouse {config.WarehouseId}.");
                    return false;
                }

                existing.ProviderKey = config.ProviderKey;
                existing.IsEnabled = config.IsEnabled;
                existing.DefaultMarkupPercent = config.DefaultMarkupPercent;
                existing.ServiceMarkupsJson = config.ServiceMarkupsJson;
                existing.ExcludedServiceTypesJson = config.ExcludedServiceTypesJson;
                existing.DefaultDaysFromOverride = config.DefaultDaysFromOverride;
                existing.DefaultDaysToOverride = config.DefaultDaysToOverride;
                existing.UpdateDate = DateTime.UtcNow;

                warehouse.SetProviderConfigs(configs);
                await db.SaveChangesAsync(ct);
                result.ResultObject = existing;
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

        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, ct);
        }

        return result;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        bool deleted;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var warehouses = await db.Warehouses
                    .ToListAsync(ct);

                foreach (var warehouse in warehouses)
                {
                    var configs = warehouse.ProviderConfigs;
                    var existing = configs.FirstOrDefault(c => c.Id == id);
                    if (existing == null)
                    {
                        continue;
                    }

                    configs.Remove(existing);
                    warehouse.SetProviderConfigs(configs);
                    await db.SaveChangesAsync(ct);
                    return true;
                }

                return false;
            });
            scope.Complete();
        }

        if (deleted && cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, ct);
        }
    }

    public async Task<bool> ExistsAsync(Guid warehouseId, string providerKey, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var exists = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouse = await db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == warehouseId, ct);

            if (warehouse == null)
            {
                return false;
            }

            return warehouse.ProviderConfigs
                .Any(c => string.Equals(c.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));
        });
        scope.Complete();
        return exists;
    }
}
