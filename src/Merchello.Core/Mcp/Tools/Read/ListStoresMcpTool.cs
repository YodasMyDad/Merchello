using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListStoresMcpTool(
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IUserService userService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpTool
{
    public string Name => "list_stores";
    public string Description => "Lists all Merchello stores accessible to the authorizing user, including store keys, domains, path prefixes, and the active store context.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"includeInactive":{"type":"boolean","default":false}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["displayName", "hostname", "pathPrefix"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var includeInactive = McpToolJsonHelper.GetOptionalBool(arguments, "includeInactive") ?? false;

        if (multiStoreService == null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            return McpToolResult.Ok(new
            {
                isMultiStoreActive = false,
                currentStoreKey = storeContext?.CurrentStoreKey ?? "default",
                stores = new[]
                {
                    new
                    {
                        id = storeContext?.CurrentStoreId ?? Guid.Empty,
                        storeKey = storeContext?.CurrentStoreKey ?? "default",
                        displayName = runtime.Merchello.Store.Name,
                        isDefault = true,
                        isActive = true,
                        isCurrentStore = true,
                        domains = Array.Empty<object>()
                    }
                }
            });
        }

        var stores = await multiStoreService.GetAllStoresAsync(includeInactive, ct);
        var user = await userService.GetAsync(context.Auth.UserKey);
        stores = user != null
            ? permissionEvaluator.FilterAccessibleStores(user, stores).ToList()
            : [];

        var currentStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
        return McpToolResult.Ok(new
        {
            isMultiStoreActive = stores.Count > 1,
            currentStoreId,
            currentStoreKey = storeContext?.CurrentStoreKey ?? "default",
            hint = "MCP credentials are pinned to their issuing store. To target another accessible store, connect with a credential minted for that store and send header 'X-Merchello-Store: <storeKey>' on /merchello/mcp.",
            stores = stores.Select(s => new
            {
                id = s.Id,
                storeKey = s.StoreKey,
                displayName = s.DisplayName,
                isDefault = s.IsDefault,
                isActive = s.IsActive,
                isCurrentStore = s.Id == currentStoreId,
                restrictCatalogToAssignedProducts = s.RestrictCatalogToAssignedProducts,
                restrictWarehousesToAssigned = s.RestrictWarehousesToAssigned,
                domains = (s.Domains ?? []).Select(d => new
                {
                    d.Hostname,
                    d.PathPrefix,
                    d.UmbracoRootKey,
                    d.IsPrimary
                }).ToList()
            }).ToList()
        });
    }
}
