using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Evaluates least-privilege read access to staged <see cref="McpActionProposal"/> items
/// by intersecting the caller's active MCP scopes and live Umbraco domain permissions.
/// </summary>
public static class McpProposalAccessHelper
{
    public static bool CanReadProposal(IReadOnlyList<string>? requiredPermissions, AuthenticatedMcpContext auth)
    {
        if (requiredPermissions == null || requiredPermissions.Count == 0)
        {
            return true;
        }

        foreach (var perm in requiredPermissions)
        {
            if (!CanReadPermissionDomain(perm, auth))
            {
                return false;
            }
        }

        return true;
    }

    public static bool CanReadProposalJson(string? requiredPermissionsJson, AuthenticatedMcpContext auth)
    {
        if (string.IsNullOrWhiteSpace(requiredPermissionsJson))
        {
            return true;
        }

        try
        {
            var perms = JsonSerializer.Deserialize<List<string>>(requiredPermissionsJson) ?? [];
            return CanReadProposal(perms, auth);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool CanReadPermissionDomain(string permission, AuthenticatedMcpContext auth) =>
        permission switch
        {
            MerchelloPermissions.Settings.Read or MerchelloPermissions.Settings.Write =>
                (auth.HasScope(McpScopes.SetupRead) || auth.HasScope(McpScopes.SetupStage)) &&
                (auth.HasPermission(MerchelloPermissions.Settings.Read) || auth.HasPermission(MerchelloPermissions.Settings.Write)),

            MerchelloPermissions.Catalog.Read or MerchelloPermissions.Catalog.Write =>
                (auth.HasScope(McpScopes.CatalogRead) || auth.HasScope(McpScopes.CatalogStage)) &&
                (auth.HasPermission(MerchelloPermissions.Catalog.Read) || auth.HasPermission(MerchelloPermissions.Catalog.Write)),

            MerchelloPermissions.Orders.Read or MerchelloPermissions.Orders.Write or MerchelloPermissions.Orders.Fulfil =>
                (auth.HasScope(McpScopes.OrdersRead) || auth.HasScope(McpScopes.OrdersStage)) &&
                (auth.HasPermission(MerchelloPermissions.Orders.Read) || auth.HasPermission(MerchelloPermissions.Orders.Write)),

            MerchelloPermissions.Discounts.Read or MerchelloPermissions.Discounts.Write =>
                (auth.HasScope(McpScopes.DiscountsRead) || auth.HasScope(McpScopes.DiscountsStage)) &&
                (auth.HasPermission(MerchelloPermissions.Discounts.Read) || auth.HasPermission(MerchelloPermissions.Discounts.Write)),

            // The gift card tools are in the orders scopes
            MerchelloPermissions.GiftCards.Manage =>
                (auth.HasScope(McpScopes.OrdersRead) || auth.HasScope(McpScopes.OrdersStage)) &&
                auth.HasPermission(MerchelloPermissions.GiftCards.Manage),

            MerchelloPermissions.Providers.Manage =>
                (auth.HasScope(McpScopes.ProvidersRead) || auth.HasScope(McpScopes.ProvidersStage)) &&
                (auth.HasPermission(MerchelloPermissions.Providers.Manage) || auth.HasPermission(MerchelloPermissions.Settings.Read)),

            MerchelloPermissions.Customers.Read or MerchelloPermissions.Customers.Write =>
                auth.HasScope(McpScopes.CustomersRead) &&
                (auth.HasPermission(MerchelloPermissions.Customers.Read) || auth.HasPermission(MerchelloPermissions.Customers.Write)),

            _ => auth.HasPermission(permission)
        };
}
