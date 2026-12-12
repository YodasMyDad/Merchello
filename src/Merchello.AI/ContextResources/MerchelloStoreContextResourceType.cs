using System.Text;
using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Contexts.ResourceTypes;

namespace Merchello.AI.ContextResources;

/// <summary>
/// Native Umbraco.AI Context Resource Type that grounds AI prompts and Copilot with live
/// Merchello store configuration, currency/tax conventions, warehouses, and regional markets.
/// Singleton-safe: resolves all scoped services inside <see cref="IServiceScopeFactory"/>.
/// </summary>
[AIContextResourceType(
    MerchelloAIConstants.ContextResourceTypes.MerchelloStore,
    "Merchello Store",
    Description = "Grounds AI with a Merchello store's identity, currency, tax settings, warehouses, and regional markets.",
    Icon = "icon-store")]
public sealed class MerchelloStoreContextResourceType(
    IAIContextResourceTypeInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : AIContextResourceTypeBase<MerchelloStoreContextResourceSettings, MerchelloStoreContextResourceData>(infrastructure)
{
    public override async Task<MerchelloStoreContextResourceData?> ResolveDataAsync(
        MerchelloStoreContextResourceSettings settings,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Settings.Read) &&
            !authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return null;
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            settings.StoreId,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return null;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        var storeSettingsService = scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>();
        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
        var config = await storeSettingsService.GetStoreConfigurationAsync(cancellationToken);
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);

        List<string> warehouses = [];
        if (settings.IncludeWarehouses)
        {
            var warehouseService = scope.ServiceProvider.GetService<IWarehouseService>();
            if (warehouseService is not null)
            {
                var allowedWarehouseIds = await MerchelloAIStoreScopeHelper.GetAllowedWarehouseIdsAsync(
                    scope.ServiceProvider,
                    cancellationToken);
                var allWarehouses = await warehouseService.GetWarehouses(cancellationToken);
                warehouses = allWarehouses
                    .Where(w => allowedWarehouseIds is null || allowedWarehouseIds.Contains(w.Id))
                    .Select(w => string.IsNullOrWhiteSpace(w.Code) ? (w.Name ?? string.Empty) : $"{w.Name} ({w.Code})")
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList();
            }
        }

        List<string> markets = [];
        if (settings.IncludeMarkets)
        {
            var marketService = scope.ServiceProvider.GetService<IMarketService>();
            if (marketService is not null)
            {
                var activeMarkets = await marketService.GetMarketsAsync(includeInactive: false, cancellationToken);
                markets = activeMarkets
                    .Select(m =>
                    {
                        var countries = string.Join(", ", m.Countries.Select(c => c.CountryCode).OrderBy(c => c));
                        return string.IsNullOrWhiteSpace(countries)
                            ? $"{m.Name} ({m.CurrencyCode})"
                            : $"{m.Name} ({m.CurrencyCode} — {countries})";
                    })
                    .ToList();
            }
        }

        return new MerchelloStoreContextResourceData
        {
            StoreName = !string.IsNullOrWhiteSpace(config.Store.Name)
                ? config.Store.Name!
                : (storeContext?.CurrentStoreKey ?? "Default Store"),
            StoreKey = storeContext?.CurrentStoreKey ?? "default",
            CurrencyCode = runtime.Merchello.StoreCurrencyCode,
            DefaultShippingCountry = runtime.Merchello.DefaultShippingCountry ?? string.Empty,
            DisplayPricesIncTax = config.Store.DisplayPricesIncTax,
            WebsiteUrl = config.Store.WebsiteUrl,
            LowStockThreshold = config.Store.LowStockThreshold,
            Warehouses = warehouses,
            Markets = markets
        };
    }

    protected override string FormatDataForLlm(MerchelloStoreContextResourceData data)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Merchello Store: {MerchelloAIOutputSanitizer.WrapText(data.StoreName)}");
        sb.AppendLine($"- **Store Key**: `{data.StoreKey}`");
        sb.AppendLine($"- **Base Currency**: {data.CurrencyCode}");
        if (!string.IsNullOrWhiteSpace(data.DefaultShippingCountry))
        {
            sb.AppendLine($"- **Default Shipping Country**: {data.DefaultShippingCountry}");
        }

        sb.AppendLine($"- **Display Prices Including Tax**: {(data.DisplayPricesIncTax ? "Yes" : "No")}");
        sb.AppendLine($"- **Low Stock Threshold**: {data.LowStockThreshold}");
        if (!string.IsNullOrWhiteSpace(data.WebsiteUrl))
        {
            sb.AppendLine($"- **Website**: {MerchelloAIOutputSanitizer.RedactText(data.WebsiteUrl)}");
        }

        if (data.Warehouses.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Warehouses");
            foreach (var warehouse in data.Warehouses)
            {
                sb.AppendLine($"- {MerchelloAIOutputSanitizer.WrapText(warehouse)}");
            }
        }

        if (data.Markets.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Active Regional Markets");
            foreach (var market in data.Markets)
            {
                sb.AppendLine($"- {MerchelloAIOutputSanitizer.WrapText(market)}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
