using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetDataSyncSessionMcpTool(IDataSyncService dataSyncService) : IMcpTool
{
    public string Name => "get_datasync_session";
    public string Description => "Gets summary, column mappings, validation counts, and available auto-fix codes for an uncommitted DataSync import session.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["sessionId"],"properties":{"sessionId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["fileName", "message", "sourceColumn"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var sessionId = McpToolJsonHelper.GetOptionalGuid(arguments, "sessionId");
        if (!sessionId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid sessionId UUID is required.");
        }

        var session = await dataSyncService.GetSessionAsync(sessionId.Value, ct);
        if (session == null)
        {
            return McpToolResult.Error("not_found", $"DataSync session '{sessionId}' was not found.");
        }

        // Enforce entity-type permission parity (never expose Customer/Order import sessions with catalog:read only)
        if (!CanReadEntityType(session.EntityType, context))
        {
            return McpToolResult.Error("forbidden", $"Insufficient permissions to read DataSync session of entity type '{session.EntityType}'.");
        }

        return McpToolResult.Ok(session);
    }

    internal static bool CanReadEntityType(DataSyncEntityType entityType, McpToolExecutionContext context) =>
        entityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory => context.Auth.HasPermission(MerchelloPermissions.Catalog.Read),
            DataSyncEntityType.Customers => context.Auth.HasScope(McpScopes.CustomersRead) && context.Auth.HasPermission(MerchelloPermissions.Customers.Read),
            DataSyncEntityType.Orders => context.Auth.HasScope(McpScopes.OrdersRead) && context.Auth.HasPermission(MerchelloPermissions.Orders.Read),
            _ => false
        };
}
