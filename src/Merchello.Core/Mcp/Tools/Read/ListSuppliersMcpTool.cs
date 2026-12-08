using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Suppliers.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListSuppliersMcpTool(ISupplierService supplierService) : IMcpTool
{
    public string Name => "list_suppliers";
    public string Description => "Lists configured suppliers and their default fulfilment settings (excluding any sensitive transport credentials).";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "contactName", "contactEmail"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var suppliers = await supplierService.GetSuppliersAsync(ct);
        return McpToolResult.Ok(new
        {
            suppliers = suppliers.Select(s => new
            {
                s.Id,
                s.Name,
                s.Code,
                s.ContactName,
                s.ContactEmail,
                s.DefaultFulfilmentProviderConfigurationId
            }).ToList()
        });
    }
}
