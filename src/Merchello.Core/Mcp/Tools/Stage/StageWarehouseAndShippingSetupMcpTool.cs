using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageWarehouseAndShippingSetupMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_warehouse_and_shipping_setup";

    public string Description =>
        "Stages supplier, warehouse/location, service regions, flat-rate shipping options, regional shipping costs, weight tiers, and postcode rules for human review and APPLY SHIPPING confirmation in Backoffice. Enforces Simple Mode single-warehouse guard.";

    public string RequiredScope => McpScopes.SetupStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"warehouseId":{"type":"string","description":"Existing warehouse ID to attach serviceRegions or shippingOptions to."},"supplier":{"type":"object","required":["name"],"properties":{"id":{"type":"string"},"name":{"type":"string"},"code":{"type":"string"},"contactName":{"type":"string"},"contactEmail":{"type":"string"},"contactPhone":{"type":"string"}}},"warehouse":{"type":"object","properties":{"id":{"type":"string"},"name":{"type":"string"},"code":{"type":"string"},"supplierId":{"type":"string"},"address":{"type":"object","properties":{"company":{"type":"string"},"addressOne":{"type":"string"},"addressTwo":{"type":"string"},"townCity":{"type":"string"},"regionCode":{"type":"string"},"postalCode":{"type":"string"},"country":{"type":"string"},"countryCode":{"type":"string"},"email":{"type":"string"},"phone":{"type":"string"}}}}},"serviceRegions":{"type":"array","items":{"type":"object","required":["countryCode"],"properties":{"countryCode":{"type":"string","description":"2-letter ISO code or '*' for worldwide."},"regionCode":{"type":"string"},"isExcluded":{"type":"boolean","default":false}}}},"shippingOptions":{"type":"array","items":{"type":"object","required":["name"],"properties":{"id":{"type":"string"},"warehouseId":{"type":"string"},"name":{"type":"string"},"fixedCost":{"type":"number","minimum":0},"daysFrom":{"type":"integer","default":3},"daysTo":{"type":"integer","default":5},"isNextDay":{"type":"boolean","default":false},"isEnabled":{"type":"boolean","default":true},"costs":{"type":"array","items":{"type":"object","required":["countryCode","cost"],"properties":{"countryCode":{"type":"string"},"regionCode":{"type":"string"},"cost":{"type":"number","minimum":0}}}},"weightTiers":{"type":"array","items":{"type":"object","required":["countryCode","minWeightKg","surcharge"],"properties":{"countryCode":{"type":"string"},"regionCode":{"type":"string"},"minWeightKg":{"type":"number","minimum":0},"maxWeightKg":{"type":"number"},"surcharge":{"type":"number","minimum":0}}}},"postcodeRules":{"type":"array","items":{"type":"object","required":["countryCode","pattern","matchType","action"],"properties":{"countryCode":{"type":"string"},"pattern":{"type":"string"},"matchType":{"type":"string"},"action":{"type":"string"},"surcharge":{"type":"number"},"description":{"type":"string"}}}}}}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.WarehouseAndShippingSetup, context, arguments, ct);
}
