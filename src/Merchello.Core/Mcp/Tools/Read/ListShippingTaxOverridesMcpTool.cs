using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListShippingTaxOverridesMcpTool(ITaxService taxService) : IMcpTool
{
    public string Name => "list_shipping_tax_overrides";
    public string Description => "Lists regional shipping tax overrides configured on the store.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var overrides = await taxService.GetAllShippingTaxOverridesAsync(ct);
        return McpToolResult.Ok(new
        {
            shippingTaxOverrides = overrides.Select(o => new
            {
                o.Id,
                o.CountryCode,
                o.RegionCode,
                o.ShippingTaxGroupId
            }).ToList()
        });
    }
}
