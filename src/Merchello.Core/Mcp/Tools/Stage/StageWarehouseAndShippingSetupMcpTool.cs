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
        "Stages supplier, warehouse/location, service regions, flat-rate shipping options, regional shipping costs, weight tiers, and postcode rules for human review and APPLY SHIPPING confirmation in Backoffice. Enforces Simple Mode single-warehouse guard. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.SetupStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"warehouseId":{"type":"string","description":"Existing warehouse ID to attach serviceRegions or shippingOptions to."},"supplier":{"type":"object","properties":{"id":{"type":"string"},"name":{"type":"string"},"code":{"type":["string","null"]},"contactName":{"type":["string","null"]},"contactEmail":{"type":["string","null"]},"contactPhone":{"type":["string","null"]}}},"warehouse":{"type":"object","properties":{"id":{"type":"string"},"name":{"type":"string"},"code":{"type":["string","null"]},"supplierId":{"type":["string","null"]},"address":{"type":"object","properties":{"company":{"type":["string","null"]},"addressOne":{"type":["string","null"]},"addressTwo":{"type":["string","null"]},"townCity":{"type":["string","null"]},"regionCode":{"type":["string","null"]},"postalCode":{"type":["string","null"]},"country":{"type":"string","description":"Country name. Send it together with a new countryCode."},"countryCode":{"type":"string"},"email":{"type":["string","null"]},"phone":{"type":["string","null"]}}}}},"serviceRegions":{"type":"array","items":{"type":"object","required":["countryCode"],"properties":{"countryCode":{"type":"string","description":"2-letter ISO code or '*' for worldwide."},"regionCode":{"type":"string"},"isExcluded":{"type":"boolean","default":false}}}},"shippingOptions":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"warehouseId":{"type":"string"},"name":{"type":"string"},"fixedCost":{"type":["number","null"],"minimum":0},"daysFrom":{"type":"integer","description":"At least 1, unless isNextDay. Default when creating: 3."},"daysTo":{"type":"integer","description":"Default when creating: 5."},"isNextDay":{"type":"boolean","description":"Default when creating: false."},"isEnabled":{"type":"boolean","description":"Default when creating: true."},"costs":{"type":"array","items":{"type":"object","required":["countryCode","cost"],"properties":{"countryCode":{"type":"string"},"regionCode":{"type":"string"},"cost":{"type":"number","minimum":0}}},"description":"Costs to add."},"weightTiers":{"type":"array","items":{"type":"object","required":["countryCode","minWeightKg","surcharge"],"properties":{"countryCode":{"type":"string"},"regionCode":{"type":"string"},"minWeightKg":{"type":"number","minimum":0},"maxWeightKg":{"type":"number"},"surcharge":{"type":"number","minimum":0}}},"description":"Weight tiers to add."},"postcodeRules":{"type":"array","items":{"type":"object","required":["countryCode","pattern","matchType","action"],"properties":{"countryCode":{"type":"string"},"pattern":{"type":"string"},"matchType":{"type":"string"},"action":{"type":"string"},"surcharge":{"type":"number"},"description":{"type":"string"}}},"description":"Postcode rules to add."}}}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.WarehouseAndShippingSetup, context, arguments, ct);
}
