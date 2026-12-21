using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Mcp.Security;

internal static class McpGlobalProviderScopeGuard
{
    private const string ForbiddenMessage =
        "Cannot test or simulate webhooks against a Global provider configuration without Administrator privileges or access to all active stores.";

    public static async Task<McpToolResult?> EnsureAllowedAsync(
        Guid? providerStoreId,
        McpToolExecutionContext context,
        IStoreContext? storeContext,
        IMerchelloMultiStoreService? multiStoreService,
        IUserService? userService,
        IMerchelloPermissionEvaluator? permissionEvaluator,
        CancellationToken ct)
    {
        var requiresGlobalAuthorization =
            ProviderSettingsMaskingHelper.IsCrossingGlobalToStoreOverride(providerStoreId, storeContext) ||
            (storeContext != null &&
             !providerStoreId.HasValue &&
             ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext) == null);

        if (!requiresGlobalAuthorization)
        {
            return null;
        }

        if (userService == null || permissionEvaluator == null)
        {
            return McpToolResult.Error("forbidden", ForbiddenMessage);
        }

        var user = await userService.GetAsync(context.Auth.UserKey);
        if (user == null)
        {
            return McpToolResult.Error("forbidden", ForbiddenMessage);
        }

        if (permissionEvaluator.IsAdministrator(user))
        {
            return null;
        }

        if (multiStoreService == null)
        {
            return McpToolResult.Error("forbidden", ForbiddenMessage);
        }

        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        if (allStores.Count <= 1)
        {
            return null;
        }

        var accessible = permissionEvaluator.FilterAccessibleStores(user, allStores);
        if (accessible.Count >= allStores.Count)
        {
            return null;
        }

        return McpToolResult.Error("forbidden", ForbiddenMessage);
    }
}
