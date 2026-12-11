using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Lists Merchello stores accessible to the currently authenticated Backoffice user (Multi-Store P3).
/// Singleton-safe: resolves all scoped services inside <see cref="IServiceScopeFactory"/>.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.ListStores,
    "List Merchello Stores",
    ScopeId = MerchelloAIConstants.ToolScopes.SetupRead,
    Tags = ["merchello", "stores", "multi-store", "settings"])]
public sealed class ListStoresTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase
{
    public override string Description =>
        "Lists active Merchello stores that the current user has permission to access, including StoreId, StoreKey, currency, mode, and bound domains.";

    protected override async Task<object> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Settings.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Settings.Read);
        }

        var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();

        if (multiStoreService is null)
        {
            return new
            {
                isMultiStore = false,
                activeStoreKey = storeContext?.CurrentStoreKey ?? "default",
                stores = Array.Empty<object>()
            };
        }

        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, cancellationToken);
        var accessible = new List<object>();

        foreach (var s in allStores)
        {
            if (!await authorizer.HasStoreAccessAsync(s.Id, cancellationToken))
            {
                continue;
            }

            accessible.Add(new
            {
                storeId = s.Id,
                storeKey = s.StoreKey,
                displayName = MerchelloAIOutputSanitizer.WrapText(!string.IsNullOrWhiteSpace(s.DisplayName) ? s.DisplayName : s.StoreName),
                currencyCode = s.StoreCurrencyCode,
                defaultShippingCountry = s.DefaultShippingCountry,
                storeMode = s.StoreMode.ToString(),
                isDefault = s.IsDefault,
                domains = s.Domains.Select(d => new
                {
                    hostname = d.Hostname,
                    pathPrefix = d.PathPrefix,
                    culture = d.Culture,
                    umbracoRootKey = d.UmbracoRootKey,
                    isPrimary = d.IsPrimary
                }).ToList()
            });
        }

        return new
        {
            isMultiStore = allStores.Count > 1,
            activeStoreId = storeContext?.CurrentStoreId,
            activeStoreKey = storeContext?.CurrentStoreKey ?? "default",
            totalAccessible = accessible.Count,
            stores = accessible
        };
    }
}
